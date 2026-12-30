using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace ProceduralTerrain
{
    public partial class Plugin
    {
        // ── SDF bake helpers ─────────────────────────────────────────────────────

        // Format a duration as m:ss (used for both ETA and elapsed so the bake/download UIs read consistently).
        internal static string FmtMMSS(float seconds) { int t = Mathf.Max(0, (int)seconds); return $"{t / 60}:{t % 60:00}"; }

        // Trailing-rate ETA state. The naive cumulative rate (done/elapsed) is dominated by the many fast early
        // zones, so it badly underestimates once the slow island-removal tail hits. EMA the recent seconds/zone
        // instead, so the ETA tracks current throughput and grows into the tail.
        static readonly object _etaLock = new object();
        static int   _etaLastN;
        static float _etaLastSec, _etaEmaSecPerZone;

        // Bake content hash = a digest of the RESOLVED generation structure the carve actually consumes — the
        // pipeline, each biome's resolved per-mode param arrays + profile scalars, and the generation globals. NOT
        // the cfg text. Why this is the right model (no blocklist, no rename tool):
        //   • Vegetation (_vegByBiome), location overlay (_applyGroundwork/_protectLocations/…), seed (keyed into the
        //     bake FILENAME), and client knobs (client.cfg) live in SEPARATE structures → excluded BY CONSTRUCTION.
        //   • Params are RESOLVED (defaults + profile inheritance + overrides already applied) → writing foo=<default>
        //     hashes identically to omitting it, and reformatting/reordering can't matter.
        //   • It's an INCLUSION of exactly the carve's inputs, not a negative exclusion list — so a "moot" value can
        //     never invalidate the cache. Risk: a NEW generation global must be added to the globals block below, or
        //     two different terrains could share a hash. Keep that block complete.
        // On a client, overridden by the server's hash (_serverCfgHash). Requires LoadBiomeConfig to have run.
        internal static uint ComputeCfgHash()
        {
            if (_serverCfgHash.HasValue) return _serverCfgHash.Value;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder(4096);

            // Pipeline (ordered; composition order + per-mode blend ARE terrain-significant).
            sb.Append("P:");
            if (_pipeline != null) foreach (var m in _pipeline)
                sb.Append(m.Name).Append('/').Append(m.Blend).Append('/').Append(m.BlendK.ToString("R", ci)).Append(',');
            sb.Append('\n');

            // Per biome (sorted by enum value): resolved mode-param arrays + CaveProfile scalars.
            var bp = _biomeParams;
            if (bp != null)
            {
                var biomes = new List<Heightmap.Biome>(bp.Keys);
                biomes.Sort((a, b) => ((int)a).CompareTo((int)b));
                foreach (var biome in biomes)
                {
                    sb.Append((int)biome).Append(':');
                    var mp = bp[biome];
                    if (mp != null) for (int mi = 0; mi < mp.Length; mi++)
                    {
                        sb.Append(mi).Append('=');
                        if (mp[mi] == null) sb.Append('~');
                        else foreach (var p in mp[mi]) sb.Append(p.ToString("R", ci)).Append(',');
                        sb.Append(';');
                    }
                    if (_biomeProfiles != null && _biomeProfiles.TryGetValue(biome, out var cp))
                        sb.Append('|').Append(cp.blur_passes.ToString("R", ci)).Append(',').Append(cp.perona_k.ToString("R", ci)).Append(',')
                          .Append(cp.perona_lambda.ToString("R", ci)).Append(',').Append(cp.floorDepth.ToString("R", ci)).Append(',')
                          .Append(cp.floorFade.ToString("R", ci)).Append(',').Append(cp.floorLevel.ToString("R", ci)).Append(',')
                          .Append(cp.extendUp.ToString("R", ci)).Append(',').Append(cp.composeSmoothY.ToString("R", ci));
                    sb.Append('\n');
                }
            }

            // Generation globals — the carve's non-per-biome inputs. ADD NEW GENERATION GLOBALS HERE.
            sb.Append("G:")
              .Append(_corridorGraph ? 1 : 0).Append(',').Append(_corridorSteiner.ToString("R", ci)).Append(',').Append(_corridorClearance.ToString("R", ci)).Append(',')
              .Append(_islandRemoval ? 1 : 0).Append(',').Append(_pocketRemoval ? 1 : 0).Append(',').Append(_overlap).Append(',').Append(_fieldDepthLo.ToString("R", ci)).Append(',')
              .Append(_biomeBlendRadius.ToString("R", ci)).Append(',').Append(_biomeBlendSmooth ? 1 : 0).Append(',').Append(_transitionBlurPasses).Append(',').Append("ir").Append(_islandRadius).Append(",lp2,")
              .Append(_coastFade.ToString("R", ci)).Append(',').Append(_coastStrength.ToString("R", ci)).Append(',')
              .Append(_riverProtect.ToString("R", ci)).Append(',').Append(_riverCore.ToString("R", ci)).Append(',').Append(_riverEdge.ToString("R", ci)).Append(',').Append(_riverDomeHeight.ToString("R", ci)).Append(',').Append(_riverBandFade.ToString("R", ci)).Append(',')
              .Append(_blendMode).Append(',').Append(_composeMode).Append(',').Append(_eikonal ? 1 : 0).Append(',')
              .Append(_bakeCoarseXZ).Append(',').Append(_bakeCoarseY).Append(',').Append(_bakeStep).Append(',').Append(_noiseCount).Append(',')
              .Append(_surfaceFullRes ? 1 : 0).Append(',').Append(_vanillaHeight ? 1 : 0).Append(",canvas1")    // canvas-only: zone Y bounds no longer double-count heightmap modes
              .Append(",blendlerp1")
              .Append(",islandpaint2");   // ocean-island repaint is content-only: terrain sees the real Ocean   // biome blend weights bilinear between the 4 m biome-grid nodes (were nearest-node)
            if (_eikonal && _eikonalMode != 0) sb.Append(_eikonalMode == 1 ? ",eik=lazy" : ",eik=end");

            uint hash = 2166136261u;
            for (int i = 0; i < sb.Length; i++) hash = (hash ^ (byte)sb[i]) * 16777619u;
            return hash;
        }

        static string BakeFilePath(int seed, uint cfgHash) =>
            Path.Combine(PTConfigDir, $"procedural_terrain_bake_{seed:X8}_{cfgHash:X8}.bin");

        // The bake file keyed to the CURRENT seed + cfg hash (just the name, for the F8 panel).
        internal static string CurrentBakeFileName() => Path.GetFileName(BakeFilePath(WorldSeed(), ComputeCfgHash()));

        static readonly object _bakeStreamLock = new();
        static byte[] _bakeBlkScratch;   // reused compressed-block buffer (guarded by _bakeStreamLock)

        // Streaming-write context: when a bake is in progress these are non-null, and StageBakeEntry
        // appends each carved zone straight to the output file (bounded RAM) instead of accumulating in
        // _bakePending. Guarded by _bakeStreamLock. Set up / torn down in WriteBakeFile.
        static Stream _bakeWriteStream;
        static List<(int ox, int oz, long off, int len)> _bakeWriteIndex;

        // ── Rolling bake: capture + incremental append ────────────────────────────
        // A rolling-bake worker sets _rollCapturing (ThreadStatic) around a Carve; StageBakeEntry routes the
        // produced BakeZone into _rollCaptured instead of the file/pending dict, so the worker can serialize +
        // append it itself. Zero effect when rolling is off (ThreadStatic default false).
        [ThreadStatic] internal static bool _rollCapturing;
        [ThreadStatic] internal static BakeZone _rollCaptured;
        // Live index of the rolling file (mirror of _bakeIndex as full entries) + where the zone-block region ends
        // (= the current on-disk index start, which each flush overwrites). Guarded by _bakeStreamLock.
        static List<(int ox, int oz, long off, int len)> _rollIndex;
        static long _rollZoneDataEnd;

        // Reused per-thread scratch stream — the rolling bake serializes many zones/sec on background workers;
        // a fresh MemoryStream per zone reallocates its buffer as it grows (MB of gen-2 garbage → stop-the-world
        // GC pauses that stall the main thread). Reuse one per worker (ThreadStatic = no cross-thread sharing).
        [ThreadStatic] static MemoryStream _serMs;

        // Compress one zone into the reused per-thread stream; returns the compressed byte length.
        static int FillSerMs(int ox, int oz, BakeZone z)
        {
            var ms = _serMs ??= new MemoryStream(1 << 16);
            ms.SetLength(0); ms.Position = 0;
            using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            using (var zbw = new BinaryWriter(gz))
                WriteZoneBody(zbw, ox, oz, z);
            return (int)ms.Length;
        }

        // One-shot paths (full bake / download merge): a right-sized owned byte[].
        static byte[] SerializeZoneBlock(int ox, int oz, BakeZone z)
        {
            int len = FillSerMs(ox, oz, z);
            var buf = new byte[len];
            _serMs!.Position = 0; _serMs.Read(buf, 0, len);
            return buf;
        }

        // Rolling path (hot, many zones/sec): serialize into a POOLED buffer (buf.Length may exceed `len`). The
        // caller writes buf[0..len] then returns it to the pool after flush → no per-zone byte[] garbage.
        static byte[] SerializeZoneBlockPooled(int ox, int oz, BakeZone z, out int len)
        {
            len = FillSerMs(ox, oz, z);
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
            _serMs!.Position = 0; _serMs.Read(buf, 0, len);
            return buf;
        }

        static void LoadBakeFile()
        {
            var wg = WorldGenerator.instance;
            CloseBakeStream();
            _bakeData = null;
            if (wg == null) { Log.LogWarning("[PT-bakeload] WorldGenerator null — cannot resolve seed; skipping bake load."); return; }
            int seed = Plugin.WorldSeed();
            uint cfgHash = ComputeCfgHash();
            string path = BakeFilePath(seed, cfgHash);
            Log.LogInfo($"[PT-bakeload] seed={(uint)seed:X8} cfgHash={cfgHash:X8} → {System.IO.Path.GetFileName(path)} exists={File.Exists(path)} (serverCfgHash={(_serverCfgHash.HasValue ? _serverCfgHash.Value.ToString("X8") : "none")})");
            if (!File.Exists(path)) { Log.LogWarning($"[PT-bakeload] no bake file at {path} — will live-carve. (Check the server world's seed/cfg-hash vs the bake filename.)"); return; }
            try
            {
                var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                // Detect whole-file gzip (v3 compressed) by magic bytes without consuming the stream.
                bool isGzip = fs.ReadByte() == 0x1f && fs.ReadByte() == 0x8b;
                fs.Seek(0, SeekOrigin.Begin);

                // v4 STREAMED: raw (not whole-file gzip), per-zone gzip blocks + an offset index at the end.
                // Load only the index and keep the file open — zones are read on demand (no 6GB into RAM).
                if (!isGzip)
                {
                    var pr = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: true);
                    if (pr.ReadUInt32() != 0x564F5846u) { Log.LogWarning("[ProceduralTerrain] bake: invalid magic."); fs.Dispose(); return; }
                    ushort pver = pr.ReadUInt16();
                    if (pver == 5 || pver == 6 || pver == 7)
                    {
                        Plugin._bakeFileV6 = (pver == 6 || pver == 7);   // crossings layout
                        Plugin._bakeFileCross32 = (pver == 7);           // float32 crossing positions
                        if (pr.ReadUInt64() != (ulong)(uint)seed || pr.ReadUInt32() != cfgHash)
                            { Log.LogWarning("[ProceduralTerrain] bake: seed/cfg mismatch."); fs.Dispose(); return; }
                        int cnt = (int)pr.ReadUInt32();
                        fs.Seek(-8, SeekOrigin.End);
                        long indexOff = pr.ReadInt64();
                        // An interrupted bake leaves cnt=0 (placeholder never patched) and no index/footer, so
                        // indexOff is garbage. Reject cleanly → live carve, instead of seeking to a bad offset.
                        if (cnt <= 0 || indexOff < 18 || indexOff >= fs.Length)
                        { Log.LogWarning($"[ProceduralTerrain] bake: incomplete/corrupt (cnt={cnt}, indexOff={indexOff}) — likely an interrupted bake. Ignoring; rebake."); fs.Dispose(); return; }
                        fs.Seek(indexOff, SeekOrigin.Begin);
                        var idx = new Dictionary<(int, int), (long, int)>(cnt);
                        var netIdx = new Dictionary<int, (long, int)>();
                        for (int i = 0; i < cnt; i++)
                        {
                            int ox = pr.ReadInt32(), oz = pr.ReadInt32();
                            long off = pr.ReadInt64(); int len = pr.ReadInt32();
                            if (ox == NetSlotOx) netIdx[oz] = (off, len);   // corridor-network block, not a zone
                            else idx[(ox, oz)] = (off, len);
                        }
                        _bakeIndex = idx;
                        _bakeNetIndex = netIdx;
                        _bakeStream = fs;             // KEEP OPEN for per-zone seeks
                        _bakeFileStep = _bakeStep;    // v4 treated as current
                        Log.LogInfo($"[ProceduralTerrain] Bake streamed: {cnt} zones (v{(Plugin._bakeFileV6 ? 6 : 5)}), index-only, from {path}");
                        return;                       // deliberately do NOT dispose fs
                    }
                    fs.Seek(0, SeekOrigin.Begin);     // not v4 → fall through to v3 raw load-all
                }

                // v3: whole file into RAM (gzip-wrapped or raw).
                using (var inStream = isGzip ? (Stream)new GZipStream(fs, CompressionMode.Decompress) : fs)
                using (var br = new BinaryReader(inStream))
                {
                    if (br.ReadUInt32() != 0x564F5846u) { Log.LogWarning("[ProceduralTerrain] bake: invalid magic."); return; }
                    ushort ver = br.ReadUInt16();
                    if (ver != 3) { Log.LogWarning($"[ProceduralTerrain] bake: unsupported version {ver} (need v3/v4 — rebake)."); return; }
                    if (br.ReadUInt64() != (ulong)(uint)seed || br.ReadUInt32() != cfgHash)
                        { Log.LogWarning("[ProceduralTerrain] bake: seed/cfg mismatch."); return; }
                    int count = (int)br.ReadUInt32();
                    var data = new Dictionary<(int, int), BakeZone>(count);
                    int maxStep = 1;
                    for (int i = 0; i < count; i++)
                    {
                        var z = ReadZoneBody(br, out int eox, out int eoz);
                        data[(eox, eoz)] = z;
                        if (z.step > maxStep) maxStep = z.step;
                    }
                    _bakeData = data;
                    _bakeFileStep = maxStep;
                    Log.LogInfo($"[ProceduralTerrain] Bake loaded: {count} zones (v3 sparse, RAM) from {path}");
                }
            }
            catch (Exception ex) { Log.LogWarning($"[ProceduralTerrain] bake: load failed: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); _bakeData = null; CloseBakeStream(); }
        }

        // Shared per-zone (de)serialization — used by v3 load-all and v4 streamed blocks.
        static BakeZone ReadZoneBody(BinaryReader br, out int eox, out int eoz)
        {
            eox = br.ReadInt32(); eoz = br.ReadInt32();
            int extLo = br.ReadInt32();
            int bh = br.ReadUInt16(), ebw = br.ReadUInt16(), step = br.ReadUInt16();
            int nsx = br.ReadInt32(), nsy = br.ReadInt32(), nsz = br.ReadInt32();
            int cOrigin = br.ReadInt32();
            int ncol = nsx * nsz;
            if (Plugin._bakeFileV6)   // crossings layout: slope + per-column (count+sign, crossing ys)
            {
                float slope = br.ReadSingle();
                var nCross = new byte[ncol];
                var crossList = new List<float>(ncol * 2);
                for (int c = 0; c < ncol; c++)
                {
                    byte nb = br.ReadByte();
                    nCross[c] = nb;
                    int nc = nb & 0x7F;
                    for (int j = 0; j < nc; j++)
                        crossList.Add(Plugin._bakeFileCross32 ? br.ReadSingle() : br.ReadUInt16() / 256f);
                }
                return new BakeZone {
                    extLo = extLo, bh = bh, bw = ebw, step = step, nsx = nsx, nsy = nsy, nsz = nsz, cOrigin = cOrigin,
                    colCross = crossList.ToArray(), colNCross = nCross, crossSlope = slope
                };
            }
            var colYLo = new int[ncol]; var colYLen = new int[ncol];
            var colBelow = new sbyte[ncol]; var colAbove = new sbyte[ncol]; var colOff = new int[ncol];
            int off = 0;
            for (int c = 0; c < ncol; c++)
            {
                colYLo[c]  = br.ReadUInt16();
                colYLen[c] = br.ReadUInt16();
                colBelow[c] = br.ReadSByte();
                colAbove[c] = br.ReadSByte();
                colOff[c] = off; off += colYLen[c];
            }
            int slen = (int)br.ReadUInt32();
            var samples = new sbyte[slen];
            var bytes = br.ReadBytes(slen);
            Buffer.BlockCopy(bytes, 0, samples, 0, slen);
            return new BakeZone {
                extLo = extLo, bh = bh, bw = ebw, step = step, nsx = nsx, nsy = nsy, nsz = nsz, cOrigin = cOrigin,
                colYLo = colYLo, colYLen = colYLen, colOff = colOff,
                colBelow = colBelow, colAbove = colAbove, samples = samples
            };
        }

        static void WriteZoneBody(BinaryWriter bw2, int eox, int eoz, BakeZone z)
        {
            bw2.Write(eox); bw2.Write(eoz); bw2.Write(z.extLo);
            bw2.Write((ushort)z.bh); bw2.Write((ushort)z.bw); bw2.Write((ushort)z.step);
            bw2.Write(z.nsx); bw2.Write(z.nsy); bw2.Write(z.nsz);
            bw2.Write(z.cOrigin);
            int ncol = z.nsx * z.nsz;
            if (z.colCross != null)   // v6 crossings layout
            {
                bw2.Write(z.crossSlope);
                int ci = 0;
                for (int c = 0; c < ncol; c++)
                {
                    byte nb = z.colNCross[c];
                    bw2.Write(nb);
                    int nc = nb & 0x7F;
                    for (int j = 0; j < nc; j++)
                    {
                        if (Plugin._bakeCross32) bw2.Write(z.colCross[ci++]);                                               // v7: float32, no overflow
                        else bw2.Write((ushort)Math.Max(0, Math.Min(65535, (int)Math.Round(z.colCross[ci++] * 256f))));     // v6: ushort×256
                    }
                }
                return;
            }
            for (int c = 0; c < ncol; c++)
            {
                bw2.Write((ushort)z.colYLo[c]);
                bw2.Write((ushort)z.colYLen[c]);
                bw2.Write(z.colBelow[c]);
                bw2.Write(z.colAbove[c]);
            }
            bw2.Write((uint)z.samples.Length);
            var bytes = new byte[z.samples.Length];
            Buffer.BlockCopy(z.samples, 0, bytes, 0, z.samples.Length);
            bw2.Write(bytes);
        }

        // v4 streamed read: seek to the zone's block, gunzip it, deserialize. Decoded zones are cached (FIFO)
        // so the double-call (Carve's bw check + PopulateSparseFromBake) and nearby re-gens don't re-read.
        // Cheap "is there a full-res bake for this zone" (no decode) — the spawn gate's readiness check.
        internal static bool HasBakedZone(int ox, int oz)
        {
            if (_bakeData != null) return _bakeData.ContainsKey((ox, oz));
            if (_freshCarved.ContainsKey((ox, oz))) return true;
            lock (_bakeStreamLock)
                return _freshServe.ContainsKey((ox, oz)) || _bakeZoneCache.ContainsKey((ox, oz)) || (_bakeIndex != null && _bakeIndex.ContainsKey((ox, oz)));
        }

        internal static bool TryGetBakeZone(int ox, int oz, out BakeZone z)
        {
            if (_bakeData != null) return _bakeData.TryGetValue((ox, oz), out z);
            z = null;
            if (_bakeIndex == null || _bakeStream == null) return false;
            lock (_bakeStreamLock)
            {
                if (_bakeZoneCache.TryGetValue((ox, oz), out z)) return true;
                if (_freshServe.TryGetValue((ox, oz), out z)) return true;
                if (_freshCarved.TryGetValue((ox, oz), out z)) return true;   // carved by a bake worker, not flushed yet
                if (!_bakeIndex.TryGetValue((ox, oz), out var loc)) return false;
                try
                {
                    // Reuse a scratch buffer for the transient compressed block so it doesn't churn the LOH
                    // every zone (the retained samples array still allocates, but the block no longer does).
                    if (_bakeBlkScratch == null || _bakeBlkScratch.Length < loc.len) _bakeBlkScratch = new byte[loc.len];
                    var blk = _bakeBlkScratch;
                    _bakeStream.Seek(loc.off, SeekOrigin.Begin);
                    int read = 0;
                    while (read < loc.len) { int r = _bakeStream.Read(blk, read, loc.len - read); if (r <= 0) break; read += r; }
                    using var ms = new MemoryStream(blk, 0, loc.len);
                    using var gz = new GZipStream(ms, CompressionMode.Decompress);
                    using var zbr = new BinaryReader(gz);
                    z = ReadZoneBody(zbr, out _, out _);
                }
                catch (Exception ex) { Log.LogWarning($"[ProceduralTerrain] bake stream read ({ox},{oz}) failed: {ex.Message}"); z = null; return false; }
                _bakeZoneCache[(ox, oz)] = z;
                _bakeCacheOrder.Enqueue((ox, oz));
                while (_bakeCacheOrder.Count > _bakeCacheCap)
                {
                    var old = _bakeCacheOrder.Dequeue();
                    _bakeZoneCache.Remove(old);
                }
                return true;
            }
        }

        internal static void CloseBakeStream()
        {
            lock (_bakeStreamLock)
            {
                try { _bakeStream?.Dispose(); } catch { }
                _bakeStream = null; _bakeIndex = null; _bakeNetIndex = null;
                _bakeZoneCache.Clear(); _bakeCacheOrder.Clear();
            }
        }

        // Load the bake file once (idempotent) — lets the live generator test IsZoneBaked before carving.
        static readonly object _bakeLoadLock = new object();
        // Idempotent + thread-safe: called from the main-thread Generate AND from prefetcher worker threads
        // (which carve directly, bypassing Generate — on a headless server that's the ONLY path that loads the
        // bake, so without this the prefetch live-carves everything and the gate thrashes). Double-checked lock.
        internal static void EnsureBakeLoaded()
        {
            if (_bakeLoadAttempted) return;
            lock (_bakeLoadLock)
            {
                if (_bakeLoadAttempted) return;
                _bakeLoadAttempted = true;
                LoadBakeFile();
            }
        }

        // True when this zone is present in the loaded bake file (its baseline is fully baked).
        internal static bool IsZoneBaked(int ox, int oz) =>
            (_bakeData != null && _bakeData.ContainsKey((ox, oz))) ||
            (_bakeIndex != null && _bakeIndex.ContainsKey((ox, oz)));

        static float CatmullRom(float p0, float p1, float p2, float p3, float t)
        {
            float t2 = t * t, t3 = t2 * t;
            return 0.5f * ((2*p1) + (-p0+p2)*t + (2*p0-5*p1+4*p2-p3)*t2 + (-p0+3*p1-3*p2+p3)*t3);
        }

        // A/B interp for step>1 rehydration: Catmull-Rom (C1, 4-tap, smooth) vs trilinear (C0, 2-tap, cheap).
        // Same bake file serves both ways — flip _bakeTrilinear to compare quality/serve-cost on identical data.
        static float InterpTap(float p0, float p1, float p2, float p3, float t)
            => _bakeTrilinear ? p1 + (p2 - p1) * t : CatmullRom(p0, p1, p2, p3, t);

        static double MsBetween(long a, long b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // Piece 2 / v3: fused per-column reconstruction straight into the SPARSE cache — no dense buf.
        // Reorders to X → Z (into small reused temps), then reconstructs each column's Y into a tiny reused
        // float column (cache-friendly, unlike a 1.5MB volume write), band-limited (tricubic only near a
        // transition, nearest in constant runs). From that column it emits surfH + the deviating band run.
        // Returns false (→ caller falls back to the dense path) on any bake mismatch.
        static bool PopulateSparseFromBake(int ox, int oz, int bw, int bh, int extLo, float s, int voxelFloorY, int overlap)
        {
            long _tp0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!TryGetBakeZone(ox, oz, out var e)) return false;
            long _tpDec = System.Diagnostics.Stopwatch.GetTimestamp();
            if (e.bw != bw) return false;
            int owned = bw - 2 * overlap;
            int fY    = voxelFloorY;

            // ── step==1 FAST path: band samples are already full-res → map straight into the sparse
            // cache, no rehydrate and no tricubic. The bake stores ONLY the owned WxW grid (no skirt), so we
            // loop owned columns directly — ~43% fewer columns than the old full-grid loop. ──
            if (e.step == 1)
            {
                if (e.nsx != owned || e.nsz != owned) return false;   // stale full-grid bake → fall through to live carve (rebake)
                // surfH stays full-grid-indexed (FindCarvedSurfaceY indexes with the overlap offset); only the
                // owned sub-block is filled, the skirt ring stays NaN (never read for an owned-point lookup).
                var surfH1 = new float[bw * bw];
                for (int i = 0; i < surfH1.Length; i++) surfH1[i] = float.NaN;
                if (_colVScratch   == null || _colVScratch.Length   < bh) _colVScratch = new sbyte[bh];
                if (_sparseScratch == null || _sparseScratch.Length < owned * bh * owned) _sparseScratch = new sbyte[owned * bh * owned];
                var colV1 = _colVScratch; var scratch1 = _sparseScratch;
                var cStart = new int[owned * owned]; var cLen = new int[owned * owned]; var cOff = new int[owned * owned];
                // v6 crossings: per-column offset into the flattened crossing array (prefix sum of counts).
                bool xmode = e.colCross != null;
                int[] xoffs = null;
                if (xmode)
                {
                    xoffs = new int[e.nsx * e.nsz + 1];
                    for (int c = 0; c < e.nsx * e.nsz; c++) xoffs[c + 1] = xoffs[c] + (e.colNCross[c] & 0x7F);
                }
                int tot = 0;
                for (int ix = 0; ix < owned; ix++)
                for (int iz = 0; iz < owned; iz++)
                {
                    int col = ix * e.nsz + iz;
                    float sh = float.NaN;
                    if (xmode)
                    {
                        // Hydrate the column from its sign-crossings: signed distance to nearest crossing × slope,
                        // sign flipping at each crossing (below sign in bit 7). Surface lands exactly at the crossing.
                        int nc = e.colNCross[col] & 0x7F, xo = xoffs[col];
                        float slope = e.crossSlope;
                        bool belowSolid = (e.colNCross[col] & 0x80) != 0;
                        // Single pass: crossings are sorted ascending and bakCy increases 1/voxel, so a pointer
                        // `seg` (= #crossings strictly below bakCy) advances monotonically. Nearest crossing is
                        // whichever of the straddling pair (seg-1, seg) is closer. O(bh), no per-voxel search.
                        int seg = 0;
                        for (int cy = 0; cy < bh; cy++)
                        {
                            int bakCy = (extLo + cy) - e.extLo;
                            sbyte v;
                            if (bakCy < 0) v = -127;
                            else if (bakCy >= e.bh) v = 127;
                            else if (nc == 0) v = belowSolid ? (sbyte)-127 : (sbyte)127;
                            else
                            {
                                while (seg < nc && e.colCross[xo + seg] <= bakCy) seg++;
                                float dmin = 1e9f;
                                if (seg < nc) { float d = e.colCross[xo + seg] - bakCy; if (d < dmin) dmin = d; }
                                if (seg > 0)  { float d = bakCy - e.colCross[xo + seg - 1]; if (d < dmin) dmin = d; }
                                bool solid = belowSolid ^ ((seg & 1) != 0);
                                int mag = (int)(dmin * slope + 0.5f); if (mag > 127) mag = 127;
                                v = (sbyte)(solid ? -mag : mag);
                            }
                            colV1[cy] = v;
                            if (v < 0) sh = (extLo + cy) * s;
                        }
                    }
                    else
                    {
                    int yLo = e.colYLo[col], yLen = e.colYLen[col], off = e.colOff[col];
                    sbyte below = e.colBelow[col], above = e.colAbove[col];
                    for (int cy = 0; cy < bh; cy++)
                    {
                        int bakCy = (extLo + cy) - e.extLo;
                        sbyte v;
                        if (bakCy < 0) v = -127;
                        else if (bakCy >= e.bh) v = 127;
                        else { int ys = bakCy; v = (ys < yLo) ? below : (ys < yLo + yLen) ? e.samples[off + (ys - yLo)] : above; }
                        colV1[cy] = v;
                        if (v < 0) sh = (extLo + cy) * s;
                    }
                    }
                    surfH1[(ix + overlap) * bw + (iz + overlap)] = sh;
                    int oc = ix * owned + iz;
                    int first = -1, last = -1;
                    for (int cy = 0; cy < bh; cy++)
                    {
                        int wy = extLo + cy; sbyte v = colV1[cy];
                        bool isDefault = (wy < fY) ? (v == -127) : (v == 127);
                        if (!isDefault) { if (first < 0) first = cy; last = cy; }
                    }
                    cOff[oc] = tot;
                    if (first < 0) { cStart[oc] = -1; cLen[oc] = 0; }
                    else { cStart[oc] = first; int len = last - first + 1; cLen[oc] = len; Array.Copy(colV1, first, scratch1, tot, len); tot += len; }
                }
                long _tpHyd = System.Diagnostics.Stopwatch.GetTimestamp();
                var band1 = new sbyte[tot]; Array.Copy(scratch1, 0, band1, 0, tot);
                PutSdf($"{ox},{oz}", new ZoneField { extLo = extLo, bh = bh, width = owned, colStart = cStart, colLen = cLen, colOff = cOff, band = band1, fullRes = true });
                PutSurfH((ox, oz), (bw, extLo, s, surfH1));
                long _tpEnd1 = System.Diagnostics.Stopwatch.GetTimestamp();
                // contiguous: read(TryGetBakeZone: disk + decompress) + hydrate(column loop) + finalize(band copy + cache put) = total
                _lastCarveSrc = $"bake1[{(xmode ? "cross" : "samples")} read={MsBetween(_tp0,_tpDec):F1} hydrate={MsBetween(_tpDec,_tpHyd):F1} finalize={MsBetween(_tpHyd,_tpEnd1):F1} total={MsBetween(_tp0,_tpEnd1):F1} bh={bh} owned={owned}]";
                return true;
            }

            if (e.colCross != null) { Log.LogWarning($"[ProceduralTerrain] v6 crossings bake at step>1 not supported yet ({ox},{oz}) — rebake at bakeStep=1."); return false; }
            int step = e.step;
            int nsx = e.nsx, nsy = e.nsy, nsz = e.nsz;
            float scale = 32f * s / 127f;

            // Rehydrate the sparse per-column bands into a dense coarse grid (reused buffer) that the
            // reconstruction below reads. For step==1 this grid is already full-res, so the tricubic
            // passes are an identity — correct, though not yet specialized to skip the work.
            int rawLen = nsx * nsy * nsz;
            if (_rehydrateScratch == null || _rehydrateScratch.Length < rawLen) _rehydrateScratch = new sbyte[rawLen];
            var raw = _rehydrateScratch;
            for (int xs = 0; xs < nsx; xs++)
            for (int zs = 0; zs < nsz; zs++)
            {
                int col = xs * nsz + zs;
                int yLo = e.colYLo[col], yLen = e.colYLen[col], off = e.colOff[col];
                sbyte below = e.colBelow[col], above = e.colAbove[col];
                for (int ys = 0; ys < nsy; ys++)
                    raw[(xs * nsy + ys) * nsz + zs] = (ys < yLo) ? below : (ys < yLo + yLen) ? e.samples[off + (ys - yLo)] : above;
            }
            long _tpRaw = System.Diagnostics.Stopwatch.GetTimestamp();

            int t1Len = bw * nsy * nsz, t2Len = bw * nsy * bw;
            if (_crTemp1.Length < t1Len) _crTemp1 = new float[t1Len];
            if (_crTemp2.Length < t2Len) _crTemp2 = new float[t2Len];
            var temp1 = _crTemp1;  // [cx, ys, zs]
            var temp2 = _crTemp2;  // [cx, ys, cz]  (X- and Z-expanded, coarse Y)

            // Only reconstruct the owned footprint + the interp halo the upsampler actually reaches past an owned
            // edge (2 coarse cells for Catmull-Rom, 1 for trilinear) — NOT the full overlap skirt. The skirt columns
            // beyond that halo are never consumed (owned-only SDF cache; FindCarvedSurfaceY indexes owned), so
            // reconstructing them is pure waste. Cuts ~⅓ off all three interp passes. (lattice unchanged: xs = cx/step)
            int haloV = (_bakeTrilinear ? 1 : 2) * step;
            int reconLo = Math.Max(0, overlap - haloV);
            int reconHi = Math.Min(bw, bw - overlap + haloV);

            // Pass 1: expand X
            for (int ys = 0; ys < nsy; ys++)
            for (int zs = 0; zs < nsz; zs++)
            for (int cx = reconLo; cx < reconHi; cx++)
            {
                float xf = (float)cx / step; int xsg = (int)xf; float tx = xf - xsg;
                int xs = xsg - e.cOrigin; if (xs < 0) xs = 0; else if (xs > nsx - 2) xs = nsx - 2;
                int xA = Math.Max(xs-1,0), xB=xs, xC=Math.Min(xs+1,nsx-1), xD=Math.Min(xs+2,nsx-1);
                temp1[(cx*nsy+ys)*nsz+zs] = InterpTap(raw[(xA*nsy+ys)*nsz+zs], raw[(xB*nsy+ys)*nsz+zs], raw[(xC*nsy+ys)*nsz+zs], raw[(xD*nsy+ys)*nsz+zs], tx);
            }
            long _tpX = System.Diagnostics.Stopwatch.GetTimestamp();
            // Pass 2: expand Z (coarse Y retained)
            for (int cx = reconLo; cx < reconHi; cx++)
            for (int ys = 0; ys < nsy; ys++)
            for (int cz = reconLo; cz < reconHi; cz++)
            {
                float zf = (float)cz / step; int zsg = (int)zf; float tz = zf - zsg;
                int zs = zsg - e.cOrigin; if (zs < 0) zs = 0; else if (zs > nsz - 2) zs = nsz - 2;
                int zA=Math.Max(zs-1,0), zB=zs, zC=Math.Min(zs+1,nsz-1), zD=Math.Min(zs+2,nsz-1);
                temp2[(cx*nsy+ys)*bw+cz] = InterpTap(temp1[(cx*nsy+ys)*nsz+zA], temp1[(cx*nsy+ys)*nsz+zB], temp1[(cx*nsy+ys)*nsz+zC], temp1[(cx*nsy+ys)*nsz+zD], tz);
            }
            long _tpZ = System.Diagnostics.Stopwatch.GetTimestamp();

            int width = bw - 2 * overlap;
            var surfH = new float[bw * bw];
            if (_colFloatScratch == null || _colFloatScratch.Length < bh) _colFloatScratch = new float[bh];
            if (_sparseScratch   == null || _sparseScratch.Length   < width * bh * width) _sparseScratch = new sbyte[width * bh * width];
            if (_colVScratch     == null || _colVScratch.Length     < bh) _colVScratch = new sbyte[bh];
            var colF = _colFloatScratch; var scratch = _sparseScratch; var colV = _colVScratch;
            var transBytes = new sbyte[bh]; var transHasOvr = new bool[bh];
            var colStart = new int[width * width]; var colLen = new int[width * width]; var colOff = new int[width * width];
            int total = 0, floorY = voxelFloorY;
            const float SAT = 120f;
            long yInterpTicks = 0, encodeTicks = 0;

            for (int cx = reconLo; cx < reconHi; cx++)
            for (int cz = reconLo; cz < reconHi; cz++)
            {
                long _ya = System.Diagnostics.Stopwatch.GetTimestamp();
                int cb = cx * nsy;   // temp2 base: (cb+ys)*bw + cz
                // Active coarse-Y band (near a transition); constant runs outside get nearest-neighbor.
                int bandLo = int.MaxValue, bandHi = int.MinValue;
                float prev = temp2[(cb + 0) * bw + cz];
                for (int ys = 0; ys < nsy; ys++)
                {
                    float v = temp2[(cb + ys) * bw + cz];
                    if (Math.Abs(v) < SAT || (ys > 0 && ((v < 0f) != (prev < 0f)))) { if (ys < bandLo) bandLo = ys; if (ys > bandHi) bandHi = ys; }
                    prev = v;
                }
                if (bandLo != int.MaxValue) { bandLo -= 2; bandHi += 2; }

                float sh = float.NaN;
                for (int cy = 0; cy < bh; cy++)
                {
                    int bakCy = (extLo + cy) - e.extLo;
                    float outv;
                    if (bakCy < 0) outv = -127f;
                    else if (bakCy >= e.bh) outv = 127f;
                    else
                    {
                        float yf = (float)bakCy / step; int ys = Math.Min((int)yf, nsy - 2); if (ys < 0) ys = 0;
                        if (ys >= bandLo && ys <= bandHi)
                        {
                            float ty = yf - ys; int yA=Math.Max(ys-1,0), yB=ys, yC=Math.Min(ys+1,nsy-1), yD=Math.Min(ys+2,nsy-1);
                            outv = InterpTap(temp2[(cb+yA)*bw+cz], temp2[(cb+yB)*bw+cz], temp2[(cb+yC)*bw+cz], temp2[(cb+yD)*bw+cz], ty);
                        }
                        else outv = temp2[(cb + Math.Min((int)(yf + 0.5f), nsy - 1)) * bw + cz];
                    }
                    float fv = outv * scale;
                    colF[cy] = fv;
                    if (fv < 0f) sh = (extLo + cy) * s;   // ascending → ends at topmost solid
                }
                surfH[cx * bw + cz] = sh;
                yInterpTicks += System.Diagnostics.Stopwatch.GetTimestamp() - _ya;

                // Owned columns → emit the sparse deviating run (same transition logic as the live fill).
                if (cx >= overlap && cx < overlap + width && cz >= overlap && cz < overlap + width)
                {
                    long _ea = System.Diagnostics.Stopwatch.GetTimestamp();
                    int col = (cx - overlap) * width + (cz - overlap);
                    Array.Clear(transHasOvr, 0, bh);
                    float av = colF[bh - 1];
                    for (int cy = bh - 2; cy >= 0; cy--)
                    {
                        float bv = colF[cy];
                        bool topSurf = av > 0f && bv <= 0f, botSurf = av <= 0f && bv > 0f;
                        if (topSurf || botSurf)
                        {
                            float d = av - bv; float t = Mathf.Clamp01(d != 0f ? (-bv) / d : 0.5f); sbyte lo, hi;
                            if (topSurf) { lo = (sbyte)(int)Math.Round(-t * 127f); hi = (sbyte)(int)Math.Round((1f - t) * 127f); }
                            else         { lo = (sbyte)(int)Math.Round(t * 127f);  hi = (sbyte)(int)Math.Round(-(1f - t) * 127f); }
                            transBytes[cy] = lo; transHasOvr[cy] = true; transBytes[cy + 1] = hi; transHasOvr[cy + 1] = true;
                        }
                        av = bv;
                    }
                    int first = -1, last = -1;
                    for (int cy = 0; cy < bh; cy++)
                    {
                        sbyte v = transHasOvr[cy] ? transBytes[cy] : ToSDFByte(colF[cy], s);
                        colV[cy] = v; int wy = extLo + cy;
                        bool isDefault = (wy < floorY) ? (v == -127) : (v == 127);
                        if (!isDefault) { if (first < 0) first = cy; last = cy; }
                    }
                    colOff[col] = total;
                    if (first < 0) { colStart[col] = -1; colLen[col] = 0; }
                    else { colStart[col] = first; int len = last - first + 1; colLen[col] = len; Array.Copy(colV, first, scratch, total, len); total += len; }
                    encodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - _ea;
                }
            }

            long _tpY = System.Diagnostics.Stopwatch.GetTimestamp();

            var band = new sbyte[total]; Array.Copy(scratch, 0, band, 0, total);
            string zoneKey = $"{ox},{oz}";
            PutSdf(zoneKey, new ZoneField { extLo = extLo, bh = bh, width = width, colStart = colStart, colLen = colLen, colOff = colOff, band = band, fullRes = true });
            PutSurfH((ox, oz), (bw, extLo, s, surfH));
            long _tpEnd = System.Diagnostics.Stopwatch.GetTimestamp();
            double _yi = yInterpTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double _enc = encodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _lastCarveSrc = $"bake[decode={MsBetween(_tp0,_tpDec):F1} raw={MsBetween(_tpDec,_tpRaw):F1} passX={MsBetween(_tpRaw,_tpX):F1} passZ={MsBetween(_tpX,_tpZ):F1} yrecon={MsBetween(_tpZ,_tpY):F1} finalize={MsBetween(_tpY,_tpEnd):F1} total={MsBetween(_tp0,_tpEnd):F1}]";
            Log.LogDebug($"[PT-serve] ({ox},{oz}) decode={MsBetween(_tp0,_tpDec):F1} raw={MsBetween(_tpDec,_tpRaw):F1} passX={MsBetween(_tpRaw,_tpX):F1} passZ={MsBetween(_tpX,_tpZ):F1} yrecon={MsBetween(_tpZ,_tpY):F1}[yinterp={_yi:F1} encode={_enc:F1}] finalize={MsBetween(_tpY,_tpEnd):F1} total={MsBetween(_tp0,_tpEnd):F1}ms");
            return true;
        }

        const float BakeSAT = 120f;   // |sample| >= this ⇒ saturated (constant) coarse sample

        static void StageBakeEntry(int ox, int oz, int bw, int bh, int extLo, float s, float[] buf)
        {
            int step = _bakeStep;
            int overlap = _overlap;
            // The overlap skirt is a live-carve device (blob fidelity across seams), consumed in-RAM during the
            // carve and NEVER served from a bake — every world point is owned by one zone holding its full SDF.
            // So we store only the owned footprint, plus (step>1 only) a 2-coarse-cell interp halo, which is all the
            // upsampler reaches past an owned edge. The full skirt is never stored at any step.
            bool dropSkirt = step == 1;
            int width = bw - 2 * overlap;
            int gOrig, cOrigin, nsx, nsz;
            if (dropSkirt)
            {
                gOrig = overlap; cOrigin = 0; nsx = nsz = width;        // step==1: owned only, no interp halo
            }
            else
            {
                // owned + 2-coarse-cell halo, aligned to the voxel-0 lattice. cOrigin = global coarse index of
                // stored column 0, so the load maps a voxel's coarse cell via xs = cx/step - cOrigin.
                int nsFull = (bw + step - 1) / step;
                const int haloC = 2;
                int ownedLoC = overlap / step, ownedHiC = (overlap + width - 1) / step;
                int cLo = Math.Max(0, ownedLoC - haloC), cHi = Math.Min(nsFull, ownedHiC + 1 + haloC);
                gOrig = 0; cOrigin = cLo; nsx = nsz = cHi - cLo;
            }
            int nsy  = (bh + step - 1) / step;
            int ncol = nsx * nsz;
            var colYLo   = new int[ncol];
            var colYLen  = new int[ncol];
            var colOff   = new int[ncol];
            var colBelow = new sbyte[ncol];
            var colAbove = new sbyte[ncol];
            var colV     = new sbyte[nsy];
            var packed   = new List<sbyte>(ncol * 4);

            // v6 crossings accumulators (allocated only when storing crossings)
            bool xmode = Plugin._bakeCrossings;
            var crossPacked = xmode ? new List<float>(ncol * 2) : null;
            var colNCross   = xmode ? new byte[ncol] : null;

            for (int xs = 0; xs < nsx; xs++)
            for (int zs = 0; zs < nsz; zs++)
            {
                int cx = dropSkirt ? (gOrig + xs) : Math.Min((cOrigin + xs) * step, bw - 1);
                int cz = dropSkirt ? (gOrig + zs) : Math.Min((cOrigin + zs) * step, bw - 1);
                for (int ys = 0; ys < nsy; ys++)
                {
                    int cy = Math.Min(ys * step, bh - 1);
                    colV[ys] = ToSDFByte(buf[(cx * bh + cy) * bw + cz], 32f * s);
                }
                int col = xs * nsz + zs;
                if (xmode)
                {
                    // Store the column as its sign-crossing y-positions. Compute the crossing fraction from the
                    // RAW float buf (full sub-voxel precision) — NOT the colV sbytes, which are quantized at the
                    // coarse 32*s scale and would snap the surface to ~0.25m steps (killing the inter-column
                    // variation that gives near-horizontal faces a real normal → black faces).
                    // Count (low 7 bits) + sign-of-below (high bit: 1 = solid/negative below).
                    int nc = 0;
                    for (int ys = 1; ys < nsy && nc < 127; ys++)
                    {
                        float a = buf[(cx * bh + Math.Min((ys - 1) * step, bh - 1)) * bw + cz];
                        float b = buf[(cx * bh + Math.Min(ys * step, bh - 1)) * bw + cz];
                        if ((a < 0f) != (b < 0f))
                        {
                            float t = (a != b) ? a / (a - b) : 0.5f;
                            crossPacked!.Add((ys - 1) + t);
                            nc++;
                        }
                    }
                    colNCross![col] = (byte)(nc | (buf[(cx * bh + 0) * bw + cz] < 0f ? 0x80 : 0));
                    continue;
                }
                // Active band: non-saturated or straddling a sign change; the rest is constant fill.
                int minA = int.MaxValue, maxA = int.MinValue;
                for (int ys = 0; ys < nsy; ys++)
                {
                    sbyte v = colV[ys];
                    bool active = Math.Abs((int)v) < BakeSAT || (ys > 0 && ((v < 0) != (colV[ys - 1] < 0)));
                    if (active) { if (ys < minA) minA = ys; if (ys > maxA) maxA = ys; }
                }
                colOff[col] = packed.Count;
                colBelow[col] = colV[0];
                colAbove[col] = colV[nsy - 1];
                if (minA == int.MaxValue) { colYLo[col] = 0; colYLen[col] = 0; }
                else
                {
                    colYLo[col]  = minA;
                    colYLen[col] = maxA - minA + 1;
                    for (int ys = minA; ys <= maxA; ys++) packed.Add(colV[ys]);
                }
            }

            // ROUND-TRIP VALIDATOR (pt_bakecheck): isolate the store→hydrate (stage C/D) corruption. Takes the CLEAN
            // live float SDF (buf), stores it to crossings exactly as above (incl. the ushort×256 quant + 127 cap),
            // hydrates it back, and compares the reconstructed surface to the live surface PER COLUMN. Flags corks
            // (store turns a column solid-to-top) and surface shifts, with the live height so we see ridge/trough
            // correlation. Worker-thread safe (writes a CSV; no Unity). Only runs for the next N baked zones.
            if (xmode && Plugin._bakeCheckRemaining > 0)
            {
                BakeRoundTripCheck(buf, bw, bh, extLo, s, ox, oz, nsx, nsz, cOrigin, step, dropSkirt, gOrig);
                System.Threading.Interlocked.Decrement(ref Plugin._bakeCheckRemaining);
            }

            // bw stays the FULL field width (serve-eligibility check + owned math on load); nsx/nsz record the
            // actually-stored grid (owned for step==1, full for step>1).
            var z = new BakeZone {
                extLo = extLo, bh = bh, bw = bw, step = step, nsx = nsx, nsy = nsy, nsz = nsz, cOrigin = cOrigin,
                colYLo = colYLo, colYLen = colYLen, colOff = colOff,
                colBelow = colBelow, colAbove = colAbove, samples = packed.ToArray(),
                colCross = xmode ? crossPacked!.ToArray() : null,
                colNCross = colNCross,
                crossSlope = 127f   // scale s: ±1 voxel across 127 (matches the live path's fine surface precision;
                                    // 127/32 was 32x coarser and snapped near-horizontal faces flat → black normals).
                                    // Per-zone stored, so pre-existing bakes keep their own slope and still hydrate.
            };
            // Bake in progress: a BAKE WORKER (off the main thread — WriteBakeFile runs under Task.Run) compresses
            // (off-lock, parallel) and appends straight to disk → RAM stays flat regardless of radius. A MAIN-THREAD
            // call here is a LIVE carve (a connected player generating a zone while the server bakes in the
            // background); it must NOT write into the bake file — that races the workers and corrupts the stream —
            // so it falls to the in-RAM staging dict instead, same as a non-bake live carve.
            // Rolling-bake capture: a rolling worker wants the zone handed back (it serializes + appends itself).
            if (_rollCapturing) { _rollCaptured = z; return; }
            bool bakeWorker = _bakeWriteStream != null
                && System.Threading.Thread.CurrentThread.ManagedThreadId != _mainThreadId;
            if (bakeWorker)
            {
                var blk = SerializeZoneBlock(ox, oz, z);
                lock (_bakeStreamLock)
                {
                    long off = _bakeWriteStream.Position;
                    _bakeWriteStream.Write(blk, 0, blk.Length);
                    _bakeWriteIndex.Add((ox, oz, off, blk.Length));
                }
            }
            else _bakePending[(ox, oz)] = z;
        }

        // SUB-VOXEL surface position from a crossing set, using the hydrate's parity rule (solid above the highest
        // crossing = belowSolid XOR (nc odd)). bh-1 if solid to the top (cork), the highest crossing (fractional) if
        // it ends in air, NaN if all air, bh-1 if all solid. Crossings ascending. No flooring → keeps sub-voxel detail.
        static float TopSurfPos(System.Collections.Generic.List<float> cross, bool belowSolid, int bh)
        {
            int nc = cross.Count;
            bool aboveSolid = belowSolid ^ ((nc & 1) == 1);
            if (aboveSolid) return bh - 1f;                                  // solid all the way up → cork
            if (nc == 0)    return belowSolid ? bh - 1f : float.NaN;
            return cross[nc - 1];                                            // sub-voxel surface at highest crossing
        }

        // Round-trip one zone's columns AND dump the full-res carve surface. For each column: live float SDF →
        // crossings (ushort×256 + 127-cap, exactly as stored) → hydrate → compare (sub-voxel). Dumps EVERY column's
        // live surface so the full-res carve can be hillshaded offline (is buf itself terraced?). The round-trip
        // divergence isolates store/hydrate; the snap metric (fraction of surfaces sitting on voxel boundaries)
        // measures terracing in buf directly, independent of storage.
        static void BakeRoundTripCheck(float[] buf, int bw, int bh, int extLo, float s,
                                       int ox, int oz, int nsx, int nsz, int cOrigin, int step, bool dropSkirt, int gOrig)
        {
            int nsy = (bh + step - 1) / step;
            var wg = WorldGenerator.instance;
            int overlap = _overlap;
            var live = new System.Collections.Generic.List<float>();
            var stored = new System.Collections.Generic.List<float>();
            var sb = new System.Text.StringBuilder();
            var dbgSurf = Plugin._dbgSurfH;
            sb.AppendLine("wx,wz,liveY,hydY,divM,rawGetH,carveH,ncTrue,capHit,ushortSat,corkIntroduced");
            int anom = 0, capHits = 0, satHits = 0, corks = 0, snapped = 0, finite = 0, liveIntRawFloat = 0; float worst = 0f;
            int worstWx = 0, worstWz = 0; float worstLive = 0f, worstHyd = 0f;
            for (int xs = 0; xs < nsx; xs++)
            for (int zs = 0; zs < nsz; zs++)
            {
                int cx = dropSkirt ? (gOrig + xs) : Math.Min((cOrigin + xs) * step, bw - 1);
                int cz = dropSkirt ? (gOrig + zs) : Math.Min((cOrigin + zs) * step, bw - 1);
                bool belowSolid = buf[(cx * bh + 0) * bw + cz] < 0f;
                live.Clear(); stored.Clear();
                int ncTrue = 0; bool sat = false;
                for (int ys = 1; ys < nsy; ys++)
                {
                    float a = buf[(cx * bh + Math.Min((ys - 1) * step, bh - 1)) * bw + cz];
                    float b = buf[(cx * bh + Math.Min(ys * step, bh - 1)) * bw + cz];
                    if ((a < 0f) != (b < 0f))
                    {
                        float t = (a != b) ? a / (a - b) : 0.5f, pos = (ys - 1) + t;
                        live.Add(pos); ncTrue++;
                        if (ncTrue <= 127)                                   // 127-count cap (high bits = sign)
                        {
                            if (Plugin._bakeCross32) stored.Add(pos);        // v7: float32, exact (no quant/overflow)
                            else
                            {
                                int q = (int)Math.Round(pos * 256f);         // v6: ushort×256 fixed-point store+read
                                if (q < 0) q = 0;
                                if (q > 65535) { q = 65535; sat = true; }
                                stored.Add(q / 256f);
                            }
                        }
                    }
                }
                float liveP = TopSurfPos(live, belowSolid, bh);
                float hydP  = TopSurfPos(stored, belowSolid, bh);
                float liveY = float.IsNaN(liveP) ? float.NaN : (extLo + liveP) * s;
                float hydY  = float.IsNaN(hydP)  ? float.NaN : (extLo + hydP)  * s;
                float div = (float.IsNaN(liveY) || float.IsNaN(hydY))
                          ? (float.IsNaN(liveY) == float.IsNaN(hydY) ? 0f : 999f)
                          : Math.Abs(hydY - liveY);
                bool capHit = ncTrue > 127;
                bool liveAbove = belowSolid ^ ((ncTrue & 1) == 1);
                bool hydAbove  = belowSolid ^ ((Math.Min(ncTrue, 127) & 1) == 1);
                bool corkIntro = hydAbove && !liveAbove;                      // store flips column to solid-to-top
                // snap metric: is the live surface sitting on a voxel boundary? (terracing in buf → surfaces cluster
                // at integer voxel positions; smooth terrain → fractional positions spread uniformly)
                if (!float.IsNaN(liveP))
                {
                    finite++;
                    float frac = liveP - (float)Math.Floor(liveP);
                    if (frac < 0.08f || frac > 0.92f) snapped++;
                }
                if (capHit) capHits++;
                if (sat) satHits++;
                if (corkIntro) corks++;
                if (div > 0.5f) { anom++; if (div > worst) { worst = div; worstWx = ox + cx; worstWz = oz + cz; worstLive = liveY; worstHyd = hydY; } }
                // SOURCE SPLIT: rawGetH = raw vanilla GetHeight (what the LIVE serve uses via context.Heights). liveY is
                // already GroundHeight/VanillaHeight.Sample (the BAKE path). SPARSE sample (every 8th col) because each
                // GetHeight re-runs the caldera canvas compose (SitesNear scan) — calling it per-column stalled the main
                // thread. If liveY is integer where rawGetH is a float, the snap is in VanillaHeight.Sample/m_baseHeights.
                float wxw = (ox - overlap + cx) * s, wzw = (oz - overlap + cz) * s;
                bool sample = wg != null && (xs & 7) == 0 && (zs & 7) == 0;
                float rawH = sample ? wg.GetHeight(wxw, wzw) : float.NaN;
                if (sample && !float.IsNaN(liveP) && !float.IsNaN(rawH))
                {
                    float lf = liveP - (float)Math.Floor(liveP);
                    float rf = rawH - (float)Math.Floor(rawH);
                    if ((lf < 0.02f || lf > 0.98f) && rf > 0.05f && rf < 0.95f) liveIntRawFloat++;
                }
                // carveH = the surface the carve actually used (VanillaFill h). If carveH is integer while rawGetH is float,
                // the integer is injected inside the carve's height path; if carveH==liveY==integer the SDF just reflects it.
                int di = cx * bw + cz;
                float carveH = (dbgSurf != null && di >= 0 && di < dbgSurf.Length) ? dbgSurf[di] : float.NaN;
                // dump EVERY column (full-res carve surface) so the terracing pattern renders offline; rawGetH on samples only
                sb.AppendLine($"{(int)wxw},{(int)wzw},{liveY:F2},{hydY:F2},{div:F2},{(sample ? rawH.ToString("F2") : "")},{carveH:F2},{ncTrue},{(capHit ? 1 : 0)},{(sat ? 1 : 0)},{(corkIntro ? 1 : 0)}");
            }
            int cols = nsx * nsz;
            float snapPct = finite > 0 ? 100f * snapped / finite : 0f;       // >~40% = buf surface is voxel-terraced
            string tag = (anom > 0 || capHits > 0 || satHits > 0) ? "ANOM" : "rtCLEAN";
            Plugin.Log.LogWarning($"[PT-bakecheck] zone({ox},{oz}) {tag} rtDivCols={anom}/{cols} corksIntro={corks} worst={worst:F2}m @({worstWx},{worstWz}) | countCap={capHits} sat={satHits} | SURF-SNAP={snapPct:F0}% liveInt&rawFloat={liveIntRawFloat} vanH={_vanillaHeight} cellXZ={Plugin._dbgCellXZ} cellY={Plugin._dbgCellY} (carveH≈rawGetH but liveY≠→compose recon) extLo={extLo} bh={bh} s={s}");
            try
            {
                string path = System.IO.Path.Combine(Plugin.PTConfigDir, $"bakecheck_{ox}_{oz}.csv");
                System.IO.File.WriteAllText(path, sb.ToString());
                // RAW buf SDF for the centre column — see the actual SDF shape (is it a clean linear ramp crossing at
                // a fractional Y, or a mode-rewritten/stepped profile?). cy, worldY, sdf, + the running-field base worldY-carveH.
                int ccx = nsx / 2, ccz = nsz / 2;
                int ccxB = dropSkirt ? (gOrig + ccx) : Math.Min((cOrigin + ccx) * step, bw - 1);
                int cczB = dropSkirt ? (gOrig + ccz) : Math.Min((cOrigin + ccz) * step, bw - 1);
                float cch = (dbgSurf != null && ccxB * bw + cczB < dbgSurf.Length) ? dbgSurf[ccxB * bw + cczB] : float.NaN;
                var cb = new System.Text.StringBuilder();
                cb.AppendLine($"# zone {ox},{oz} centre col world=({(ox - overlap + ccxB) * s},{(oz - overlap + cczB) * s}) carveH(effectiveH)={cch:F3}");
                cb.AppendLine("cy,worldY,sdf,baseSDF(worldY-carveH)");
                for (int cy = 0; cy < bh; cy++)
                {
                    float wyv = (extLo + cy) * s, sdf = buf[(ccxB * bh + cy) * bw + cczB];
                    cb.AppendLine($"{cy},{wyv:F1},{sdf:F3},{(wyv - cch):F3}");
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(Plugin.PTConfigDir, $"bakecol_{ox}_{oz}.csv"), cb.ToString());
                // FULL X-Y SLICE of buf at the centre Z row → render the wall cross-section offline: is the SURFACE
                // (zero-crossing) stepped across X, or smooth-with-a-stepped-field? One line per cy: worldY then buf per X.
                var sl = new System.Text.StringBuilder();
                sl.AppendLine($"# zone {ox},{oz} XY slice @centreZ nsx={nsx} bh={bh} extLo={extLo} s={s} cellXZ={Plugin._dbgCellXZ} cellY={Plugin._dbgCellY} composeMode={Plugin._composeMode}");
                for (int cy = 0; cy < bh; cy++)
                {
                    var row = new System.Text.StringBuilder(((extLo + cy) * s).ToString("F0"));
                    for (int xs2 = 0; xs2 < nsx; xs2++)
                    {
                        int cxB = dropSkirt ? (gOrig + xs2) : Math.Min((cOrigin + xs2) * step, bw - 1);
                        row.Append(',').Append(buf[(cxB * bh + cy) * bw + cczB].ToString("F2"));
                    }
                    sl.AppendLine(row.ToString());
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(Plugin.PTConfigDir, $"bakeslice_{ox}_{oz}.csv"), sl.ToString());
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[PT-bakecheck] CSV write failed: {e.Message}"); }
        }

        // ── Rolling-bake plumbing (called by RollingBake.cs; keeps all file/carve internals here) ──────────────
        // Open (or create) the cfgHash-keyed bake for live append. Reopens the serve handle read/write so the same
        // _bakeStream + _bakeStreamLock serve reads AND rolling appends (existing zone blocks never move → reads are
        // always of a stable region; only the trailing index is overwritten, under the lock). Returns false if the
        // world isn't ready. Idempotent-ish: safe to call once per world-arm.
        internal static bool RollingBakeOpen()
        {
            var wg = WorldGenerator.instance;
            if (wg == null) return false;
            if (_scale == null || _scale.Value <= 0f) _scale = ActiveScale();
            int seed = Plugin.WorldSeed();
            uint cfg = ComputeCfgHash();
            string path = BakeFilePath(seed, cfg);
            lock (_bakeStreamLock)
            {
                _netSlotsWritten.Clear();
                if (File.Exists(path))
                {
                    EnsureBakeLoaded();   // populate _bakeIndex + _bakeStream (read handle) if not already
                    try { _bakeStream?.Dispose(); } catch { }
                    _bakeStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                    // footer (last 8 bytes) = index offset = where the zone-block region ends.
                    _bakeStream.Seek(-8, SeekOrigin.End);
                    var fr = new BinaryReader(_bakeStream, System.Text.Encoding.UTF8, true);
                    _rollZoneDataEnd = fr.ReadInt64();
                    _rollIndex = new List<(int, int, long, int)>(_bakeIndex?.Count ?? 0);
                    if (_bakeIndex != null) foreach (var kv in _bakeIndex) _rollIndex.Add((kv.Key.Item1, kv.Key.Item2, kv.Value.off, kv.Value.len));
                    if (_bakeNetIndex != null) foreach (var kv in _bakeNetIndex) _rollIndex.Add((NetSlotOx, kv.Key, kv.Value.off, kv.Value.len));
                    else _bakeNetIndex = new Dictionary<int, (long off, int len)>();
                    _bakeCrossings = _bakeFileV6;   // append in the file's existing format
                    _bakeCross32   = Plugin._bakeFileCross32;
                    Plugin.Log.LogInfo($"[PT-rolling] opened existing bake ({_rollIndex.Count} zones, v{(_bakeFileCross32 ? 7 : _bakeFileV6 ? 6 : 5)}) for append → {path}");
                }
                else
                {
                    Directory.CreateDirectory(PTConfigDir);
                    _bakeStream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
                    var bw = new BinaryWriter(_bakeStream, System.Text.Encoding.UTF8, true);
                    bw.Write(0x564F5846u);
                    bw.Write((ushort)(_bakeCross32 ? 7 : (_bakeCrossings ? 6 : 5)));
                    bw.Write((ulong)(uint)seed);
                    bw.Write(cfg);
                    bw.Write((uint)0);           // zone count (patched each flush)
                    bw.Flush();
                    _rollZoneDataEnd = _bakeStream.Position;   // 22
                    _rollIndex = new List<(int, int, long, int)>();
                    _bakeData = null;
                    _bakeIndex = new Dictionary<(int, int), (long off, int len)>();
                    _bakeNetIndex = new Dictionary<int, (long off, int len)>();
                    _bakeFileStep = _bakeStep;
                    Plugin._bakeFileV6 = _bakeCrossings;
                    Plugin._bakeFileCross32 = _bakeCross32;
                    _bakeLoadAttempted = true;   // we now OWN the (RW) handle — stop the serve loader from reopening it read-only and clobbering our writes
                    RollingWriteIndexFooterLocked();   // make the empty file valid/loadable
                    Plugin.Log.LogInfo($"[PT-rolling] created new bake (v{(_bakeCross32 ? 7 : _bakeCrossings ? 6 : 5)}) → {path}");
                }
                // Networks built before the rolling file was writable (warm-up at world start) land now.
                foreach (var (nk, nb) in _pendingNetBlobs) AppendNetLocked(nk, nb);
                _pendingNetBlobs.Clear();
            }
            return true;
        }

        internal static List<(int ox, int oz)> RollingPersistedKeys()
        {
            var r = new List<(int, int)>();
            lock (_bakeStreamLock) if (_rollIndex != null) foreach (var e in _rollIndex) if (e.ox != NetSlotOx) r.Add((e.ox, e.oz));
            return r;
        }

        // Carve one zone for persistence; returns its serialized block, or false if the zone is unmodified (nothing
        // to bake — it live-carves cheaply). Runs on a rolling worker thread (ThreadStatic capture is thread-local).
        internal static bool RollingCarveBlock(int ox, int oz, out byte[] blk, out int len)
        {
            blk = null; len = 0;
            var wg = WorldGenerator.instance;
            if (wg == null) return false;
            float s = ActiveScale();
            // Carve at BAKE resolution (full), not the live coarse res — thread-local so concurrent main-thread live
            // carves keep their own coarse res. Matches what WriteBakeFile does globally for a full pt_bake.
            _coarseOverrideXZ = _bakeCoarseXZ; _coarseOverrideY = _bakeCoarseY;
            _rollCapturing = true; _rollCaptured = null;
            bool claimed = ClaimZone((ox, oz));   // neighbours' EnsureFixpoint waits for this carve instead of redoing it
            try
            {
                var (yLo, yHi) = ComputeYBoundsPublic(ox, oz, 64, s, wg);
                Carve(null, ox, oz, 64, yLo, yHi);
            }
            finally { _rollCapturing = false; _coarseOverrideXZ = 0; _coarseOverrideY = 0; if (claimed) ReleaseZone((ox, oz)); }
            var z = _rollCaptured; _rollCaptured = null;
            if (z == null) return false;
            _freshCarved[(ox, oz)] = z;   // kept in RAM so the re-skin after flush never reads back what was just written
            blk = SerializeZoneBlockPooled(ox, oz, z, out len);   // pooled buffer; flush returns it to the pool
            return true;
        }

        // Atomically append a batch of carved blocks, rewrite the (small) index + footer, and update the serve index.
        // The file is a complete valid bake after every call; a crash between calls only loses the un-flushed RAM batch.
        internal static int RollingBakeFlush(List<(int ox, int oz, byte[] blk, int len)> blocks)
        {
            if (blocks == null || blocks.Count == 0) return 0;
            try
            {
                lock (_bakeStreamLock)
                {
                    if (_bakeStream == null || _rollIndex == null) return 0;
                    _bakeStream.Seek(_rollZoneDataEnd, SeekOrigin.Begin);   // overwrite the old trailing index with new blocks
                    var bw = new BinaryWriter(_bakeStream, System.Text.Encoding.UTF8, true);
                    var added = new List<(int ox, int oz, long off, int len)>(blocks.Count);
                    foreach (var (ox, oz, blk, len) in blocks)
                    {
                        long off = _bakeStream.Position;
                        bw.Write(blk, 0, len);
                        added.Add((ox, oz, off, len));
                        _rollIndex.Add((ox, oz, off, len));
                    }
                    _rollZoneDataEnd = _bakeStream.Position;
                    RollingWriteIndexFooterLocked();
                    if (_bakeIndex != null) foreach (var e in added) _bakeIndex[(e.ox, e.oz)] = (e.off, e.len);
                    foreach (var e in added)
                        if (_freshCarved.TryRemove((e.ox, e.oz), out var fz)) { _freshServe[(e.ox, e.oz)] = fz; _reserveQueue.Enqueue((e.ox, e.oz)); }
                }
            }
            finally   // return every pooled buffer, even on the early-out above → no pool leak
            {
                foreach (var b in blocks) System.Buffers.ArrayPool<byte>.Shared.Return(b.blk);
            }
            return blocks.Count;
        }

        // ---- Corridor networks stored in the bake ----------------------------------------------------------------
        // A network is a pure function of (seed, cfg, location set, its args); the file is already keyed by seed+cfg
        // and the block key hashes the location graph + args. Stored as an index entry with ox = NetSlotOx and
        // oz = key, so older readers just see one zone they never ask for. Appended through the rolling path.
        internal const int NetSlotOx = int.MinValue;
        internal static Dictionary<int, (long off, int len)>? _bakeNetIndex;
        static readonly HashSet<int> _netSlotsWritten = new HashSet<int>();
        static readonly List<(int key, byte[] blob)> _pendingNetBlobs = new List<(int, byte[])>();

        // Bake first, then the world-level sidecar store (CorridorSync.cs) — the server has no bake.
        internal static byte[]? TryReadNetBlob(int key) => TryReadNetBlobBake(key) ?? CorrStoreRead(key);

        static byte[]? TryReadNetBlobBake(int key)
        {
            EnsureBakeLoaded();
            lock (_bakeStreamLock)
            {
                if (_bakeStream == null || _bakeNetIndex == null || !_bakeNetIndex.TryGetValue(key, out var loc)) return null;
                try
                {
                    var b = new byte[loc.len];
                    _bakeStream.Seek(loc.off, SeekOrigin.Begin);
                    int read = 0;
                    while (read < loc.len) { int n = _bakeStream.Read(b, read, loc.len - read); if (n <= 0) return null; read += n; }
                    return b;
                }
                catch (Exception e) { Log.LogWarning($"[PT-corridornet] bake read failed: {e.Message}"); return null; }
            }
        }

        internal static void SaveNetBlob(int key, byte[] blob)
        {
            lock (_bakeStreamLock)
            {
                if (_bakeStream != null && _bakeStream.CanWrite && _rollIndex != null) AppendNetLocked(key, blob);
                else { _pendingNetBlobs.RemoveAll(p => p.key == key); _pendingNetBlobs.Add((key, blob)); }
            }
            CorrStoreWrite(key, blob);   // always persisted as world data, bake or not

        }

        // Caller holds _bakeStreamLock and the rolling stream is open.
        static void AppendNetLocked(int key, byte[] blob)
        {
            if (_bakeNetIndex == null) _bakeNetIndex = new Dictionary<int, (long off, int len)>();
            // One block per network slot (slot = the mode's args). A stale one is replaced, at most once per session,
            // so a graph that keeps changing can't grow the file without bound.
            if (!_netSlotsWritten.Add(key)) return;
            try
            {
                if (_bakeNetIndex.Remove(key)) _rollIndex.RemoveAll(e => e.ox == NetSlotOx && e.oz == key);
                _bakeStream.Seek(_rollZoneDataEnd, SeekOrigin.Begin);
                long off = _bakeStream.Position;
                _bakeStream.Write(blob, 0, blob.Length);
                _rollZoneDataEnd = _bakeStream.Position;
                _rollIndex.Add((NetSlotOx, key, off, blob.Length));
                _bakeNetIndex[key] = (off, blob.Length);
                RollingWriteIndexFooterLocked();
                Log.LogInfo($"[PT-corridornet] saved network {key:X8} to bake ({blob.Length / 1024f:F0} KB)");
            }
            catch (Exception e) { Log.LogWarning($"[PT-corridornet] bake save failed: {e}"); }
        }

        // Write the full index + footer at _rollZoneDataEnd and patch the header zone count. Caller holds _bakeStreamLock.
        static void RollingWriteIndexFooterLocked()
        {
            _bakeStream.Seek(_rollZoneDataEnd, SeekOrigin.Begin);
            var bw = new BinaryWriter(_bakeStream, System.Text.Encoding.UTF8, true);
            foreach (var e in _rollIndex) { bw.Write(e.ox); bw.Write(e.oz); bw.Write(e.off); bw.Write(e.len); }
            bw.Write(_rollZoneDataEnd);           // footer: index offset
            bw.Flush();
            _bakeStream.SetLength(_bakeStream.Position);   // drop any leftover from a previously-longer index
            _bakeStream.Seek(18, SeekOrigin.Begin);        // countPos (magic4+ver2+seed8+cfg4)
            bw.Write((uint)_rollIndex.Count);
            bw.Flush();
        }

        internal static void RollingBakeClose()
        {
            lock (_bakeStreamLock)
            {
                try { if (_bakeStream != null && _rollIndex != null) RollingWriteIndexFooterLocked(); } catch { }
                _rollIndex = null;
            }
        }

        // Read the (ox,oz)→(off,len) index of a streamed v5/v6 bake from an open stream. Sets indexOff/ver.
        static Dictionary<(int, int), (long off, int len)> ReadStreamedIndex(Stream fs, out long indexOff, out ushort ver)
        {
            var br = new BinaryReader(fs, System.Text.Encoding.UTF8, true);
            fs.Seek(0, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x564F5846u) throw new InvalidDataException("bad magic");
            ver = br.ReadUInt16();
            br.ReadUInt64(); br.ReadUInt32();     // seed, cfgHash
            int cnt = (int)br.ReadUInt32();
            fs.Seek(-8, SeekOrigin.End);
            indexOff = br.ReadInt64();
            var d = new Dictionary<(int, int), (long, int)>(Math.Max(0, cnt));
            fs.Seek(indexOff, SeekOrigin.Begin);
            for (int i = 0; i < cnt; i++)
            {
                int ox = br.ReadInt32(), oz = br.ReadInt32();
                long off = br.ReadInt64(); int len = br.ReadInt32();
                d[(ox, oz)] = (off, len);
            }
            return d;
        }

        // Finalize a server-bake download: write to a .part file, UNION in any rolled-only zones from an existing
        // local bake (same seed+cfgHash → identical deterministic zones; we keep ones the server didn't send, e.g.
        // rolled ahead of the server's bake radius), then atomically promote over the real path. Caller must have
        // stopped the rolling worker first so nothing holds the file. Merge only within the same format version.
        internal static void RollingMergeAndPromoteDownload(byte[] serverData, int seed, uint cfgHash)
        {
            string path = BakeFilePath(seed, cfgHash);
            string part = path + ".part";
            Directory.CreateDirectory(PTConfigDir);
            lock (_bakeStreamLock)
            {
                File.WriteAllBytes(part, serverData);
                int added = 0;
                try
                {
                    if (File.Exists(path))
                    {
                        using var rolled = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                        using var partfs = new FileStream(part, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 20);
                        var srv = ReadStreamedIndex(partfs, out long srvIndexOff, out ushort srvVer);
                        var rol = ReadStreamedIndex(rolled, out _, out ushort rolVer);
                        if (srvVer == rolVer)
                        {
                            var extra = new List<KeyValuePair<(int, int), (long off, int len)>>();
                            foreach (var kv in rol) if (!srv.ContainsKey(kv.Key)) extra.Add(kv);
                            if (extra.Count > 0)
                            {
                                var full = new List<(int ox, int oz, long off, int len)>(srv.Count + extra.Count);
                                foreach (var kv in srv) full.Add((kv.Key.Item1, kv.Key.Item2, kv.Value.off, kv.Value.len));
                                partfs.Seek(srvIndexOff, SeekOrigin.Begin);   // overwrite the server index with the rolled-only blocks
                                var bw = new BinaryWriter(partfs, System.Text.Encoding.UTF8, true);
                                foreach (var kv in extra)
                                {
                                    long off = partfs.Position;
                                    var buf = new byte[kv.Value.len];
                                    rolled.Seek(kv.Value.off, SeekOrigin.Begin);
                                    int rd = 0; while (rd < buf.Length) { int r = rolled.Read(buf, rd, buf.Length - rd); if (r <= 0) break; rd += r; }
                                    bw.Write(buf, 0, buf.Length);
                                    full.Add((kv.Key.Item1, kv.Key.Item2, off, buf.Length));
                                }
                                long newIndexOff = partfs.Position;
                                foreach (var e in full) { bw.Write(e.ox); bw.Write(e.oz); bw.Write(e.off); bw.Write(e.len); }
                                bw.Write(newIndexOff);
                                bw.Flush();
                                partfs.SetLength(partfs.Position);
                                partfs.Seek(18, SeekOrigin.Begin); bw.Write((uint)full.Count); bw.Flush();
                                added = extra.Count;
                            }
                        }
                        else Log.LogWarning($"[ProceduralTerrain] bake merge skipped: rolled v{rolVer} != server v{srvVer} — taking server bake.");
                    }
                }
                catch (Exception e) { Log.LogWarning($"[ProceduralTerrain] bake merge failed ({e.Message}) — taking server bake as-is."); }

                CloseBakeStream();   // release any read handle on the real path before replacing it
                if (File.Exists(path)) File.Delete(path);
                File.Move(part, path);
                Log.LogInfo($"[ProceduralTerrain] bake download promoted{(added > 0 ? $" (merged {added} rolled-only zones)" : "")} → {path}");
            }
        }

        static void WriteBakeFile(float radius) => WriteBakeFile(radius, 0f, 0f);

        // centerX/centerZ: world-space centre of the baked disc (0,0 = world origin, the default). pt_bake [radius] player
        // passes the player's position so you can bake a region around wherever you are instead of spawn.
        static void WriteBakeFile(float radius, float centerX, float centerZ)
        {
            var wg = WorldGenerator.instance;
            if (wg == null) { Log.LogWarning("[ProceduralTerrain] bake: WorldGenerator not ready."); return; }
            if (_scale == null || _scale.Value <= 0f)
            {
                float resolved = _scaleField != null ? (float)_scaleField.GetValue(null)! : 0f;
                _scale = resolved > 0f ? resolved : 1f;
                Log.LogInfo($"[ProceduralTerrain] bake: scale resolved to {_scale} (raw={resolved})");
            }
            float s = _scale.Value;
            int seed = Plugin.WorldSeed();
            uint cfgHash = ComputeCfgHash();

            // Enumerate every zone origin within radius and ensure it's staged.
            const int zoneW = 64;
            int zoneR = radius > 0f ? (int)Math.Ceiling(radius / (zoneW * s)) : 0;

            // Valheim zone grid: zone at index 0 is centered at world origin,
            // so its XZ origin (lower-left corner) is at -zoneSize/2 = -32 world units.
            // In voxel coords: gridOffset = -(int)(32f / s), mod zoneW to get positive form.
            int gridOffset = ((-(int)(32f / s)) % zoneW + zoneW) % zoneW;
            Log.LogDebug($"[ProceduralTerrain] bake: zone grid offset={gridOffset}");

            // Centre the disc on (centerX,centerZ): find the nearest zone-origin index to it, then iterate the
            // ±zoneR ring around that index (default 0,0 → centre zone = origin). Voxel-coord centre = world/scale.
            int centerOX = (int)Math.Round((centerX / s - gridOffset) / zoneW);
            int centerOZ = (int)Math.Round((centerZ / s - gridOffset) / zoneW);
            if (centerX != 0f || centerZ != 0f)
                Log.LogInfo($"[ProceduralTerrain] bake: centred on world ({centerX:F0},{centerZ:F0}) → zone index ({centerOX},{centerOZ}).");

            // Discard all cached bake data so every zone gets re-carved fresh.
            _bakePending.Clear();
            _bakeData = null;

            // Collect zones to carve (not already loaded from file at current step).
            var toCarve = new List<(int ox, int oz)>();
            for (int dox = -zoneR; dox <= zoneR; dox++)
            for (int doz = -zoneR; doz <= zoneR; doz++)
            {
                int ox = (centerOX + dox) * zoneW + gridOffset;
                int oz = (centerOZ + doz) * zoneW + gridOffset;
                float wx = ox * s, wz = oz * s;
                float ddx = wx - centerX, ddz = wz - centerZ;
                if (radius > 0f && ddx * ddx + ddz * ddz > radius * radius) continue;
                if (_bakeFileStep == _bakeStep && IsZoneBaked(ox, oz)) continue;
                toCarve.Add((ox, oz));
            }
            // The bake is PURELY PROCEDURAL — location groundwork is NOT frozen in. It's applied as a live
            // overlay at load (PTGenerator.Generate), so the bake needs no location data (cold-bakeable,
            // deterministic) and groundwork is always applied with modifiers present + cached for revisit.

            int threads = Math.Max(1, Environment.ProcessorCount - 1);
            Log.LogInfo($"[ProceduralTerrain] bake: {toCarve.Count} zones to carve (radius={radius:F0}m, threads={threads})...");
            var bakeSw = System.Diagnostics.Stopwatch.StartNew();
            int doneCount = 0;
            bool cancelled = false;
            lock (_etaLock) { _etaLastN = 0; _etaLastSec = 0f; _etaEmaSecPerZone = 0f; }
            Plugin._bakeProgressTotal = toCarve.Count;
            Plugin._bakeProgressDone  = 0;

            // Gather preserved existing zones (incremental bakes) as compressed blocks BEFORE truncating the
            // output file — un-recarved zones get block-copied into the new file so they survive. Zero for a
            // full / cfg-changed bake. Held compressed in RAM (small), not as the multi-GB decompressed set.
            var preserved = new List<(int ox, int oz, byte[] blk)>();
            {
                var carveSet = new HashSet<(int, int)>(toCarve);
                var existingKeys = new List<(int, int)>();
                if (_bakeData != null) existingKeys.AddRange(_bakeData.Keys);
                else if (_bakeIndex != null) existingKeys.AddRange(_bakeIndex.Keys);
                foreach (var key in existingKeys)
                    if (!carveSet.Contains(key) && TryGetBakeZone(key.Item1, key.Item2, out var zz))
                        preserved.Add((key.Item1, key.Item2, SerializeZoneBlock(key.Item1, key.Item2, zz)));
            }

            string path = BakeFilePath(seed, cfgHash);
            Directory.CreateDirectory(PTConfigDir);
            CloseBakeStream();   // release the old read handle before overwriting the file

            // v4 STREAMED format written INCREMENTALLY: header, preserved blocks, then each freshly-carved zone
            // appended straight from its bake worker (StageBakeEntry → _bakeWriteStream) so peak RAM stays flat
            // regardless of radius; finally the offset index + footer. The zone count isn't known up front
            // (streamed), so it's written as a placeholder and patched in after the carve.
            // Write to a temp file and promote on success, so a killed/interrupted bake can't clobber an existing
            // good bake (what bit us once: an aborted 10k overwrote a working 5k, leaving cnt=0 + no footer).
            string tmpPath = path + ".tmp";
            var index = new List<(int ox, int oz, long off, int len)>(toCarve.Count + preserved.Count);
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            using (var bw2 = new BinaryWriter(fs))
            {
                bw2.Write(0x564F5846u);          // magic
                bw2.Write((ushort)(Plugin._bakeCross32 ? 7 : (Plugin._bakeCrossings ? 6 : 5)));  // v5=dense; v6=crossings ushort×256; v7=crossings float32
                bw2.Write((ulong)(uint)seed);
                bw2.Write(cfgHash);
                long countPos = fs.Position;
                bw2.Write((uint)0);              // zone count placeholder — patched after the carve

                foreach (var (pox, poz, blk) in preserved)
                { long off = fs.Position; bw2.Write(blk, 0, blk.Length); index.Add((pox, poz, off, blk.Length)); }
                bw2.Flush();

                // Freshly-carved zones stream into fs via StageBakeEntry during the parallel carve below.
                _bakeWriteStream = fs;
                _bakeWriteIndex  = index;
                _parallelBakeActive = true;
                // Carve at BAKE res (full by default), decoupled from live coarseXZ/coarseY. Restored in finally.
                int liveCoarseXZ = Plugin._coarseXZ, liveCoarseY = Plugin._coarseY;
                Plugin._coarseXZ = Plugin._bakeCoarseXZ; Plugin._coarseY = Plugin._bakeCoarseY;
                Log.LogInfo($"[ProceduralTerrain] bake carve res: coarseXZ={Plugin._coarseXZ} coarseY={Plugin._coarseY} (live was {liveCoarseXZ}/{liveCoarseY})");
                BakeStats.Begin(toCarve.Count);
                try
                {
                    // NoBuffering dynamic partitioner: hand out ONE zone at a time so an idle worker immediately
                    // grabs the next, instead of the default range partitioner giving each worker a contiguous
                    // chunk of the raster-ordered list (which clusters the slow island-removal mountain zones onto
                    // a few workers while the rest idle → long tail). Spreads slow zones across all cores.
                    System.Threading.Tasks.Parallel.ForEach(
                        System.Collections.Concurrent.Partitioner.Create(toCarve, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering),
                        new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = Plugin._bakeCts?.Token ?? System.Threading.CancellationToken.None },
                        zone =>
                        {
                            var (zox, zoz) = zone;
                            var (yLo, yHi) = ComputeYBounds(zox, zoz, zoneW, s, wg);
                            // Per-zone guard: a throw on a bake worker otherwise surfaces as an AggregateException
                            // to the bake caller and (if unhandled) silently kills the process — no [PT] Carve,
                            // since that catch only covers the live main-thread path. Log the zone + full stack so
                            // a managed failure (e.g. an indexing bug at fine coarseXZ) is diagnosable, not fatal.
                            var zsw = System.Diagnostics.Stopwatch.StartNew();
                            try
                            {
                                // Purely procedural carve — groundwork is a live overlay applied at load, not baked.
                                Carve(null, zox, zoz, zoneW, yLo, yHi);
                            }
                            catch (Exception ce)
                            {
                                Log.LogError($"[ProceduralTerrain] bake Carve threw at zone ({zox},{zoz}) coarseXZ={Plugin._coarseXZ} coarseY={Plugin._coarseY}: {ce.GetType().Name}: {ce.Message}\n{ce.StackTrace}");
                            }
                            zsw.Stop();
                            int n = System.Threading.Interlocked.Increment(ref doneCount);
                            BakeStats.Record(n - 1, zox, zoz, zsw.ElapsedTicks * 1000f / System.Diagnostics.Stopwatch.Frequency);
                            Plugin._bakeProgressDone = n;
                            if (n % 50 == 0 || n == toCarve.Count)
                            {
                                // Progress is best-effort — a transient RPC/ZPackage hiccup must NOT abort the whole
                                // bake (that throws out of the ForEach and leaves a half-written file). Guard it.
                                try
                                {
                                    float elapsed = bakeSw.ElapsedMilliseconds / 1000f;
                                    float eta;
                                    lock (_etaLock)
                                    {
                                        float dSec = elapsed - _etaLastSec;
                                        int   dN   = n - _etaLastN;
                                        if (dN > 0 && dSec > 0f)   // trailing wall-seconds per completed zone, EMA-smoothed
                                        {
                                            float recent = dSec / dN;
                                            _etaEmaSecPerZone = _etaEmaSecPerZone <= 0f ? recent : _etaEmaSecPerZone * 0.6f + recent * 0.4f;
                                            _etaLastN = n; _etaLastSec = elapsed;
                                        }
                                        float spz = _etaEmaSecPerZone > 0f ? _etaEmaSecPerZone : (n > 0 ? elapsed / n : 0f);
                                        eta = spz * (toCarve.Count - n);
                                    }
                                    Log.LogInfo($"[ProceduralTerrain] bake: {n}/{toCarve.Count} zones — {FmtMMSS(eta)} remaining ({FmtMMSS(elapsed)} elapsed)");
                                    var prog = new ZPackage();
                                    prog.Write(n); prog.Write(toCarve.Count);
                                    ZRoutedRpc.instance?.InvokeRoutedRPC(ZRoutedRpc.Everybody, "PTBakeProgress", prog);
                                }
                                catch (Exception pe) { Log.LogWarning($"[ProceduralTerrain] bake progress report failed (continuing): {pe.Message}"); }
                            }
                        });
                }
                catch (OperationCanceledException)
                {
                    // pt_cancel: fall through to the index/footer write below so the zones carved so far land as a
                    // VALID, loadable partial bake (the NoBuffering partitioner hands out zones densely → the
                    // completed set is a contiguous prefix, not scattered holes).
                    cancelled = true;
                    Log.LogInfo($"[ProceduralTerrain] bake cancelled after {index.Count} zones; finalizing partial bake.");
                }
                catch (Exception bex)
                {
                    // An abort out of the ForEach (not a per-zone throw — those are caught above) must still fall
                    // through to the index/footer write below, so we finalize a VALID bake of the zones completed
                    // so far instead of leaving a headers-only file with no footer (unloadable).
                    Log.LogError($"[ProceduralTerrain] bake aborted mid-run after {index.Count} zones; finalizing partial bake: {bex.GetType().Name}: {bex.Message}\n{bex.StackTrace}");
                }
                finally { _parallelBakeActive = false; _bakeWriteStream = null; _bakeWriteIndex = null;
                          Plugin._coarseXZ = liveCoarseXZ; Plugin._coarseY = liveCoarseY; }   // restore live carve res

                bw2.Flush();
                long indexOff = fs.Position;
                foreach (var e in index) { bw2.Write(e.ox); bw2.Write(e.oz); bw2.Write(e.off); bw2.Write(e.len); }
                bw2.Write(indexOff);             // footer: where the index begins
                bw2.Flush();
                fs.Seek(countPos, SeekOrigin.Begin);
                bw2.Write((uint)index.Count);    // patch the real zone count
                bw2.Flush();
            }

            // Footer written → the temp file is a complete, valid bake. Promote it over any prior bake atomically
            // (reaching here means we didn't die mid-write; a killed process leaves the .tmp and the old file intact).
            CloseBakeStream();   // release any read handle on the target so the delete/rename isn't blocked by our own lock
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmpPath, path);

            // Switch straight to streaming from the file we just wrote (it was written incrementally, never
            // held whole in RAM) — reopen read-only and index by offset.
            _bakeData = null;
            var idx2 = new Dictionary<(int, int), (long, int)>(index.Count);
            foreach (var e in index) idx2[(e.ox, e.oz)] = (e.off, e.len);
            _bakeIndex  = idx2;
            _bakeStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _bakeFileStep = _bakeStep;
            Plugin._bakeFileV6 = _bakeCrossings;   // just-written format — reads must match (loader sets this; the post-bake rewire bypasses it)
            Plugin._bakeFileCross32 = _bakeCross32;
            _bakeZoneCache.Clear(); _bakeCacheOrder.Clear();   // drop any zones decoded against the old file/format
            _bakePending.Clear();
            long bakeSecs = bakeSw.ElapsedMilliseconds / 1000;
            float zps = bakeSecs > 0 ? index.Count / (float)bakeSecs : 0f;
            Log.LogInfo($"[ProceduralTerrain] Bake written (v{(_bakeCrossings ? 6 : 5)} streamed): {index.Count} zones in {bakeSecs / 60}:{bakeSecs % 60:00} ({zps:F1} zones/s), radius={radius:F0}m → {path}");
            // Sidecar stats JSON (never affects the .bin / serve path). index.Count includes preserved zones; the
            // per-zone timing array only covers freshly carved zones (toCarve), so pass both.
            BakeStats.Write(path, seed, cfgHash, toCarve.Count, index.Count - toCarve.Count,
                            bakeSw.Elapsed.TotalSeconds, threads, Plugin._bakeCoarseXZ, Plugin._bakeCoarseY,
                            radius, centerX, centerZ, _bakeCrossings, cancelled);
        }

        // ── Hot-reload: re-run the full voxel pipeline on every loaded zone ───────
        internal static void ResetWorldState()
        {
            RollingBake.Stop();   // flush + join the rolling worker BEFORE CloseBakeStream disposes _bakeStream
            ResetCorridorSync();
            LoadBiomeConfig();
            _bakePending.Clear();
            _bakeData = null;
            CloseBakeStream();
            _bakeLoadAttempted = false;
            _sdfCache.Clear();
            _ptHeightmapWritten.Clear();   // FarLands gate — must not leak captured-zone state across worlds
            _heightCache.Clear();
            VanillaHeight.Clear();
            lock (_surfHCache) _surfHCache.Clear();
            _zoneFaceCache.Clear(); _zoneFaceEverValid.Clear(); System.Threading.Interlocked.Exchange(ref ZoneFaceBytes, 0);
            NeighborFieldCache.Clear();
            _locationPositions.Clear();
            _locationsCached = false;
            _noisePool       = null;
            _warpX           = null;
            _warpY           = null;
            _warpZ           = null;
            _warpX2          = null;
            _warpY2          = null;
            _warpZ2          = null;
            _hmWarpX         = null;
            _hmWarpZ         = null;
        }

        // ── Re-skin zones when their bake lands ──────────────────────────────────────────────────────────────
        // A loaded zone that was live-carved (coarse) stays coarse until it unloads, even after the rolling bake
        // writes its full-res version. When a flush lands we re-skin those zones in place.
        // The first attempt (9661995, reverted c0f1c3a) re-read each zone from the file straight after writing it and
        // got "Corrupted data" on many. This one never reads back: the worker's in-memory zone is pinned in
        // _freshServe (checked by TryGetBakeZone, under _bakeStreamLock) until the drain hands it to the normal cache.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), BakeZone> _freshCarved = new();
        static readonly Dictionary<(int, int), BakeZone> _freshServe = new();
        internal static readonly System.Collections.Concurrent.ConcurrentQueue<(int, int)> _reserveQueue = new();
        static int _reserved;

        // Auto re-skin of loaded zones when their full-res bake lands. OFF by default (pt_reskin on|off) while we
        // find out whether it is what leaves zones vanilla/half-built on a new world. Off: fresh zones only move
        // into the RAM cache, so a zone that loads later still gets them without reading the file back.
        internal static bool _autoReskin = false;
        // Zones whose current skin came from a live (coarse) carve. Only these need a re-skin when their bake lands;
        // a zone the gate held for a full-res bake carve already shows the full-res result.
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), byte> _liveCarvedZones = new();
        internal static void DrainReserveQueue(int maxPerCall)
        {
            if (_reserveQueue.IsEmpty) return;
            if (_skinMethod == null || _unskinMethod == null || _hmapField == null || _zoneOriginX == null || _zoneOriginZ == null) return;
            var voxelZoneType = FindType("Voxheim.Unity.VoxelZone", "Voxheim");
            if (voxelZoneType == null) return;
            var map = new Dictionary<(int, int), object>();
            foreach (var zo in UnityEngine.Resources.FindObjectsOfTypeAll(voxelZoneType))
            {
                if (zo is not UnityEngine.Object uo || !uo) continue;
                map[((int)_zoneOriginX.GetValue(zo)!, (int)_zoneOriginZ.GetValue(zo)!)] = zo;
            }
            // Never re-skin the zone the player stands in (or right at its edge): Unskin restores the vanilla collider
            // and the new skin completes over the next frames, so the player drops through in between. Defer it.
            var pl = Player.m_localPlayer;
            float s = ActiveScale();
            var deferred = new List<(int, int)>();
            int done = 0, budget = _reserveQueue.Count;
            while (done < maxPerCall && budget-- > 0 && _reserveQueue.TryDequeue(out var k))
            {
                if (_autoReskin && pl != null && map.ContainsKey(k))
                {
                    var pp = pl.transform.position; const float m = 16f;
                    float x0 = k.Item1 * s - m, z0 = k.Item2 * s - m, x1 = (k.Item1 + 64) * s + m, z1 = (k.Item2 + 64) * s + m;
                    if (pp.x >= x0 && pp.x <= x1 && pp.z >= z0 && pp.z <= z1) { deferred.Add(k); continue; }
                }
                BakeZone? fz;
                lock (_bakeStreamLock)
                {
                    _freshServe.TryGetValue(k, out fz);
                    _freshServe.Remove(k);
                    if (fz != null && (map.ContainsKey(k) || !_autoReskin))
                    {   // hand to the normal FIFO cache so the async skin over the next frames still finds it in RAM
                        _bakeZoneCache[k] = fz; _bakeCacheOrder.Enqueue(k);
                        while (_bakeCacheOrder.Count > _bakeCacheCap) _bakeZoneCache.Remove(_bakeCacheOrder.Dequeue());
                    }
                }
                if (!_autoReskin || !_liveCarvedZones.TryRemove(k, out _)) continue;
                if (!map.TryGetValue(k, out var zoneObj)) continue;   // not loaded → it serves from the bake when it loads
                var hmap = _hmapField.GetValue(zoneObj);
                if (hmap == null) continue;
                _sdfCache.TryRemove($"{k.Item1},{k.Item2}", out _);  // drop the live coarse carve
                lock (_surfHCache) _surfHCache.Remove(k);
                try
                {
                    _unskinMethod.Invoke(zoneObj, null);
                    _skinMethod.Invoke(null, new[] { hmap });
                    done++;
                    int n = System.Threading.Interlocked.Increment(ref _reserved);
                    if (n <= 20 || n % 50 == 0) Log.LogInfo($"[PT-reskin] ({k.Item1},{k.Item2}) re-skinned from fresh bake (#{n}, queue {_reserveQueue.Count})");
                }
                catch (Exception e) { Log.LogWarning($"[PT-reskin] ({k.Item1},{k.Item2}) failed: {e.InnerException ?? e}"); }
            }
            foreach (var d in deferred) _reserveQueue.Enqueue(d);   // retried once the player has moved off it
        }

        static void RecarveAll()
        {
            _sdfCache.Clear();
            _heightCache.Clear();
            VanillaHeight.Clear();
            ClearComposedSurfCache();
            lock (_surfHCache) _surfHCache.Clear();
            _zoneFaceCache.Clear(); _zoneFaceEverValid.Clear(); System.Threading.Interlocked.Exchange(ref ZoneFaceBytes, 0);
            NeighborFieldCache.Clear();

            if (_skinMethod == null || _unskinMethod == null || _hmapField == null)
            {
                Log.LogWarning("[ProceduralTerrain] Hot-reload reflection handles missing — skipping.");
                return;
            }

            var voxelZoneType = FindType("Voxheim.Unity.VoxelZone", "Voxheim");
            if (voxelZoneType == null) return;
            var zones = UnityEngine.Resources.FindObjectsOfTypeAll(voxelZoneType);
            Log.LogInfo($"[ProceduralTerrain] Hot-reload: re-activating {zones.Length} zone(s).");

            foreach (var zoneObj in zones)
            {
                if (zoneObj is not UnityEngine.Object uObj || !uObj) continue;
                var hmap = _hmapField.GetValue(zoneObj);
                if (hmap == null) { Log.LogWarning("[ProceduralTerrain] Hot-reload: zone has no hmap, skipping."); continue; }
                string key = "";
                if (_zoneOriginX != null && _zoneOriginZ != null)
                {
                    int ox = (int)_zoneOriginX.GetValue(zoneObj)!;
                    int oz = (int)_zoneOriginZ.GetValue(zoneObj)!;
                    key = $"{ox},{oz}";
                }
                try
                {
                    _unskinMethod.Invoke(zoneObj, null);       // destroys the old VoxelZone, restores vanilla hmap
                    _skinMethod.Invoke(null, new[] { hmap });  // static Skin: fresh VoxelZone + Activate + s_pendingZones.Add
                    // 0.1.7: Skin enqueues the zone; Voxheim's worker pump completes it over the next frames
                    // (CompleteWorkerSkin). No synchronous finish — re-mesh lands async, which is fine.
                    Log.LogDebug($"[ProceduralTerrain] Hot-reload: re-skinned zone {key}.");
                }
                catch (Exception e) { var inner = e.InnerException ?? e; Log.LogWarning($"[ProceduralTerrain] Hot-reload zone {key}: {inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}"); }
            }
        }

    }

// ── Bake download progress UI ─────────────────────────────────────────────────
public class BakeProgressUI : MonoBehaviour
{
    static BakeProgressUI? _instance;
    static GUIStyle? _boxStyle;
    static GUIStyle? _textStyle;
    static GUIStyle? _captionStyle;
    static GUIStyle? _hudStyle;
    static GUIStyle? _fileStyle;
    static bool _stylesInit;
    static Texture2D? _bgTex;
    static Texture2D? _barBgTex;
    static Texture2D? _barFillTex;

    public static void Show()
    {
        if (_instance != null) return;
        var go = new GameObject("PTBakeProgressUI");
        DontDestroyOnLoad(go);
        _instance = go.AddComponent<BakeProgressUI>();
    }

    public static void Hide()
    {
        if (_instance == null || Plugin._bakeInProgress) return;
        Destroy(_instance.gameObject);
        _instance = null;
    }

    public static void ShowBake()
    {
        if (_instance != null) return;
        var go = new GameObject("PTBakeProgressUI");
        DontDestroyOnLoad(go);
        _instance = go.AddComponent<BakeProgressUI>();
    }

    public static void HideBake()
    {
        if (_instance == null || Plugin._bakeDownloadActive) return;
        Destroy(_instance.gameObject);
        _instance = null;
    }

    static float _fps;            // displayed value — refreshed once per sample window
    static float _fpsAccumTime;   // summed unscaled dt over the current window
    static int   _fpsFrames;      // frames counted in the current window
    const  float _fpsWindow = 1f; // seconds per sample (interval-averaged, not per-frame — steady readout)
    void Update()
    {
        float dt = Time.unscaledDeltaTime;
        if (dt <= 0f) return;
        _fpsAccumTime += dt;
        _fpsFrames++;
        if (_fpsAccumTime >= _fpsWindow)
        {
            _fps = _fpsFrames / _fpsAccumTime;   // average fps across the window
            _fpsAccumTime = 0f;
            _fpsFrames = 0;
        }
    }

    // Distance (m) from (x,z) to the nearest zone centre not in the bake; NaN if none within UnbakedSearchRings zones.
    // Ring search outward; stops once a ring can't beat the best found. Run ~1/s from the HUD.
    const int UnbakedSearchRings = 16;
    static float _unbakedAt = -10f, _unbakedM = float.NaN;
    static float NearestUnbakedMeters(float x, float z)
    {
        float s = Plugin.ActiveScale(); float zw = 64f * s;
        var (cox, coz) = Plugin.ZoneOriginFromWorld(x, z, s);
        float best = float.MaxValue;
        for (int r = 0; r <= UnbakedSearchRings; r++)
        {
            if ((r - 1) * zw > best) break;
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                {
                    if (System.Math.Max(System.Math.Abs(dx), System.Math.Abs(dz)) != r) continue;
                    int ox = cox + dx * 64, oz = coz + dz * 64;
                    if (Plugin.IsZoneBaked(ox, oz)) continue;
                    float cx = (ox + 32) * s - x, cz = (oz + 32) * s - z;
                    best = System.Math.Min(best, Mathf.Sqrt(cx * cx + cz * cz));
                }
        }
        return best == float.MaxValue ? float.NaN : best;
    }

    void OnGUI()
    {
        bool rollingHud = RollingBake.ShowHud && RollingBake.IsRunning;
        if (!Plugin._bakeDownloadActive && !Plugin._bakeInProgress && !rollingHud) return;
        if (!_stylesInit)
        {
            _stylesInit = true;
            _bgTex = new Texture2D(1, 1);
            _bgTex.SetPixel(0, 0, new Color(0.08f, 0.07f, 0.05f, 0.92f));
            _bgTex.Apply();
            _barBgTex = new Texture2D(1, 1);
            _barBgTex.SetPixel(0, 0, new Color(0.2f, 0.18f, 0.12f, 1f));
            _barBgTex.Apply();
            _barFillTex = new Texture2D(1, 1);
            _barFillTex.SetPixel(0, 0, new Color(0.85f, 0.65f, 0.2f, 1f));
            _barFillTex.Apply();
            _boxStyle = new GUIStyle { normal = { background = _bgTex } };
            _textStyle = new GUIStyle
            {
                normal    = { textColor = new Color(0.95f, 0.80f, 0.45f) },
                fontStyle = FontStyle.Bold,
                fontSize  = 16,
                alignment = TextAnchor.MiddleCenter
            };
            _captionStyle = new GUIStyle
            {
                normal    = { textColor = new Color(0.6f, 0.55f, 0.4f) },
                fontStyle = FontStyle.Italic,
                fontSize  = 11,
                alignment = TextAnchor.MiddleCenter
            };
            _fileStyle = new GUIStyle   // [F8] marker, upper-right — same font as the rest of the panel, right-justified
            {
                normal    = { textColor = new Color(0.98f, 0.86f, 0.55f) },
                fontStyle = FontStyle.Bold,
                fontSize  = 15,
                alignment = TextAnchor.MiddleRight
            };
            _hudStyle = new GUIStyle
            {
                normal    = { textColor = new Color(0.98f, 0.86f, 0.55f) },
                fontStyle = FontStyle.Bold,
                fontSize  = 15,
                alignment = TextAnchor.MiddleLeft
            };
        }

        // Centre dialog: only for the blocking full bake / download (not the background rolling bake).
        if (Plugin._bakeDownloadActive || Plugin._bakeInProgress)
        {
            float pct; string label, sublabel;
            if (Plugin._bakeDownloadActive)
            {
                pct      = Plugin._bakeChunksExpected > 0 ? (float)Plugin._bakeChunksReceived / Plugin._bakeChunksExpected : 0f;
                long elS = (Plugin._bakeDownloadTimer?.ElapsedMilliseconds ?? 0) / 1000;
                float eta = pct > 0.01f ? elS / pct * (1f - pct) : 0f;
                label    = $"Downloading world terrain…  {pct * 100f:F0}%";
                sublabel = eta > 0 ? $"ETA {Plugin.FmtMMSS(eta)}  ·  {Plugin.FmtMMSS(elS)} elapsed" : "Connecting…";
            }
            else
            {
                pct      = Plugin._bakeProgressTotal > 0 ? (float)Plugin._bakeProgressDone / Plugin._bakeProgressTotal : 0f;
                long elS = (Plugin._bakeProgressTimer?.ElapsedMilliseconds ?? 0) / 1000;
                float eta = pct > 0.01f ? elS / pct * (1f - pct) : 0f;
                label    = $"Baking terrain…  {pct * 100f:F0}%";
                sublabel = eta > 0 ? $"ETA {Plugin.FmtMMSS(eta)}  ·  {Plugin.FmtMMSS(elS)} elapsed  ({Plugin._bakeProgressDone}/{Plugin._bakeProgressTotal} zones)" : "Starting…";
            }

            float w = 420f, h = 90f;
            float x = (Screen.width - w) * 0.5f;
            float y = 20f;
            GUI.Box(new Rect(x, y, w, h), GUIContent.none, _boxStyle);
            GUI.Label(new Rect(x, y + 6f,  w, 18f), "ProceduralTerrain", _captionStyle);
            GUI.Label(new Rect(x, y + 24f, w, 26f), label,    _textStyle);
            GUI.Label(new Rect(x, y + 50f, w, 22f), sublabel, _textStyle);
            float barX = x + 16f, barW = w - 32f, barY = y + 76f, barH = 8f;
            GUI.DrawTexture(new Rect(barX, barY, barW, barH), _barBgTex);
            if (pct > 0f) GUI.DrawTexture(new Rect(barX, barY, barW * pct, barH), _barFillTex);
        }

        // Rolling-bake debug HUD: compact corner panel. Queue depth is the "keeping up?" signal — if it climbs and
        // stays high, rolling is falling behind your movement (bump threads/flush, or you're outrunning it).
        if (rollingHud)
        {
            double el = RollingBake.ElapsedSec;
            double rate = el > 0.1 ? RollingBake.Carved / el : 0;
            int q = RollingBake.QueueDepth;

            // Total zones persisted in THIS world's bake file (resumes across sessions), and a rough % of the whole
            // world. Denominator ≈ a 10km-radius world's zone count (π·R²/64²); includes ocean, so land-only bakes
            // cap below 100% — it's a progress feel, not an exact target.
            int totalBaked = (Plugin._bakeData?.Count ?? 0) + (Plugin._bakeIndex?.Count ?? 0);
            const float WORLD_ZONES = 76700f;
            float pct = 100f * totalBaked / WORLD_ZONES;

            // Is the zone the player stands in backed by a full-res bake, or only the coarse live carve?
            // What the zone under the player is SHOWING (recorded when served), not just whether the bake has it.
            bool haveZone = false, zoneBaked = false, shownKnown = false, shownFull = false;
            var pl = Player.m_localPlayer;
            if (pl != null)
            {
                var pp = pl.transform.position;
                var (zox, zoz) = Plugin.ZoneOriginFromWorld(pp.x, pp.z, Plugin.ActiveScale());
                zoneBaked = Plugin.IsZoneBaked(zox, zoz);
                shownKnown = Plugin._shownFullRes.TryGetValue((zox, zoz), out shownFull);
                haveZone = true;
                if (Time.unscaledTime - _unbakedAt > 1f) { _unbakedAt = Time.unscaledTime; _unbakedM = NearestUnbakedMeters(pp.x, pp.z); }
            }

            float rw = 470f, rh = 124f, pad = 14f;
            float rx = Screen.width - rw - 12f;          // bottom-right
            float ry = Screen.height - rh - 90f;         // ~an inch up from the bottom
            GUI.Box(new Rect(rx, ry, rw, rh), GUIContent.none, _boxStyle);
            GUI.Label(new Rect(rx + pad, ry + 6f,  rw - pad, 20f), $"PT rolling bake  ·  {RollingBake.Workers} worker(s)  ·  {_fps:F0} fps", _hudStyle);
            GUI.Label(new Rect(rx, ry + 6f, rw - pad, 20f), $"[{Plugin.RollingHudKey}]", _fileStyle);   // toggle hint, upper-right with a pad right-margin
            GUI.Label(new Rect(rx + pad, ry + 28f, rw - pad, 22f), $"queue {q}   carving {RollingBake.ActiveCount} (oldest {RollingBake.OldestActiveSec:F0}s)   {rate:F1} z/s", _hudStyle);
            GUI.Label(new Rect(rx + pad, ry + 50f, rw - pad, 22f), $"saved {totalBaked} zones   (~{pct:F2}% of world)", _hudStyle);
            if (haveZone)
            {
                var prev = GUI.color;
                GUI.color = shownKnown && shownFull ? new Color(0.45f, 0.95f, 0.45f) : new Color(0.98f, 0.70f, 0.30f);
                string shownTxt = !shownKnown ? "not loaded" : shownFull ? "full" : zoneBaked ? "coarse, baked" : "coarse";
                string unb = float.IsNaN(_unbakedM) ? ">= " + (UnbakedSearchRings * 64) + "m" : $"{_unbakedM:F0}m";
                GUI.Label(new Rect(rx + pad, ry + 72f, rw - pad, 22f), $"here: {shownTxt} · unbaked: {unb}", _hudStyle);
                GUI.color = prev;
            }
            GUI.Label(new Rect(rx + pad, ry + 96f, rw - pad, 20f), Plugin.CurrentBakeFileName(), _hudStyle);   // filename, aligned like the other lines
        }
    }
}

} // namespace ProceduralTerrain
