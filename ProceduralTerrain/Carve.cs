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
    // Per-thread scratch buffers for the Carve pipeline. Held in a single [ThreadStatic]
    // struct so parallel bake workers each get their own set without 26 separate statics.
    struct CarveBuffers
    {
        // Main SDF working buffers (buf = active, tmp/orig for Taubin blur swap)
        public float[]? bufA, bufB, bufC;
        // ComputeZoneFaceCache working buffer (kept separate to avoid clobbering Carve's buf)
        public float[]? precomputeBuf;
        public float[]? precomputeTmp, precomputeOrig;   // ComputeZoneFaceCache blur scratch
        // BakeSdfSetup 2D coarse param grids [cw4 × cw4]
        public float[]? bk2dTgX, bk2dTgZ, bk2dBlurH, bk2dGradMag;
        public float[]? bk2dFlD, bk2dFlFade, bk2dFlLevel;
        // Full-res Mode B warped heightmap [bw × bw]
        public float[]? bkWarpedH;
        // Island/pocket BFS (bool and int queues)
        public bool[]? visitedBuf, percolVisited;
        public int[]?  islandQueue;
        // Pipeline mode param grids [pipelineIdx][paramIdx][cellIdx]
        public float[][][]? bkModeParams;
        // Pipeline mode auxiliary data [pipelineIdx][auxIdx][dataIdx]
        public float[][][]? bkModeAux;
        // Surface-anchored modes: coarse addh per cell [pipelineIdx][cellIdx], for full-res baseline correction
        public float[][]? bkModeBaseline;
    }

    // Raw (pre-blur) fields built by ComputeZoneFaceCache while EnsureFixpoint walks neighbours. The neighbour's own
    // Carve later takes its field from here instead of re-running FillPhase1/VanillaFill. Exact reuse: both paths
    // build through the same helpers, and a hit requires the same extLo/bh/bw and no Voxheim heightGrid (bake /
    // prefetch path). Byte-capped (neighborfieldcachemb, 0 = off), oldest-first eviction; cleared on cfg reload.
    static class NeighborFieldCache
    {
        sealed class Entry { public int extLo, bh, bw, res; public bool any, any3d; public float[] f = null!; }
        static readonly Dictionary<(int, int), Entry> _map = new();
        static readonly LinkedList<(int, int)> _order = new();
        static readonly object _lock = new();
        static long _bytes;
        internal static long CapBytes = 256L << 20;
        internal static long Hits, Puts, Evictions;
        internal static long Bytes { get { lock (_lock) return _bytes; } }
        internal static int Count { get { lock (_lock) return _map.Count; } }

        internal static void Put(int ox, int oz, int extLo, int bh, int bw, float[] buf, bool any, bool any3d)
        {
            if (CapBytes <= 0) return;
            int n = bw * bh * bw;
            long sz = (long)n * 4;
            if (sz > CapBytes) return;
            var e = new Entry { extLo = extLo, bh = bh, bw = bw, res = Plugin.ResTag, any = any, any3d = any3d, f = new float[n] };
            Array.Copy(buf, e.f, n);
            lock (_lock)
            {
                if (_map.TryGetValue((ox, oz), out var old)) { _bytes -= (long)old.f.Length * 4; _order.Remove((ox, oz)); }
                _map[(ox, oz)] = e; _order.AddLast((ox, oz)); _bytes += sz; Puts++;
                while (_bytes > CapBytes && _order.First != null)
                {
                    var k = _order.First.Value; _order.RemoveFirst();
                    if (_map.TryGetValue(k, out var ev)) { _bytes -= (long)ev.f.Length * 4; _map.Remove(k); Evictions++; }
                }
            }
        }

        // One-shot: a zone is carved once, so a hit removes the entry.
        internal static bool TryTake(int ox, int oz, int extLo, int bh, int bw, float[] buf, out bool any, out bool any3d)
        {
            Entry? e; any = any3d = false;
            lock (_lock)
            {
                if (!_map.TryGetValue((ox, oz), out e)) return false;
                _map.Remove((ox, oz)); _order.Remove((ox, oz)); _bytes -= (long)e.f.Length * 4;
            }
            if (e.extLo != extLo || e.bh != bh || e.bw != bw || e.res != Plugin.ResTag) return false;   // never hand a coarse field to a full-res carve (or vice versa)
            Array.Copy(e.f, buf, e.f.Length);
            any = e.any; any3d = e.any3d;
            long h = System.Threading.Interlocked.Increment(ref Hits);
            if (h % 100 == 1) Plugin.Log.LogInfo($"[PT-nbfield] hits={h} puts={Puts} evictions={Evictions} held={_bytes >> 20}MB");
            return true;
        }

        internal static void Clear() { lock (_lock) { _map.Clear(); _order.Clear(); _bytes = 0; } }
        internal static void Remove(int ox, int oz) { lock (_lock) { if (_map.TryGetValue((ox, oz), out var e)) { _bytes -= (long)e.f.Length * 4; _map.Remove((ox, oz)); _order.Remove((ox, oz)); } } }
    }

    public partial class Plugin
    {
        [ThreadStatic] static CarveBuffers _cb;

        internal static float BL(float[] a, int i00, int i10, int i01, int i11, float fx, float fz) =>
            Mathf.Lerp(Mathf.Lerp(a[i00], a[i10], fx), Mathf.Lerp(a[i01], a[i11], fx), fz);

        // ── Carve pass ────────────────────────────────────────────────────────────
        // Which path served the last Carve on this thread (bake decode / live carve / early exit) + its split. Read by
        // the [PT-serve] line so every slow serve names its source.
        [ThreadStatic] internal static string? _lastCarveSrc;
        // Terrain generation sees the real biome (the ocean-island repaint is content-only).
        internal static void Carve(object? grid, int ox, int oz, int width, int yLo, int yHi, float gridScale = 0f, Voxheim.Core.HeightGrid? heightGrid = null, int voxelFloorY = int.MinValue)
        {
            OceanIslandBiomePatch.EnterTerrain();
            try { CarveCore(grid, ox, oz, width, yLo, yHi, gridScale, heightGrid, voxelFloorY); }
            finally { OceanIslandBiomePatch.ExitTerrain(); }
        }
        static void CarveCore(object? grid, int ox, int oz, int width, int yLo, int yHi, float gridScale, Voxheim.Core.HeightGrid? heightGrid, int voxelFloorY)
        {
            _lastCarveSrc = "exit-before-source";
            float s;
            if (gridScale > 0f)
            {
                s = gridScale;
                if (_scale == null || _scale.Value <= 0f) { _scale = s; Log.LogInfo($"[ProceduralTerrain] gridScale resolved to {s}"); }
            }
            else
            {
                if (_scale == null || _scale.Value <= 0f)
                {
                    float raw = _scaleField != null ? (float)_scaleField.GetValue(null)! : 0f;
                    if (raw <= 0f) return;
                    _scale = raw;
                    Log.LogInfo($"[ProceduralTerrain] s_scale resolved to {_scale}");
                }
                s = _scale.Value;
            }
            var   wg = WorldGenerator.instance;

            long _cp0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_bakeLoadAttempted) { _bakeLoadAttempted = true; LoadBakeFile(); }
            long _cp1 = System.Diagnostics.Stopwatch.GetTimestamp();
            BuildLocationCache();
            long _cp2 = System.Diagnostics.Stopwatch.GetTimestamp();
            long _cp3 = _cp2, _cp4 = _cp2;
            _carvePreSplit = null;

            float zoneX = (ox + width * 0.5f) * s;
            float zoneZ = (oz + width * 0.5f) * s;

            string zoneKey = $"{ox},{oz}";

            int overlap = _overlap;
            int bwEarly = width + 2 * overlap;

            // A: baked zones need NONE of the live machinery (BakeBlendedProfiles, margins, BakeSdfSetup,
            // FillPhase1). Serve straight from the bake using its OWN baked extent, before any of that runs.
            // This is what makes a baked world cheap per zone (previously BakeBlendedProfiles ~60ms/zone ran
            // even for baked zones because it sat above the old early-return).
            bool bakeHit = BakeServeCandidate(ox, oz, width, out var bakedE);
            _cp3 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (bakeHit)
            {
                long ft0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool _popOk = PopulateSparseFromBake(ox, oz, bwEarly, bakedE.bh, bakedE.extLo, s, voxelFloorY, overlap);
                _cp4 = System.Diagnostics.Stopwatch.GetTimestamp();
                _carvePreSplit = $"loadbake={TsMs(_cp0, _cp1):F1} loccache={TsMs(_cp1, _cp2):F1} lookup={TsMs(_cp2, _cp3):F1} populate={TsMs(_cp3, _cp4):F1}";
                if (_popOk)
                {
                    double fms = (System.Diagnostics.Stopwatch.GetTimestamp() - ft0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (fms > 2.0) Log.LogDebug($"[PT-load] baked zone ({ox},{oz}) fused={fms:F2}ms (bh={bakedE.bh})");
                    return;
                }
            }
            _lastCarveSrc = "live(no phases line: returned early)";
            if (!_rollCapturing) _liveCarvedZones[(ox, oz)] = 0;   // this zone's live skin is a coarse carve → eligible for re-skin

            // +1 guard cell on the far (+x/+z) side: interpolation needs a coarse neighbor past the
            // last owned voxel. Without it, far-edge owned voxels clamp to a flat cell when CellVox>overlap
            // (coarseMult>1), stepping vs the neighbor zone. No-op at coarseMult=1 (clamp never triggers).
            int cw4Early = CarveCellCount(bwEarly);

            // Cheap pre-check: if no modified biome is within blend-reach of this zone, it's pure vanilla —
            // skip the supersampled blend AND all mode machinery, carve straight from the heightmap (VanillaFill).
            // Sample center + 4 corners expanded by the blend radius (so border zones still take the full path).
            bool knownVanilla = IsKnownVanilla(ox, oz, width, s, wg);

            long _tbbp = System.Diagnostics.Stopwatch.GetTimestamp();
            if (wg != null && !knownVanilla) BakeBlendedProfiles(cw4Early, ox, oz, overlap, s, wg);
            double bbpMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tbbp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (bbpMs > 3.0) Log.LogDebug($"[PT-load] BakeBlendedProfiles ({ox},{oz}) = {bbpMs:F2}ms cw4Early={cw4Early}");

            CaveProfile ProfAt(int cx4, int cz4) =>
                (_blendedProfs != null && cx4 * cw4Early + cz4 < _blendedProfs.Length)
                    ? _blendedProfs[cx4 * cw4Early + cz4] : CaveProfile.Default;
            int lastC = cw4Early - 1;
            var centerProf = ProfAt(cw4Early / 2, cw4Early / 2);

            var centerBiome = wg?.GetBiome(zoneX, zoneZ) ?? Heightmap.Biome.None;
            Log.LogDebug($"[ProceduralTerrain] zone ({ox},{oz}) biome={centerBiome} pipeline={_pipeline.Length} modes blur={centerProf.blur_passes:F1} floorDepth={centerProf.floorDepth:F1}");

            // CANONICAL Y RANGE: the field is always built on PT's own bounds (ComputeYBounds), whatever range the
            // caller asked for. Island removal (anchored to the buffer's bottom layer), pocket removal (open = reaches
            // top/sides) and neighbour percolation all depend on the buffer extent, so a different range can give a
            // different keep/fill answer for the same zone. One range per zone → live == bake == prefetch == neighbour
            // field, and NeighborFieldCache entries match on every path. _forceRangeOverride: pt_rangediff only.
            if (wg != null && !_forceRangeOverride) { var (cLo, cHi) = ComputeYBounds(ox, oz, width, s, wg); yLo = cLo; yHi = cHi; }

            var nearbyLocs = NearbyLocs(ox, oz, width, s);

            ZoneExtent(yLo, yHi, cw4Early, s, knownVanilla, out int extLo, out int extHi);   // world-aligned coarse-Y lattice (see AlignDownY)
            int bw      = width + 2 * overlap;
            int bh      = extHi - extLo + 1;
            int bufSize = bw * bh * bw;

            if (_cb.bufA == null || _cb.bufA.Length < bufSize) _cb.bufA = new float[bufSize];
            if (_cb.bufB == null || _cb.bufB.Length < bufSize) _cb.bufB = new float[bufSize];
            if (_cb.bufC == null || _cb.bufC.Length < bufSize) _cb.bufC = new float[bufSize];
            float[] buf = _cb.bufA, tmp = _cb.bufB, orig = _cb.bufC;
            // (baked zones already returned above, before the live machinery ran)

            // Baked zones are fully handled by PopulateSparseFromBake above (early return). Reaching here
            // means the zone is unbaked → live carve.
            bool fromBake = false;

            // Full end-to-end phase timing (hoisted so the tail — stage/surfH/sparse — which runs outside the
            // !fromBake block is covered too; every segment timed directly, no subtraction).
            long _ph0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _islandSplit = "island=[n/a]"; _setupMarkSum = 0; _setupNetMs = 0; _netMs = 0; _nbrBuildMs = 0; _nbrWaitMs = 0; _nbrBuilds = 0;
            long _phSetup = _ph0, _phFill = _ph0, _phBlur = _ph0, _phIsland = _ph0, _phPocket = _ph0,
                 _phStage = _ph0, _phSurf = _ph0, _phSparse = _ph0;
            bool anyPipelineActive = false;   // assigned after BakeSdfSetup populates _cb.bkModeParams
            if (!fromBake)
            {
            SetupMarkReset();
            InitNoise();
            SetupMark("noise");

            int   cw4     = cw4Early;
            // EnsureFixpoint already built this zone's raw field (setup + fill) while checking it as a neighbour →
            // take it and skip both. Nothing after the fill reads setup state except the two mode flags stored with it.
            bool any3dActive = false;
            // pt_nbrcheck proved this matches a fresh carve exactly (3 zones); the earlier mismatch was the island-cap bug.
            bool nbReused = !_nbrFillOnly && heightGrid == null && Plugin._bakeCheckRemaining <= 0 && Plugin._composeDumpSb == null && !_noNbrReuse
                && NeighborFieldCache.TryTake(ox, oz, extLo, bh, bw, buf, out anyPipelineActive, out any3dActive);
            bool nbFillReused = false;
            if (nbReused)
            {
                _phSetup = System.Diagnostics.Stopwatch.GetTimestamp();
                _setupTopStr = "neighbour-field reused";
            }
            else
            {
            BakeSdfSetup(ox, oz, overlap, s, extLo, bh, bw, cw4, wg, nearbyLocs, heightGrid);
            _phSetup = System.Diagnostics.Stopwatch.GetTimestamp();
            { double ms = 0; if (_setupMarks != null) foreach (var (_, m) in _setupMarks) ms += m; _setupMarkSum = ms; _setupNetMs = _netMs; }
            _setupMemStr = SetupMemTop(12);
            _setupTopStr = SetupTop(20);   // snapshot now: EnsureFixpoint runs BakeSdfSetup for neighbours later on this thread

            ModeActivity(knownVanilla, out anyPipelineActive, out any3dActive);
            }
            // pt_bakecheck: capture the per-column surface the carve uses, to compare against buf's crossing + raw GetHeight.
            if (Plugin._bakeCheckRemaining > 0)
            {
                if (Plugin._dbgSurfH == null || Plugin._dbgSurfH.Length < bw * bw) Plugin._dbgSurfH = new float[bw * bw];
                System.Array.Fill(Plugin._dbgSurfH, float.NaN);
            }
            else Plugin._dbgSurfH = null;
            if (nbReused) { }   // field taken from NeighborFieldCache above (test only)
            else if (heightGrid == null && Plugin._dbgSurfH == null && Plugin._composeDumpSb == null && !_noNbrReuse
                && NeighborFieldCache.TryTake(ox, oz, extLo, bh, bw, buf, out _, out _))
            { nbFillReused = true; }   // fill-only reuse (setup still ran): EnsureFixpoint built this raw field as a neighbour
            else if (anyPipelineActive && any3dActive)
                FillPhase1(buf, bw, bh, extLo, s, ox, oz, overlap, wg, cw4, nearbyLocs, heightGrid);
            else
                VanillaFill(buf, bw, bh, extLo, s, ox, oz, overlap, wg, heightGrid);   // vanilla OR heightmap-only (canvas on) → emit the composed surface at full res
            _phFill = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_captureField && _capStepHashes != null)
            {
                _capStepHashes.Add(("fill-heights", _capHHash));
                ulong lh = 14695981039346656037UL; var lsb = new System.Text.StringBuilder();
                foreach (var (lp, lr) in nearbyLocs)
                {
                    foreach (float f in new[] { lp.x, lp.y, lr }) { lh ^= (uint)BitConverter.SingleToInt32Bits(f); lh *= 1099511628211UL; }
                    lsb.Append($"({lp.x:F0},{lp.y:F0})r={lr:F1} ");
                }
                _capStepHashes.Add(("loc-radii", lh));
                _capLocsStr = lsb.Length == 0 ? "none" : lsb.ToString().TrimEnd();
                _capStepHashes.Add(("modeparams", HashModeArrays(_cb.bkModeParams, cw4 * cw4)));
                _capStepHashes.Add(("fill", HashF(buf, bw * bh * bw)));
            }
            _lastCarveNbReused = nbReused || nbFillReused;

            int blurPasses = BlurPassesFor(cw4, anyPipelineActive, out var blurProf);

            BlurField(buf, tmp, orig, bw, bh, blurPasses, blurProf);
            _phBlur = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_captureField && _capStepHashes != null) _capStepHashes.Add(("blur", HashF(buf, bw * bh * bw)));
            if (_captureField)
            {
                int n = bw * bh * bw; var sol = new bool[n];
                for (int i = 0; i < n; i++) sol[i] = buf[i] < 0f;
                _capSolid = sol; _capBw = bw; _capBh = bh;
                _capField = new float[n]; Array.Copy(buf, _capField, n);
                _capSetupMs = (_phSetup - _ph0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _capEikMs = 0; if (_setupMarks != null) foreach (var (l, ms) in _setupMarks) if (l == "eikonal") _capEikMs += ms;
                _capEikRunsAtCap = _capEikRuns;
            }

            long _iA = System.Diagnostics.Stopwatch.GetTimestamp(), _iFlood = _iA, _iLabel = _iA, _iResolve = _iA, _iReground = _iA;
            double _nbB0 = _nbrBuildMs, _nbW0 = _nbrWaitMs;
            if (_islandRemoval && anyPipelineActive) {   // vanilla heightfield has no floating solid → skip the flood
                int islandBufSize = bw * bh * bw;
                int stride_x      = bh * bw;
                int terNegX25 = overlap;
                int terPosX25 = overlap + width - 1;
                int terNegZ25 = overlap;
                int terPosZ25 = overlap + width - 1;
                if (_cb.visitedBuf  == null || _cb.visitedBuf.Length  < islandBufSize) _cb.visitedBuf  = new bool[islandBufSize];
                if (_cb.islandQueue == null || _cb.islandQueue.Length < islandBufSize) _cb.islandQueue = new int[islandBufSize];
                Array.Clear(_cb.visitedBuf, 0, islandBufSize);

                int qHead = 0, qTail = 0;

                for (int cx = 0; cx < bw; cx++)
                for (int cz = 0; cz < bw; cz++)
                {
                    int idx = cx * stride_x + cz;
                    if (buf[idx] < 0f && !_cb.visitedBuf[idx])
                    { _cb.visitedBuf[idx] = true; _cb.islandQueue[qTail++] = idx; }
                }
                while (qHead < qTail)
                {
                    int idx = _cb.islandQueue[qHead++];
                    int cx  = idx / stride_x;
                    int rem = idx % stride_x;
                    int cy  = rem / bw;
                    int cz  = rem % bw;
                    int ni;
                    if (cx > 0)    { ni = idx - stride_x; if (!_cb.visitedBuf[ni] && buf[ni] < 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cx < bw-1) { ni = idx + stride_x; if (!_cb.visitedBuf[ni] && buf[ni] < 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cy > 0)    { ni = idx - bw;        if (!_cb.visitedBuf[ni] && buf[ni] < 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cy < bh-1) { ni = idx + bw;        if (!_cb.visitedBuf[ni] && buf[ni] < 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cz > 0)    { ni = idx - 1;         if (!_cb.visitedBuf[ni] && buf[ni] < 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cz < bw-1) { ni = idx + 1;         if (!_cb.visitedBuf[ni] && buf[ni] < 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                }

                _iFlood = System.Diagnostics.Stopwatch.GetTimestamp();
                // Region labels: THIS zone's own face data — a pure function of buf (no neighbour input), so every
                // computation of it agrees. visitedBuf = solid grounded inside this zone's own field (flood above).
                if (_cb.percolVisited == null || _cb.percolVisited.Length < islandBufSize) _cb.percolVisited = new bool[islandBufSize];
                var ac = LabelFaces(buf, _cb.visitedBuf, _cb.percolVisited, _cb.islandQueue, bw, bh, stride_x, terNegX25, terPosX25, terNegZ25, terPosZ25, extLo);
                PutZoneFace((ox, oz), ac);
                _iLabel = _iResolve = _iReground = System.Diagnostics.Stopwatch.GetTimestamp();

                bool needsFullPass = ac.nLabels > 2;   // some ungrounded solid touches a face → resolve across zones
                if (needsFullPass)
                {
                    var groundedLabel = ResolveGrounding(ox, oz, width, ac);
                    _iResolve = System.Diagnostics.Stopwatch.GetTimestamp();
                    // Neighbour face computations run on this thread and reuse visitedBuf/islandQueue → redo the
                    // local flood, then add back the face regions that are grounded through neighbours.
                    GroundFlood(buf, _cb.visitedBuf, _cb.islandQueue, bw, bh, stride_x, out qTail);
                    qHead = qTail;   // grounded flood already done; only the newly seeded regions need flooding
                    ushort[][] faceArr = { ac.negX, ac.posX, ac.negZ, ac.posZ };
                    for (int f = 0; f < 4; f++)
                    {
                        var arr = faceArr[f];
                        for (int cy = 0; cy < bh; cy++)
                        for (int cp = 0; cp < bw; cp++)
                        {
                            int lab = arr[cy * bw + cp];
                            if (lab < 2 || !groundedLabel[lab]) continue;
                            int bufIdx = f == 0 ? terNegX25 * stride_x + cy * bw + cp
                                       : f == 1 ? terPosX25 * stride_x + cy * bw + cp
                                       : f == 2 ? cp * stride_x + cy * bw + terNegZ25
                                       :          cp * stride_x + cy * bw + terPosZ25;
                            if (buf[bufIdx] < 0f && !_cb.visitedBuf[bufIdx])
                            { _cb.visitedBuf[bufIdx] = true; _cb.islandQueue[qTail++] = bufIdx; }
                        }
                    }
                    FloodSolid(buf, _cb.visitedBuf, _cb.islandQueue, bw, bh, stride_x, qHead, ref qTail);
                    _iReground = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                else _iResolve = _iReground = _iLabel;

                int removed = 0;
                for (int i = 0; i < islandBufSize; i++)
                    if (!_cb.visitedBuf[i] && buf[i] < 0f) { buf[i] = s; removed++; }

                Log.LogDebug($"[ProceduralTerrain] island-fill zone ({ox},{oz}): pre={!needsFullPass} seeds={qTail} removed={removed}");
            }
            _phIsland = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_iFlood == _iA) _iFlood = _iLabel = _iResolve = _iReground = _phIsland;   // island step skipped
            double _resNbB = _nbrBuildMs - _nbB0, _resNbW = _nbrWaitMs - _nbW0;
            _islandSplit = $"island=[pre={TsMs(_phBlur, _iA):F1} flood={TsMs(_iA, _iFlood):F1} label={TsMs(_iFlood, _iLabel):F1} resolve={TsMs(_iLabel, _iResolve):F1}(nbrBuild={_resNbB:F1} x{_nbrBuilds} nbrWait={_resNbW:F1} other={TsMs(_iLabel, _iResolve) - _resNbB - _resNbW:F1}) reground={TsMs(_iResolve, _iReground):F1} remove={TsMs(_iReground, _phIsland):F1}]";

            // Pocket removal only where a real 3D SDF mode carved volume. A HEIGHTMAP-only zone (caldera/dune/ocean
            // island) is a single surface — topologically it CANNOT have a sealed air pocket (no overhangs), same as
            // vanilla heightfield → skip the flood. Running it there only produces false positives: with cross-zone
            // percolation capped (fixpointmaxzones), a multi-zone open bowl gets misclassified as a pocket and filled
            // → the transient "cork" that a regen clears. (Gate on any3dActive, not anyPipelineActive.)
            if (_pocketRemoval && any3dActive) {
                System.Threading.Interlocked.Increment(ref _pocketZonesTotal);
                Array.Clear(_cb.visitedBuf!, 0, bw * bh * bw);
                int stride_x = bh * bw;
                int qHead = 0, qTail = 0;

                void TryEnqueueAir(int i)
                {
                    if (!_cb.visitedBuf![i] && buf[i] >= 0f) { _cb.visitedBuf[i] = true; _cb.islandQueue![qTail++] = i; }
                }

                for (int cx = 0; cx < bw; cx++)
                for (int cz = 0; cz < bw; cz++)
                    TryEnqueueAir(cx * stride_x + (bh - 1) * bw + cz);

                for (int cy = 0; cy < bh; cy++)
                for (int cz = 0; cz < bw; cz++)
                {
                    TryEnqueueAir(0          * stride_x + cy * bw + cz);
                    TryEnqueueAir((bw - 1)   * stride_x + cy * bw + cz);
                }
                for (int cx = 0; cx < bw; cx++)
                for (int cy = 0; cy < bh; cy++)
                {
                    TryEnqueueAir(cx * stride_x + cy * bw + 0);
                    TryEnqueueAir(cx * stride_x + cy * bw + (bw - 1));
                }

                while (qHead < qTail)
                {
                    int idx = _cb.islandQueue![qHead++];
                    int cx  = idx / stride_x;
                    int rem = idx % stride_x;
                    int cy  = rem / bw;
                    int cz  = rem % bw;
                    int ni;
                    if (cx > 0)    { ni = idx - stride_x; if (!_cb.visitedBuf![ni] && buf[ni] >= 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cx < bw-1) { ni = idx + stride_x; if (!_cb.visitedBuf![ni] && buf[ni] >= 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cy > 0)    { ni = idx - bw;        if (!_cb.visitedBuf![ni] && buf[ni] >= 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cy < bh-1) { ni = idx + bw;        if (!_cb.visitedBuf![ni] && buf[ni] >= 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cz > 0)    { ni = idx - 1;         if (!_cb.visitedBuf![ni] && buf[ni] >= 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                    if (cz < bw-1) { ni = idx + 1;         if (!_cb.visitedBuf![ni] && buf[ni] >= 0f) { _cb.visitedBuf[ni] = true; _cb.islandQueue[qTail++] = ni; } }
                }

                int total  = bw * bh * bw, pocketCount = 0;
                for (int i = 0; i < total; i++)
                    if (!_cb.visitedBuf![i] && buf[i] >= 0f) pocketCount++;

                // A genuine sealed bubble is small. A "pocket" of thousands of voxels is almost always an OPEN volume
                // misclassified because cross-zone percolation couldn't reach it (fixpoint cap) → do NOT fill it (that's
                // the cork). Only fill small bubbles; a regen with neighbours loaded resolves the big ones correctly.
                const int MaxPocketVox = 1200;
                int filled = 0;
                if (pocketCount > 0 && pocketCount <= MaxPocketVox)
                    for (int i = 0; i < total; i++)
                        if (!_cb.visitedBuf![i] && buf[i] >= 0f) { buf[i] = -s; filled++; }
                else if (pocketCount > MaxPocketVox)
                    Log.LogWarning($"[PT-pocket] zone ({ox},{oz}) SKIPPED {pocketCount} vox (> {MaxPocketVox} → misclassified open volume, not a bubble; left as-is to avoid a cork)");

                if (filled > 0)
                {
                    System.Threading.Interlocked.Increment(ref _pocketFillZones);
                    System.Threading.Interlocked.Add(ref _pocketVoxels, filled);
                    if (Verbose) Log.LogInfo($"[PT-pocket] zone ({ox},{oz}) filled={filled}  (cumulative: {_pocketFillZones}/{_pocketZonesTotal} zones filled, {_pocketVoxels} vox)");
                }
            }
            _phPocket = System.Diagnostics.Stopwatch.GetTimestamp();

            } // end if (!fromBake)

            if (!fromBake && (_bakeWriteStream != null || _rollCapturing) && (_bakeVanilla || anyPipelineActive))   // stage during an actual bake OR a rolling-bake capture; by default skip unmodified zones (carve live, keep them out of the bake file)
                StageBakeEntry(ox, oz, bw, bh, extLo, s, buf);
            _phStage = System.Diagnostics.Stopwatch.GetTimestamp();

            {
                var surfH = new float[bw * bw];
                for (int cx = 0; cx < bw; cx++)
                for (int cz = 0; cz < bw; cz++)
                {
                    float sh = float.NaN;
                    for (int cy = bh - 1; cy >= 0; cy--)
                    {
                        float below = buf[(cx * bh + cy) * bw + cz];
                        if (below < 0f)
                        {
                            // Sub-voxel surface: interpolate the SDF zero-crossing between this solid voxel (cy)
                            // and the air voxel above it (cy+1), instead of snapping to the integer row. The
                            // integer snap stair-steps surfH to s-metre plateaus → zero-gradient normals on
                            // smooth slopes (trees read "flat" and dangle on ridges).
                            float t = 0f;
                            if (cy + 1 < bh)
                            {
                                float above = buf[(cx * bh + (cy + 1)) * bw + cz];   // >= 0 (air)
                                float denom = below - above;
                                if (denom != 0f) t = Mathf.Clamp01(below / denom);   // fraction from cy up toward cy+1
                            }
                            sh = (extLo + cy + t) * s;
                            break;
                        }
                    }
                    surfH[cx * bw + cz] = sh;
                }
                if (!_parallelBakeActive)
                    PutSurfH((ox, oz), (bw, extLo, s, surfH));
                { float mx = float.MinValue; for (int i = 0; i < surfH.Length; i++) if (!float.IsNaN(surfH[i]) && surfH[i] > mx) mx = surfH[i];
                  float topY = (extLo + bh - 1) * s;
                  if (mx > topY - 3f * s) Log.LogWarning($"[PT-clip] zone({ox},{oz}) maxSurfH={mx:F1} HIT bufferTop={topY:F1} (extLo={extLo} bh={bh} s={s}) — surface clipped"); }
            }
            _phSurf = System.Diagnostics.Stopwatch.GetTimestamp();

            // Bake threads skip sdfCache (they stage the dense file via StageBakeEntry from buf). Only the
            // main-thread live/load path builds the sparse per-column cache PTGenerator consumes.
            if (!_parallelBakeActive || System.Threading.Thread.CurrentThread.ManagedThreadId == Plugin._mainThreadId)
            {
            var transBytes  = new sbyte[bh];
            var transHasOvr = new bool[bh];
            if (_sparseScratch == null || _sparseScratch.Length < width * bh * width) _sparseScratch = new sbyte[width * bh * width];
            if (_colVScratch   == null || _colVScratch.Length   < bh)                 _colVScratch   = new sbyte[bh];
            var scratch = _sparseScratch; var colV = _colVScratch;
            var colStart = new int[width * width];
            var colLen   = new int[width * width];
            var colOff   = new int[width * width];
            int total  = 0;
            int floorY = voxelFloorY;   // int.MinValue ⇒ default is air everywhere (skip air only)

            for (int ci = 0; ci < width; ci++)
            for (int ri = 0; ri < width; ri++)
            {
                int cx = ci + overlap, cz = ri + overlap;
                int col = ci * width + ri;
                Array.Clear(transHasOvr, 0, bh);
                int   xCount  = 0;              // sign-crossings in this column
                float surfVox = float.NaN;      // world-voxel Y of the terrain surface (top crossing), for the clean-heightfield path
                float av = buf[(cx * bh + (bh - 1)) * bw + cz];
                for (int cy = bh - 2; cy >= 0; cy--)
                {
                    float bv = buf[(cx * bh + cy) * bw + cz];
                    bool topSurf = av > 0f && bv <= 0f;
                    bool botSurf = av <= 0f && bv > 0f;
                    if (topSurf || botSurf)
                    {
                        float d = av - bv;
                        float t = Mathf.Clamp01(d != 0f ? (-bv) / d : 0.5f);
                        xCount++;
                        if (topSurf) surfVox = extLo + cy + t;   // crossing at cy+t (world voxels)
                        sbyte lo, hi;
                        if (topSurf) { lo = (sbyte)(int)Math.Round(-t * 127f);  hi = (sbyte)(int)Math.Round((1f - t) * 127f);  }
                        else         { lo = (sbyte)(int)Math.Round(t * 127f);   hi = (sbyte)(int)Math.Round(-(1f - t) * 127f); }
                        transBytes[cy]     = lo; transHasOvr[cy]     = true;
                        transBytes[cy + 1] = hi; transHasOvr[cy + 1] = true;
                    }
                    av = bv;
                }
                // (c) SINGLE-SURFACE → CLEAN HEIGHTFIELD: isoform's SDF is noise-modulated (non-unit gradient), so
                // ToSDFByte(buf) off the crossing gives a distorted ramp → stepped mesh/normals on slopes. When the
                // column has exactly one (terrain) crossing, rebuild the whole column as a true heightfield ramp off
                // the surface — identical to what the overlay and the bake-crossings hydrate produce (smooth). Columns
                // with overhangs/caves (xCount≠1) keep the raw 3D SDF so their features survive.
                bool cleanHF = xCount == 1 && !float.IsNaN(surfVox);
                // Compute the column and its deviating run [first..last] vs the floor-rule default.
                int first = -1, last = -1;
                for (int cy = 0; cy < bh; cy++)
                {
                    sbyte v = cleanHF ? ToSDFByte(((extLo + cy) - surfVox) * s, s)
                                      : (transHasOvr[cy] ? transBytes[cy] : ToSDFByte(buf[(cx * bh + cy) * bw + cz], s));
                    colV[cy] = v;
                    int wy = extLo + cy;
                    bool isDefault = (wy < floorY) ? (v == -127) : (v == 127);   // solid below floorY, air above
                    if (!isDefault) { if (first < 0) first = cy; last = cy; }
                }
                colOff[col] = total;
                if (first < 0) { colStart[col] = -1; colLen[col] = 0; continue; }
                colStart[col] = first;
                int len = last - first + 1;
                colLen[col] = len;
                Array.Copy(colV, first, scratch, total, len);
                total += len;
            }

            var band = new sbyte[total];
            Array.Copy(scratch, 0, band, 0, total);
            // A rolling-bake carve is captured for the bake file (and served from there); it is not a zone being shown,
            // so it stays out of the shown-zone cache — else the whole-world fill pushes the player's zones out of it.
            if (!_rollCapturing)
            PutSdf(zoneKey, new Plugin.ZoneField {
                extLo = extLo, bh = bh, width = width,
                colStart = colStart, colLen = colLen, colOff = colOff, band = band,
                fullRes = CellVox == 1 && CellVoxY == 1
            });
            }
            _phSparse = System.Diagnostics.Stopwatch.GetTimestamp();
            double _pms(long a, long b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double _ptot = _pms(_ph0, _phSparse);
            _lastCarveSrc = $"live[total={_ptot:F1} see PT-phases]";
            if (_ptot > 2000.0 || (Verbose && _ptot > 5.0))
                (_ptot > 2000.0 || System.Threading.Thread.CurrentThread.ManagedThreadId == Plugin._mainThreadId ? (Action<object>)Log.LogInfo : Log.LogDebug)($"[PT-phases] ({ox},{oz}) cv={CellVox}x{CellVoxY}{(System.Threading.Thread.CurrentThread.ManagedThreadId == Plugin._mainThreadId ? " MAIN" : "")} setupTop=[{_setupTopStr}] setupMarks={_setupMarkSum:F1} setupUnmarked={_pms(_ph0,_phSetup) - _setupMarkSum:F1} corridorNetInSetup={_setupNetMs:F1} corridorNetTotal={_netMs:F1} {_islandSplit} fixHops={_lastFixpointHops} setup={_pms(_ph0,_phSetup):F1} fill={_pms(_phSetup,_phFill):F1} blur={_pms(_phFill,_phBlur):F1} island={_pms(_phBlur,_phIsland):F1} pocket={_pms(_phIsland,_phPocket):F1} stage={_pms(_phPocket,_phStage):F1} surf={_pms(_phStage,_phSurf):F1} sparse={_pms(_phSurf,_phSparse):F1} total={_pms(_ph0,_phSparse):F1}ms (bh={bh}) mem=[heap {GC.GetTotalMemory(false) >> 20}MB, this carve {(GC.GetTotalMemory(false) - _carveMem0) / 1048576.0:+0;-0}MB; setup {_setupMemStr}]");

            if (_dumpZonesRemaining > 0)
            {
                _dumpZonesRemaining--;
                DumpZoneData(ox, oz, overlap, s, wg, cw4Early, bw, bh, extLo, buf);
            }
        }

        // ── Zone data dump ───────────────────────────────────────────────────────
        static void DumpZoneData(int ox, int oz, int overlap, float s, WorldGenerator wg,
                                  int cw4, int bw, int bh, int extLo, float[] buf)
        {
            try
            {
                float coarseStep = CellVox * s;
                int pad = (int)(_biomeBlendRadius / coarseStep) + 2;
                int pcw = cw4 + 2 * pad;

                var sb = new System.Text.StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine($"  \"zone\": {{ \"ox\": {ox}, \"oz\": {oz}, \"overlap\": {overlap}, \"s\": {s}, \"bw\": {bw}, \"bh\": {bh}, \"extLo\": {extLo}, \"cw4\": {cw4}, \"blendRadius\": {_biomeBlendRadius} }},");

                sb.Append("  \"biomeGrid\": { \"pcw\": "); sb.Append(pcw); sb.AppendLine(",");
                sb.Append("    \"data\": [");
                if (_biomeFrac != null)
                {
                    for (int i = 0; i < pcw * pcw; i++)
                    {
                        if (i > 0) sb.Append(',');
                        int dom = 0; float domF = 0f;
                        for (int sl = 0; sl < MaxBiomeSlots; sl++)
                        {
                            float f = _biomeFrac[i * MaxBiomeSlots + sl];
                            if (f > domF) { domF = f; dom = sl; }
                        }
                        sb.Append(dom);
                    }
                }
                sb.AppendLine("] },");

                sb.AppendLine("  \"blendedProfs\": [");
                for (int cx4 = 0; cx4 < cw4; cx4++)
                for (int cz4 = 0; cz4 < cw4; cz4++)
                {
                    int idx = cx4 * cw4 + cz4;
                    bool last = (cx4 == cw4 - 1 && cz4 == cw4 - 1);
                    float wx = (ox - overlap + cx4 * CellVox) * s, wz = (oz - overlap + cz4 * CellVox) * s;
                    int pIdx2 = (cx4 + pad) * pcw + (cz4 + pad);
                    int biomeRaw = -1;
                    if (_biomeFrac != null) { float domF2=0f; for(int sl=0;sl<MaxBiomeSlots;sl++){float f=_biomeFrac[pIdx2*MaxBiomeSlots+sl];if(f>domF2){domF2=f;biomeRaw=sl;}} }
                    float totW  = (_biomeTotW    != null && idx < _biomeTotW.Length)    ? _biomeTotW[idx]    : -1f;
                    float blur  = (_blendedProfs != null && idx < _blendedProfs.Length) ? _blendedProfs[idx].blur_passes    : -1f;
                    float flD   = (_blendedProfs != null && idx < _blendedProfs.Length) ? _blendedProfs[idx].floorDepth : -1f;
                    sb.AppendLine($"    {{\"cx4\":{cx4},\"cz4\":{cz4},\"wx\":{wx:F1},\"wz\":{wz:F1},\"biome\":{biomeRaw},\"totW\":{totW:F3},\"blur\":{blur:F2},\"floorDepth\":{flD:F2}}}{(last ? "" : ",")}");
                }
                sb.AppendLine("  ],");

                int midZ = bw / 2;
                sb.AppendLine($"  \"sdfSlice\": {{ \"fixedBufZ\": {midZ}, \"worldZ\": {(oz * s + (midZ - overlap) * s):F1},");
                sb.Append("    \"data\": [");
                for (int cx = 0; cx < bw; cx++)
                {
                    if (cx > 0) sb.Append(',');
                    sb.Append('[');
                    for (int cy = 0; cy < bh; cy++)
                    {
                        if (cy > 0) sb.Append(',');
                        float v = buf[(cx * bh + cy) * bw + midZ];
                        sb.Append(v.ToString("F3"));
                    }
                    sb.Append(']');
                }
                sb.AppendLine("] }");
                sb.AppendLine("}");

                string outPath = Path.Combine(BepInEx.Paths.ConfigPath, $"voxcaves_dump_{ox}_{oz}.json");
                File.WriteAllText(outPath, sb.ToString());
                Log.LogInfo($"[ProceduralTerrain] Dump written → {outPath}");
                Log.LogInfo($"[ProceduralTerrain] Dump → {outPath}");
            }
            catch (Exception ex) { Log.LogError($"[ProceduralTerrain] Dump failed: {ex.Message}"); }
        }

        // ── Cross-zone face cache helpers ─────────────────────────────────────────

        // True when Carve's bake fast path will serve this zone (same conditions). That path uses the baked extent and
        // ignores the caller's range, so the bridge can skip ComputeYBounds (cold VanillaHeight builds, 48–357 ms).
        // THE bake-serve decision: Carve's fast path takes it; the bridge asks it up front to skip the Y-bounds scan.
        // pt_composedump / pt_rangediff force a fresh FillPhase1; parallel-bake workers must carve fresh.
        static bool BakeServeCandidate(int ox, int oz, int width, out BakeZone e)
        {
            e = null!;
            if (Plugin._composeDumpSb != null || _forceFreshCarve) return false;
            if (_parallelBakeActive && System.Threading.Thread.CurrentThread.ManagedThreadId != Plugin._mainThreadId) return false;
            return TryGetBakeZone(ox, oz, out e) && e != null && e.bw == width + 2 * _overlap;
        }
        // THE surface a location is placed on (and its groundwork pad levels to): composed, identical on every peer.
        // The surface locations land on: composed, stopped before the first mode with locationsurface=false.
        internal static float LocationSurfaceY(float x, float z, WorldGenerator? wg) => ComposedSurfaceHeight(x, z, wg, LocationStage());
        internal static int LocationStage()
        {
            foreach (var m in _pipeline) if (!m.LocationSurface && m.PipelineIndex >= 0) return m.PipelineIndex;
            return int.MaxValue;
        }

        // THE real top surface at (x,z): the bake's top crossing → this zone's live carve → the composed surface.
        // Location placement and the groundwork pads both read it, so a pad and its location always agree.
        internal static float RealSurfaceY(float x, float z, WorldGenerator? wg, out string src)
        {
            if (TryGetBakeSurfaceY(x, z, out float y)) { src = "bake"; return y; }
            if (TrySampleSurfaceY(x, z, out y)) { src = "live"; return y; }
            src = "composed"; return ComposedSurfaceHeight(x, z, wg);
        }
        internal static bool WillServeFromBake(int ox, int oz, int width, out int yLo, out int yHi)
        {
            yLo = yHi = 0;
            if (!_bakeLoadAttempted) { _bakeLoadAttempted = true; LoadBakeFile(); }
            if (!BakeServeCandidate(ox, oz, width, out var e)) return false;
            yLo = e.extLo; yHi = e.extLo + e.bh;
            return true;
        }

        internal static (int yLo, int yHi) ComputeYBoundsPublic(int ox, int oz, int w, float s, WorldGenerator wg)
            => ComputeYBounds(ox, oz, w, s, wg);

        // A zone's Y bounds, stored for good: a pure function of the zone (and cfg/world), two ints each. Every caller
        // (the carve, the composed surface, veg, prefetch) reads the same stored answer.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, int, float), (int, int)> _yBoundsStore = new();
        static object? _yBoundsFor;
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, int, float), (int, int)> _zoneExtentStore = new();
        static object? _zoneExtentFor;
        static (int yLo, int yHi) ComputeYBounds(int ox, int oz, int w, float s, WorldGenerator wg)
        {
            var owner = (_biomeParams, wg);
            if (!Equals(_yBoundsFor, owner)) { _yBoundsStore.Clear(); _yBoundsFor = owner; }
            var key = (ox, oz, w, s);
            if (_yBoundsStore.TryGetValue(key, out var hit)) { _ybSplit = "stored"; return hit; }
            var r = ComputeYBoundsCore(ox, oz, w, s, wg);
            _yBoundsStore[key] = r;
            return r;
        }
        static (int yLo, int yHi) ComputeYBoundsCore(int ox, int oz, int w, float s, WorldGenerator wg)
        {
            int overlap = _overlap;
            float minH = float.MaxValue, maxH = float.MinValue;
            float minWX = 0, minWZ = 0, maxWX = 0, maxWZ = 0;   // track the extreme columns for the anomaly report
            // COARSE sample: bounds only need the surface min/max, not every column. Step 4 cuts the per-column ApplyAll
            // (the invade hot-path) ~16× here; the caller's hi/lo margins (24+ vox) absorb any peak missed between samples.
            const int yStep = 4;
            long ybGround = 0, ybApply = 0; int ybN = 0;
            for (int gx = -overlap; gx <= w + overlap; gx += yStep)
            for (int gz = -overlap; gz <= w + overlap; gz += yStep)
            {
                float wx = (ox + gx) * s, wz = (oz + gz) * s;
                // Bound by the COMPOSED surface (vanilla + heightmap modes) so the extent covers caldera massif/rim/bowl.
                long _yt0 = System.Diagnostics.Stopwatch.GetTimestamp();
                float g0 = GroundHeight(wx, wz, wg);
                long _yt1 = System.Diagnostics.Stopwatch.GetTimestamp();
                float h = g0 / s;   // g0 already carries the heightmap modes (canvas)
                long _yt2 = System.Diagnostics.Stopwatch.GetTimestamp();
                ybGround += _yt1 - _yt0; ybApply += _yt2 - _yt1; ybN++;
                if (h < minH) { minH = h; minWX = wx; minWZ = wz; }
                if (h > maxH) { maxH = h; maxWX = wx; maxWZ = wz; }
            }
            // MEASURE the over/underflow: an extreme composed height here is what explodes the buffer (saturated zone).
            // A sane zone spans well under ~400 voxels; log the culprit column + value when it doesn't.
            if (HeightmapMode._anomalyN < 40 && (maxH - minH) > 400f)
            {
                HeightmapMode._anomalyN++;
                Log.LogWarning($"[PT-ybounds-anom] zone({ox},{oz}) span={(maxH - minH):F0}vox  minH={minH * s:F0}m @({minWX:F0},{minWZ:F0})  maxH={maxH * s:F0}m @({maxWX:F0},{maxWZ:F0})");
            }
            _ybSplit = $"n={ybN} ground={TsMs(0, ybGround):F1} modes={TsMs(0, ybApply):F1}";
            return ((int)Math.Floor(minH) - 2, (int)Math.Ceiling(maxH) + 2);
        }
        // Last ComputeYBounds split on this thread (sample count, GroundHeight ms, HeightmapMode.ApplyAll ms) — read by [PT-serve].
        [ThreadStatic] internal static string? _ybSplit;
        // Carve's own pre-source split on this thread (LoadBakeFile / BuildLocationCache / TryGetBakeZone / PopulateSparseFromBake).
        [ThreadStatic] internal static string? _carvePreSplit;

        // The coarse-Y running field samples levels at cy = 0, cvY, 2cvY… measured from the buffer bottom (extLo).
        // Unaligned, two buffers with different extLo (live vs bake, or two neighbouring zones) sample DIFFERENT
        // world-Y lattices → the interpolated surface lands up to a voxel apart (measured: pt_rangediff, whole
        // surface layers flipping at coarseY=4) → steps at zone seams. Snapping extLo to a multiple of CellVoxY
        // puts every buffer on the same world lattice. No-op at coarseY=1 (full-res bake).
        // The mode's corridor-network request. Args are the PEAK over biomes using the mode (unblended), so every zone
        // asks for the identical network → one build, cached (see LocationVoronoi.GetNetwork). fb* = the cell's
        // blended values (a floor for the peak). Shared by the carve and WarmCorridorNetworks so their keys match.
        internal static LocationVoronoi.CorridorNetwork? GetModeNetwork(int mi, float fbCov, float fbMrg, float fbRad, float fbMinD,
                                                                        float fbChainN, float fbChainStep, float biomeMajority, out int biomeMask)
        {
            // Peak over the biomes' own (unblended) values only. The cell's blended value is used only when no biome
            // has the param: as a floor it leaked float noise (0.8500001 vs 0.85) into the key → a new 36s network
            // build mid-session, holding every carve on the build lock (→ 838 gate give-ups at exactly 20s).
            float Peak(int idx, float fb) { bool any = false; float pk = float.MinValue; foreach (var kv in _biomeParams) { var bp = kv.Value; if (bp != null && mi < bp.Length && bp[mi] != null && idx < bp[mi].Length) { any = true; if (bp[mi][idx] > pk) pk = bp[mi][idx]; } } return any ? pk : fb; }
            float covP = Peak(6, fbCov), mergeP = Peak(58, fbMrg), radP = Peak(56, fbRad), minDP = Peak(63, fbMinD);
            float inlandGoal = Peak(26, fbChainN) * Mathf.Abs(Peak(27, fbChainStep));
            float minClr = (radP > 0f ? radP : 0f) + Mathf.Max(Plugin._corridorClearance, 20f);   // rim clears locations
            // biome mask = biomes whose params use THIS mode (parity with the biomemajority gate). 0 = no filter
            // (mode carves everywhere). Confines the sewer network to its biome(s).
            int mask = 0;
            if (biomeMajority > 0f)
                foreach (var kv in _biomeParams) { var bp = kv.Value; if (bp != null && mi < bp.Length && bp[mi] != null && bp[mi].Length > 0 && bp[mi][0] > 0f) mask |= (int)kv.Key; }
            biomeMask = mask;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { return LocationVoronoi.GetNetwork(Plugin._corridorSteiner, Plugin._corridorClearance,
                                              covP, mergeP, minClr, minDP, RiverWaterLevel, inlandGoal, mask, mi); }
            finally { _netMs += TsMs(t0, System.Diagnostics.Stopwatch.GetTimestamp()); }
        }

        // Build the global corridor graph + every chain-routed mode's network in the BACKGROUND as soon as the location
        // set is known, instead of on the first canal zone (measured: 76s, every canal zone + the spawn gate blocked
        // behind it). Builds are single-flighted, so a carve arriving mid-warm-up just waits for the same build.
        static int _warmGen;
        static int _slowStampLogs;
        internal static volatile bool _corridorWarmBusy;   // true while the background warm-up runs (the gate's clock waits for it)
        internal static void WarmCorridorNetworks()
        {
            if (!_corridorGraph) return;
            int gen = System.Threading.Interlocked.Increment(ref _warmGen);
            _corridorWarmBusy = true;
            WarmStage("queued");
            long tq = System.Diagnostics.Stopwatch.GetTimestamp();
            System.Threading.Tasks.Task.Run(() =>
            {
                WarmStage($"task started {TsMs(tq, System.Diagnostics.Stopwatch.GetTimestamp()):F0}ms after queueing (thread {System.Threading.Thread.CurrentThread.ManagedThreadId})");
                Log.LogInfo($"[PT-corridorwarm] {_warmStage}");
                try { WarmCorridorCore(gen, noBuild: false, out _); WarmStage("done"); }
                catch (Exception e) { Log.LogWarning($"[PT-corridorwarm] failed: {e}"); }
                finally { if (gen == _warmGen) _corridorWarmBusy = false; }
            });
        }

        // Graph + every chain-routed mode's network. noBuild: only LOAD stored copies (bake / sidecar, hash-validated);
        // returns false if any is missing or stale, without building (the client then asks the server instead).
        // Last step the warm-up reached + when (main-thread watchdog in CorridorSyncTick reports it if it stops moving).
        internal static volatile string _warmStage = "idle";
        internal static long _warmStageAt;
        internal static void WarmStage(string s) { _warmStage = s; System.Threading.Interlocked.Exchange(ref _warmStageAt, System.Diagnostics.Stopwatch.GetTimestamp()); }
        internal static bool WarmCorridorCore(int gen, bool noBuild, out int nets)
        {
            nets = 0;
            LocationVoronoi.NoBuild = noBuild;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                WarmStage("graph: Get");
                if (LocationVoronoi.Get(_corridorSteiner, _corridorClearance) == null) { WarmStage("graph: null"); return false; }
                double gMs = sw.Elapsed.TotalMilliseconds;
                var pipeline = _pipeline;
                for (int mi = 0; mi < pipeline.Length; mi++)
                {
                    if (gen != _warmGen) return false;   // superseded (new location set / reload)
                    float route = 0f, maj = 0f;
                    foreach (var kv in _biomeParams)
                    {
                        var bp = kv.Value; if (bp == null || mi >= bp.Length || bp[mi] == null) continue;
                        if (bp[mi].Length > 55 && bp[mi][55] > route) route = bp[mi][55];
                        if (bp[mi].Length > 42 && bp[mi][42] > maj) maj = bp[mi][42];
                    }
                    if (route <= 0.5f) continue;
                    WarmStage($"network mode {mi}");
                    if (GetModeNetwork(mi, 0f, 0f, 0f, 0f, 0f, 0f, maj, out _) == null) { WarmStage($"network mode {mi}: null"); return false; }
                    nets++;
                }
                Log.LogInfo($"[PT-corridorwarm] graph {gMs:F0}ms + {nets} mode network(s), total {sw.Elapsed.TotalMilliseconds:F0}ms (background{(noBuild ? ", load-only check" : "")})");
                return true;
            }
            finally { LocationVoronoi.NoBuild = false; }
        }

        static int AlignDownY(int y) { int c = CellVoxY; int r = ((y % c) + c) % c; return y - r; }
        // Setup-phase section timer (BakeSdfSetup breakdown for slow-carve [PT-phases] lines). SetupMark(label) books the
        // time since the previous mark under label; per-thread, reset per carve.
        [ThreadStatic] static List<(string label, double ms)>? _setupMarks;
        [ThreadStatic] static long _setupMarkT;
        // Managed-heap growth per setup step (GC.GetTotalMemory: PROCESS-wide, so only meaningful with one carving thread —
        // rollingthreads=1). A collection mid-step can make a step read negative.
        [ThreadStatic] static List<(string label, long bytes)>? _setupMemMarks;
        [ThreadStatic] static long _setupMemT, _carveMem0;
        [ThreadStatic] static string? _setupMemStr;
        [ThreadStatic] static string? _setupTopStr;
        [ThreadStatic] static double _setupMarkSum, _setupNetMs;
        [ThreadStatic] static string? _islandSplit;
        // pt_nbrcheck: hash of the running coarse field after every setup step (only while _captureField), so two carves
        // can be compared step by step and the first divergent step named.
        [ThreadStatic] internal static List<(string label, ulong hash)>? _capStepHashes;
        [ThreadStatic] static int _runLen;
        [ThreadStatic] static bool _runHashOn;
        [ThreadStatic] static ulong _capHHash;
        [ThreadStatic] internal static string? _capLocsStr;
        static ulong HashF(float[] a, int n)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < n && i < a.Length; i++) { h ^= (uint)BitConverter.SingleToInt32Bits(a[i]); h *= 1099511628211UL; }
            return h;
        }
        static ulong HashModeArrays(float[][][]? m, int n)   // only the cells this carve uses (arrays are grow-only, tails stale)
        {
            ulong h = 14695981039346656037UL;
            if (m == null) return h;
            foreach (var mode in m) if (mode != null) foreach (var p in mode) if (p != null)
                for (int i = 0; i < n && i < p.Length; i++) { h ^= (uint)BitConverter.SingleToInt32Bits(p[i]); h *= 1099511628211UL; }
            return h;
        }
        static void SetupMarkReset() { _nbrBuildMs = 0; _nbrWaitMs = 0; _netMs = 0; _nbrBuilds = 0; (_setupMarks ??= new List<(string, double)>()).Clear(); _setupMarkT = System.Diagnostics.Stopwatch.GetTimestamp(); (_setupMemMarks ??= new List<(string, long)>()).Clear(); _setupMemT = _carveMem0 = GC.GetTotalMemory(false); _runHashOn = false; _capStepHashes?.Clear(); _capHHash = 14695981039346656037UL; }
        static void SetupMark(string label)
        {
            if (_captureField)
            {
                if (label == "runinit") _runHashOn = true;
                if (_runHashOn && _runSDF != null && _runLen > 0 && _runLen <= _runSDF.Length)
                {
                    ulong h = 14695981039346656037UL;
                    for (int i = 0; i < _runLen; i++) { h ^= (uint)BitConverter.SingleToInt32Bits(_runSDF[i]); h *= 1099511628211UL; }
                    (_capStepHashes ??= new List<(string, ulong)>()).Add((label, h));
                }
            }
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            _setupMarks?.Add((label, (t - _setupMarkT) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
            _setupMarkT = t;
            long m = GC.GetTotalMemory(false); _setupMemMarks?.Add((label, m - _setupMemT)); _setupMemT = m;
        }
        static string SetupMemTop(int n)
        {
            if (_setupMemMarks == null || _setupMemMarks.Count == 0) return "";
            var agg = new Dictionary<string, long>();
            foreach (var (l, b) in _setupMemMarks) agg[l] = (agg.TryGetValue(l, out var v) ? v : 0) + b;
            return string.Join(" ", agg.OrderByDescending(kv => Math.Abs(kv.Value)).Take(n).Select(kv => $"{kv.Key}={kv.Value / 1048576.0:+0;-0}MB"));
        }
        static string SetupTop(int n)
        {
            if (_setupMarks == null || _setupMarks.Count == 0) return "";
            var agg = new Dictionary<string, double>();
            foreach (var (l, ms) in _setupMarks) agg[l] = (agg.TryGetValue(l, out var v) ? v : 0) + ms;
            return string.Join(" ", agg.OrderByDescending(kv => kv.Value).Take(n).Select(kv => $"{kv.Key}={kv.Value:F0}"));
        }
        [ThreadStatic] static int _lastFixpointHops;
        // Split timers for [PT-phases] (per carve, this thread). Island span sub-steps, plus what ResolveGrounding and
        // the corridor-network lookup spend INSIDE the spans that contain them.
        [ThreadStatic] static double _nbrBuildMs, _nbrWaitMs, _netMs;
        [ThreadStatic] static int _nbrBuilds;
        static double TsMs(long a, long b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        [ThreadStatic] internal static bool _forceFreshCarve;      // pt_rangediff: skip the bake serve
        [ThreadStatic] internal static bool _forceRangeOverride;   // pt_rangediff: carve on the caller's range (old live behaviour)
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), (int lo, int hi)> _voxScan = new();   // last Voxheim InitialScan per zone (pt_rangediff)
        [ThreadStatic] static float _mdPeakX, _mdPeakZ;

        static readonly (int dx, int dz, int inFace)[] FaceHops = {
            (-1,  0, 1),
            ( 1,  0, 0),
            ( 0, -1, 3),
            ( 0,  1, 2),
        };

        internal static long _nbrWhyEvicted, _nbrWhyBaked, _nbrWhyNew;

        // A neighbour's own face labels: cached, or computed now (single-flight with other bake workers).
        static ZoneFaceCache? GetZoneFaces(int ox, int oz, int zox, int zoz, int w, float s, WorldGenerator wg, ref int computed)
        {
            int res = ResTag;
            if (_zoneFaceCache.TryGetValue((zox, zoz), out var nc) && nc.percolValid && nc.res == res) return nc;
            bool claimedN = false;
            long tw = System.Diagnostics.Stopwatch.GetTimestamp();
            bool waited = _rollCapturing && WaitForZoneFace((zox, zoz), out claimedN);
            _nbrWaitMs += TsMs(tw, System.Diagnostics.Stopwatch.GetTimestamp());
            if (waited && _zoneFaceCache.TryGetValue((zox, zoz), out nc) && nc.percolValid && nc.res == res) return nc;
            bool capWas = _captureField; _captureField = false;   // pt_nbrcheck: neighbour setups aren't this carve's steps
            string why = _zoneFaceEverValid.ContainsKey((zox, zoz)) ? "evicted" : HasBakedZone(zox, zoz) ? "baked" : "new";
            System.Threading.Interlocked.Increment(ref why == "evicted" ? ref _nbrWhyEvicted : ref why == "baked" ? ref _nbrWhyBaked : ref _nbrWhyNew);
            try
            {
                long tb = System.Diagnostics.Stopwatch.GetTimestamp();
                var (zyLo, zyHi) = ComputeYBounds(zox, zoz, w, s, wg);
                var r = ComputeZoneFaceCache(zox, zoz, w, zyLo, zyHi);
                _nbrBuildMs += TsMs(tb, System.Diagnostics.Stopwatch.GetTimestamp()); _nbrBuilds++;
                computed++;
                Log.LogInfo($"[PT-nbr] ({ox},{oz}) rebuilt neighbour ({zox},{zoz}): {why}  (totals evicted={_nbrWhyEvicted} baked={_nbrWhyBaked} new={_nbrWhyNew}; nbrfield {NeighborFieldCache.Count} fields {NeighborFieldCache.Bytes >> 20}MB)");
                return r;
            }
            finally { _captureField = capWas; if (claimedN) ReleaseZone((zox, zoz)); }
        }

        // Which of this zone's ungrounded face regions are grounded THROUGH neighbours: union-find over
        // (zone, region) nodes, joined wherever solid touches solid across a shared face, for every zone within
        // _islandRadius zones (Chebyshev) of this one. Each zone's labels depend only on its own field, and the
        // result is the connectivity closure inside the radius — so it doesn't depend on carve order or on what
        // happens to be cached. Beyond the radius counts as not grounded, every time.
        static bool[] ResolveGrounding(int ox, int oz, int w, ZoneFaceCache self)
        {
            var result = new bool[self.nLabels];
            float s  = _scale ?? 1f;
            var   wg = WorldGenerator.instance;
            if (wg == null) return result;
            int R = _islandRadius;
            int computed = 0;
            _lastFixpointHops = 0;

            var ids    = new Dictionary<(int, int, int), int>();
            var parent = new List<int> { 0 };   // node 0 = GROUND
            int Find(int a) { while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; } return a; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) { if (a < b) parent[b] = a; else parent[a] = b; } }
            var queue = new Queue<(int, int, int)>();
            int Id(int zx, int zz, int lab, bool enqueue)
            {
                if (lab == 1) return 0;
                if (ids.TryGetValue((zx, zz, lab), out int id)) return id;
                id = parent.Count; parent.Add(id); ids[(zx, zz, lab)] = id;
                if (enqueue) queue.Enqueue((zx, zz, lab));
                return id;
            }
            var zones = new Dictionary<(int, int), ZoneFaceCache?> { [(ox, oz)] = self };

            for (int lab = 2; lab < self.nLabels; lab++) Id(ox, oz, lab, true);

            while (queue.Count > 0)
            {
                var (zx, zz, lab) = queue.Dequeue();
                var Z = zones[(zx, zz)]!.Value;
                int me = ids[(zx, zz, lab)];
                for (int f = 0; f < 4; f++)
                {
                    var (dx, dz, inF) = FaceHops[f];
                    int nx = zx + dx * w, nz = zz + dz * w;
                    if (Math.Max(Math.Abs(nx - ox), Math.Abs(nz - oz)) > R * w) continue;   // outside radius
                    ushort[] arr = f == 0 ? Z.negX : f == 1 ? Z.posX : f == 2 ? Z.negZ : Z.posZ;
                    if (Array.IndexOf(arr, (ushort)lab) < 0) continue;
                    if (!zones.TryGetValue((nx, nz), out var Nopt))
                    {
                        Nopt = GetZoneFaces(ox, oz, nx, nz, w, s, wg, ref computed);
                        zones[(nx, nz)] = Nopt;
                    }
                    if (Nopt == null) continue;
                    var N = Nopt.Value;
                    ushort[] narr = inF == 0 ? N.negX : inF == 1 ? N.posX : inF == 2 ? N.negZ : N.posZ;
                    for (int cy = 0; cy < Z.bh; cy++)
                    {
                        int ncy = Z.extLo + cy - N.extLo;
                        if (ncy < 0 || ncy >= N.bh) continue;
                        for (int cp = 0; cp < Z.bw && cp < N.bw; cp++)
                        {
                            if (arr[cy * Z.bw + cp] != lab) continue;
                            int m = narr[ncy * N.bw + cp];
                            if (m == 0) continue;
                            Union(me, Id(nx, nz, m, true));
                        }
                    }
                }
            }

            int g = 0;
            for (int lab = 2; lab < self.nLabels; lab++)
                if (Find(ids[(ox, oz, lab)]) == Find(0)) { result[lab] = true; g++; }

            _lastFixpointHops = computed;
            if (computed > 0) System.Threading.Interlocked.Add(ref _fixpointNeighborsComputed, computed);
            Log.LogInfo($"[PT-island] ({ox},{oz}) R={R}: {self.nLabels - 2} face region(s), {g} grounded via neighbours; {zones.Count - 1} zone(s) visited, {computed} computed, {ids.Count} regions");
            return result;
        }

        // ── Raw-field steps shared by Carve and ComputeZoneFaceCache (one definition → the two can't drift) ──

        static bool IsKnownVanilla(int ox, int oz, int width, float s, WorldGenerator? wg)
        {
            float zoneX = (ox + width * 0.5f) * s;
            float zoneZ = (oz + width * 0.5f) * s;
            bool knownVanilla = false;
            if (wg != null && _modifiedBiomes.Count > 0)
            {
                float m = width * s * 0.5f + _biomeBlendRadius + _coastFade;
                knownVanilla = !_modifiedBiomes.Contains(wg.GetBiome(zoneX, zoneZ))
                    && !_modifiedBiomes.Contains(wg.GetBiome(zoneX - m, zoneZ - m))
                    && !_modifiedBiomes.Contains(wg.GetBiome(zoneX + m, zoneZ - m))
                    && !_modifiedBiomes.Contains(wg.GetBiome(zoneX - m, zoneZ + m))
                    && !_modifiedBiomes.Contains(wg.GetBiome(zoneX + m, zoneZ + m));
            }
            else if (_modifiedBiomes.Count == 0)
            {
                knownVanilla = true;   // no biome has active modes at all (e.g. floor-test config)
            }
            return knownVanilla;
        }

        internal static float _maxAvoidFade;   // widest avoidlocations fade in the config (set with the biome params)
        static List<(Vector2 pos, float extR)> NearbyLocs(int ox, int oz, int width, float s)
        {
            float zoneX = (ox + width * 0.5f) * s;
            float zoneZ = (oz + width * 0.5f) * s;
            float searchR = width * s * 0.5f + 200f + Mathf.Max(LocFadeR, _maxAvoidFade);
            var nearbyLocs = new List<(Vector2 pos, float extR)>();
            foreach (var loc in _locationPositions)
            {
                float dx = loc.pos.x - zoneX, dz = loc.pos.y - zoneZ;
                float locSearchR = Mathf.Max(loc.extR, LocProtectR) + LocFade(loc.extR);
                if (dx * dx + dz * dz < (searchR + locSearchR) * (searchR + locSearchR))
                    nearbyLocs.Add((loc.pos, LocProtectRadius(loc.pos, loc.extR)));
            }
            return nearbyLocs;
        }

        // THE zone's Y extent: surface bounds widened by the blended profiles' floor/extendUp margins, on the
        // world-aligned coarse-Y lattice. Reads this thread's _blendedProfs (call after the zone blend).
        internal static void ZoneExtent(int yLo, int yHi, int cw4, float s, bool knownVanilla, out int extLo, out int extHi)
        {
            ComputeMargins(cw4, s, knownVanilla, out int loMargin, out int hiMargin);
            extLo = AlignDownY(yLo - loMargin); extHi = yHi + hiMargin;
        }
        static void ComputeMargins(int cw4, float s, bool knownVanilla, out int loMargin, out int hiMargin)
        {
            hiMargin = 24; loMargin = 24;
            if (!knownVanilla)   // vanilla zones: _blendedProfs is stale (blend skipped) → default margins
            {
                float maxExtM = 0f, maxFloor = 0f;
                // Floor + extendUp margins from blended profile-level params (per-zone, per-biome)
                for (int i = 0; i < cw4 * cw4 && _blendedProfs != null && i < _blendedProfs.Length; i++)
                {
                    if (_blendedProfs[i].floorDepth > maxFloor) maxFloor = _blendedProfs[i].floorDepth;
                    if (_blendedProfs[i].extendUp  > maxExtM)  maxExtM  = _blendedProfs[i].extendUp;
                }
                if (maxExtM  > 0f) hiMargin = Mathf.Max(24, (int)Mathf.Ceil(maxExtM  / s) + 8);
                if (maxFloor > 0f) loMargin = Mathf.Max(24, (int)Mathf.Ceil(maxFloor / s) + 4);
                if (_fieldDepthLo > 0f) loMargin = Mathf.Max(loMargin, (int)Mathf.Ceil(_fieldDepthLo / s));   // deepen field for deep tunnels
            }
        }

        // Reads _cb.bkModeParams → call AFTER BakeSdfSetup.
        static void ModeActivity(bool knownVanilla, out bool anyPipelineActive, out bool any3dActive)
        {
            anyPipelineActive = !knownVanilla && _pipeline.Length > 0 && _cb.bkModeParams != null &&
                _pipeline.Any(m => _cb.bkModeParams![m.PipelineIndex][0].Any(v => v > 0f));
            // Heightmap-only zones (caldera/dunes) need no coarse SDF: with the canvas on, GroundHeight carries the
            // composed surface, so VanillaFill emits it at full res. FillPhase1 only when a real 3D SDF mode is active.
            bool a = anyPipelineActive;
            any3dActive = a &&
                _pipeline.Any(m => !(m is HeightmapMode) && _cb.bkModeParams![m.PipelineIndex][0].Any(v => v > 0f));
        }

        // Center blended profile (or default) + pass count. transitionblurpasses is a floor on every active zone.
        static int BlurPassesFor(int cw4, bool anyPipelineActive, out CaveProfile blurProf)
        {
            blurProf = (_blendedProfs != null && (cw4 / 2) * cw4 + cw4 / 2 < _blendedProfs.Length)
                ? _blendedProfs[(cw4 / 2) * cw4 + cw4 / 2] : CaveProfile.Default;
            return anyPipelineActive
                ? Mathf.Max(Mathf.CeilToInt(blurProf.blur_passes), _transitionBlurPasses)
                : 0;
        }

        static void BlurField(float[] buf, float[] tmp, float[] orig, int bw, int bh, int blurPasses, CaveProfile blurProf)
        {
            const float taubinLambda = 0.5f;
            const float taubinMu    = -0.53f;
            int   pbSz = bw * bh * bw;

            void TaubinStep(float weight)
            {
                if (blurProf.perona_k > 0f)
                {
                    float invK2 = 1f / (blurProf.perona_k * blurProf.perona_k);
                    float lam   = blurProf.perona_lambda;
                    for (int cx = 0; cx < bw; cx++)
                    for (int cy = 0; cy < bh; cy++)
                    for (int cz = 0; cz < bw; cz++)
                    {
                        int   i    = (cx * bh + cy) * bw + cz;
                        float v    = buf[i], flux = 0f;
                        if (cx > 0)    { float d = buf[((cx-1)*bh+cy)*bw+cz] - v; flux += Mathf.Exp(-d*d*invK2) * d; }
                        if (cx < bw-1) { float d = buf[((cx+1)*bh+cy)*bw+cz] - v; flux += Mathf.Exp(-d*d*invK2) * d; }
                        if (cy > 0)    { float d = buf[(cx*bh+(cy-1))*bw+cz] - v; flux += Mathf.Exp(-d*d*invK2) * d; }
                        if (cy < bh-1) { float d = buf[(cx*bh+(cy+1))*bw+cz] - v; flux += Mathf.Exp(-d*d*invK2) * d; }
                        if (cz > 0)    { float d = buf[(cx*bh+cy)*bw+(cz-1)] - v; flux += Mathf.Exp(-d*d*invK2) * d; }
                        if (cz < bw-1) { float d = buf[(cx*bh+cy)*bw+(cz+1)] - v; flux += Mathf.Exp(-d*d*invK2) * d; }
                        tmp[i] = v + lam * flux;
                    }
                }
                else
                {
                    for (int cx = 0; cx < bw; cx++)
                    {
                        bool full = cx >= 2 && cx <= bw - 3;
                        for (int cy = 0; cy < bh; cy++)
                        for (int cz = 0; cz < bw; cz++)
                        {
                            int i = (cx * bh + cy) * bw + cz;
                            tmp[i] = full
                                ? buf[((cx-2)*bh+cy)*bw+cz]*0.0625f + buf[((cx-1)*bh+cy)*bw+cz]*0.25f
                                  + buf[i]*0.375f
                                  + buf[((cx+1)*bh+cy)*bw+cz]*0.25f + buf[((cx+2)*bh+cy)*bw+cz]*0.0625f
                                : buf[i];
                        }
                    }
                    for (int cx = 0; cx < bw; cx++)
                    for (int cy = 0; cy < bh; cy++)
                    for (int cz = 0; cz < bw; cz++)
                    {
                        int i = (cx * bh + cy) * bw + cz;
                        buf[i] = (cz >= 2 && cz <= bw - 3)
                            ? tmp[(cx*bh+cy)*bw+(cz-2)]*0.0625f + tmp[(cx*bh+cy)*bw+(cz-1)]*0.25f
                              + tmp[i]*0.375f
                              + tmp[(cx*bh+cy)*bw+(cz+1)]*0.25f + tmp[(cx*bh+cy)*bw+(cz+2)]*0.0625f
                            : tmp[i];
                    }
                    for (int cx = 0; cx < bw; cx++)
                    for (int cy = 0; cy < bh; cy++)
                    for (int cz = 0; cz < bw; cz++)
                    {
                        int i = (cx * bh + cy) * bw + cz;
                        tmp[i] = (cy >= 2 && cy <= bh - 3)
                            ? buf[(cx*bh+(cy-2))*bw+cz]*0.0625f + buf[(cx*bh+(cy-1))*bw+cz]*0.25f
                              + buf[i]*0.375f
                              + buf[(cx*bh+(cy+1))*bw+cz]*0.25f + buf[(cx*bh+(cy+2))*bw+cz]*0.0625f
                            : buf[i];
                    }
                }
                for (int i = 0; i < pbSz; i++)
                    buf[i] = orig[i] + weight * (tmp[i] - orig[i]);
            }

            for (int pass = 0; pass < blurPasses; pass++)
            {
                Array.Copy(buf, orig, pbSz);
                TaubinStep(taubinLambda);
                Array.Copy(buf, orig, pbSz);
                TaubinStep(taubinMu);
            }
        }

        static ZoneFaceCache ComputeZoneFaceCache(int ox, int oz, int w, int yLo, int yHi)
        {
            int overlap = _overlap;
            float s  = _scale ?? 1f;
            var   wg = WorldGenerator.instance;

            int bwZ = w + 2 * overlap;
            int cw4 = CarveCellCount(bwZ);   // +1 far-side guard cell (see cw4Early note)

            // SAME raw-field steps as Carve (shared helpers) so this neighbour's face/percol flags describe the field
            // the zone itself will carve: vanilla pre-check, blend, margins, setup, fill choice, blur.
            bool knownVanilla = IsKnownVanilla(ox, oz, w, s, wg);
            if (wg != null && !knownVanilla) BakeBlendedProfiles(cw4, ox, oz, overlap, s, wg);
            ZoneExtent(yLo, yHi, cw4, s, knownVanilla, out int extLo, out int extHi);
            int bhZ    = extHi - extLo + 1;
            int bufSz  = bwZ * bhZ * bwZ;

            if (_cb.precomputeBuf == null || _cb.precomputeBuf.Length < bufSz) _cb.precomputeBuf = new float[bufSz];
            float[] buf = _cb.precomputeBuf;

            InitNoise();

            var nearby = NearbyLocs(ox, oz, w, s);
            BakeSdfSetup(ox, oz, overlap, s, extLo, bhZ, bwZ, cw4, wg, nearby);
            ModeActivity(knownVanilla, out bool anyActive, out bool any3d);
            if (anyActive && any3d)
                FillPhase1(buf, bwZ, bhZ, extLo, s, ox, oz, overlap, wg, cw4, nearby);
            else
                VanillaFill(buf, bwZ, bhZ, extLo, s, ox, oz, overlap, wg, null);
            NeighborFieldCache.Put(ox, oz, extLo, bhZ, bwZ, buf, anyActive, any3d);   // pre-blur raw field + mode flags, so this zone's own carve skips setup AND fill
            int nbPasses = BlurPassesFor(cw4, anyActive, out var nbProf);
            if (nbPasses > 0)
            {
                if (_cb.precomputeTmp  == null || _cb.precomputeTmp.Length  < bufSz) _cb.precomputeTmp  = new float[bufSz];
                if (_cb.precomputeOrig == null || _cb.precomputeOrig.Length < bufSz) _cb.precomputeOrig = new float[bufSz];
                BlurField(buf, _cb.precomputeTmp, _cb.precomputeOrig, bwZ, bhZ, nbPasses, nbProf);
            }

            int stX   = bhZ * bwZ;
            int bufSz2 = bwZ * bhZ * bwZ;
            if (_cb.visitedBuf    == null || _cb.visitedBuf.Length    < bufSz2) _cb.visitedBuf    = new bool[bufSz2];
            if (_cb.islandQueue   == null || _cb.islandQueue.Length   < bufSz2) _cb.islandQueue   = new int[bufSz2];
            if (_cb.percolVisited == null || _cb.percolVisited.Length < bufSz2) _cb.percolVisited = new bool[bufSz2];
            GroundFlood(buf, _cb.visitedBuf, _cb.islandQueue, bwZ, bhZ, stX, out _);
            int terNegX = overlap, terPosX = overlap + w - 1, terNegZ = overlap, terPosZ = overlap + w - 1;
            // Own data only (no neighbour seeding): identical to what this zone's own carve stores.
            var cache = LabelFaces(buf, _cb.visitedBuf, _cb.percolVisited, _cb.islandQueue, bwZ, bhZ, stX, terNegX, terPosX, terNegZ, terPosZ, extLo);
            PutZoneFace((ox, oz), cache);
            return cache;
        }

        // Solid flood from the bottom layer: visited = solid grounded inside this field. qTail = voxels reached.
        static void GroundFlood(float[] buf, bool[] visited, int[] queue, int bw, int bh, int stX, out int qTail)
        {
            Array.Clear(visited, 0, bw * bh * bw);
            qTail = 0;
            for (int cx = 0; cx < bw; cx++)
            for (int cz = 0; cz < bw; cz++)
            {
                int idx = cx * stX + cz;
                if (buf[idx] < 0f && !visited[idx]) { visited[idx] = true; queue[qTail++] = idx; }
            }
            FloodSolid(buf, visited, queue, bw, bh, stX, 0, ref qTail);
        }

        static void FloodSolid(float[] buf, bool[] visited, int[] queue, int bw, int bh, int stX, int qHead, ref int qTail)
        {
            while (qHead < qTail)
            {
                int idx = queue[qHead++];
                int cx = idx / stX, rem = idx % stX, cy = rem / bw, cz = rem % bw, ni;
                if (cx > 0)    { ni = idx - stX; if (!visited[ni] && buf[ni] < 0f) { visited[ni] = true; queue[qTail++] = ni; } }
                if (cx < bw-1) { ni = idx + stX; if (!visited[ni] && buf[ni] < 0f) { visited[ni] = true; queue[qTail++] = ni; } }
                if (cy > 0)    { ni = idx - bw;  if (!visited[ni] && buf[ni] < 0f) { visited[ni] = true; queue[qTail++] = ni; } }
                if (cy < bh-1) { ni = idx + bw;  if (!visited[ni] && buf[ni] < 0f) { visited[ni] = true; queue[qTail++] = ni; } }
                if (cz > 0)    { ni = idx - 1;   if (!visited[ni] && buf[ni] < 0f) { visited[ni] = true; queue[qTail++] = ni; } }
                if (cz < bw-1) { ni = idx + 1;   if (!visited[ni] && buf[ni] < 0f) { visited[ni] = true; queue[qTail++] = ni; } }
            }
        }

        // Region labels for the 4 territory faces of one zone, from its own field only. Face arrays [bh*bw]
        // (index cy*bw + perpendicular coord, full buffer width): 0 = air, 1 = solid grounded within this field,
        // >=2 = an ungrounded solid region (same id = connected inside this field). `grounded` = GroundFlood result.
        static ZoneFaceCache LabelFaces(float[] buf, bool[] grounded, bool[] seen, int[] queue, int bw, int bh, int stX,
                                        int tNX, int tPX, int tNZ, int tPZ, int extLo)
        {
            int fsz = bh * bw;
            var c = new ZoneFaceCache {
                extLo = extLo, bh = bh, bw = bw,
                negX = new ushort[fsz], posX = new ushort[fsz], negZ = new ushort[fsz], posZ = new ushort[fsz],
                percolValid = true, res = ResTag,
            };
            Array.Clear(seen, 0, bw * bh * bw);
            int next = 2;
            for (int f = 0; f < 4; f++)
            for (int cy = 0; cy < bh; cy++)
            for (int cp = 0; cp < bw; cp++)
            {
                int idx = f == 0 ? tNX * stX + cy * bw + cp
                        : f == 1 ? tPX * stX + cy * bw + cp
                        : f == 2 ? cp * stX + cy * bw + tNZ
                        :          cp * stX + cy * bw + tPZ;
                if (buf[idx] >= 0f) continue;
                if (grounded[idx]) { (f == 0 ? c.negX : f == 1 ? c.posX : f == 2 ? c.negZ : c.posZ)[cy * bw + cp] = 1; continue; }
                if (seen[idx]) continue;
                ushort lab = (ushort)Math.Min(next++, ushort.MaxValue);   // >65534 regions: the rest share one id (deterministic)
                int qHead = 0, qTail = 0;
                seen[idx] = true; queue[qTail++] = idx;
                while (qHead < qTail)
                {
                    int v = queue[qHead++];
                    int vx = v / stX, rem = v % stX, vy = rem / bw, vz = rem % bw, ni;
                    if (vx == tNX) c.negX[vy * bw + vz] = lab;
                    if (vx == tPX) c.posX[vy * bw + vz] = lab;
                    if (vz == tNZ) c.negZ[vy * bw + vx] = lab;
                    if (vz == tPZ) c.posZ[vy * bw + vx] = lab;
                    if (vx > 0)    { ni = v - stX; if (!seen[ni] && buf[ni] < 0f && !grounded[ni]) { seen[ni] = true; queue[qTail++] = ni; } }
                    if (vx < bw-1) { ni = v + stX; if (!seen[ni] && buf[ni] < 0f && !grounded[ni]) { seen[ni] = true; queue[qTail++] = ni; } }
                    if (vy > 0)    { ni = v - bw;  if (!seen[ni] && buf[ni] < 0f && !grounded[ni]) { seen[ni] = true; queue[qTail++] = ni; } }
                    if (vy < bh-1) { ni = v + bw;  if (!seen[ni] && buf[ni] < 0f && !grounded[ni]) { seen[ni] = true; queue[qTail++] = ni; } }
                    if (vz > 0)    { ni = v - 1;   if (!seen[ni] && buf[ni] < 0f && !grounded[ni]) { seen[ni] = true; queue[qTail++] = ni; } }
                    if (vz < bw-1) { ni = v + 1;   if (!seen[ni] && buf[ni] < 0f && !grounded[ni]) { seen[ni] = true; queue[qTail++] = ni; } }
                }
            }
            c.nLabels = Math.Min(next, (int)ushort.MaxValue + 1);
            return c;
        }

        // ── Placement height ──────────────────────────────────────────────────────────
        // Zone-grid origin (voxel coords) for a world point — MUST match how Carve/Voxheim key _sdfCache/_surfHCache
        // (origins are 64*k + gridOffset, gridOffset = ((-(int)(32/s)) mod 64); e.g. 64k+32 at s=1). The old
        // `gx - gx%64` form (offset 0) silently missed every lookup → location snapping + veg-conform no-op'd.
        internal const int ZoneWidthVox = 64;   // PT zone width in voxels (ZoneOriginFromWorld grid)
        internal static (int ox, int oz) ZoneOriginFromWorld(float worldX, float worldZ, float s)
        {
            const int width = ZoneWidthVox;
            int gridOffset = ((-(int)(32f / s)) % width + width) % width;
            int ox = (int)Math.Floor((worldX / s - gridOffset) / width) * width + gridOffset;
            int oz = (int)Math.Floor((worldZ / s - gridOffset) / width) * width + gridOffset;
            return (ox, oz);
        }

        internal static float FindCarvedSurfaceY(float worldX, float originalY, float worldZ)
        {
            float s = ActiveScale();
            int overlap = _overlap;
            int gx = Mathf.RoundToInt(worldX / s);
            int gz = Mathf.RoundToInt(worldZ / s);
            var (ox, oz) = ZoneOriginFromWorld(worldX, worldZ, s);
            (int bw, int extLo, float zs, float[] surfH) entry;
            lock (_surfHCache)
                if (!_surfHCache.TryGetValue((ox, oz), out entry)) return originalY;
            int cx = Mathf.Clamp(gx - (ox - overlap), 0, entry.bw - 1);
            int cz = Mathf.Clamp(gz - (oz - overlap), 0, entry.bw - 1);
            float sh = entry.surfH[cx * entry.bw + cz];
            return float.IsNaN(sh) ? originalY : Mathf.Max(originalY, sh);
        }

        // Zone key (ox,oz) that TrySampleSurfaceY will look up for a world point — for diagnostics.
        internal static string SurfKeyFor(float worldX, float worldZ)
        {
            var (ox, oz) = ZoneOriginFromWorld(worldX, worldZ, ActiveScale());
            string present;
            lock (_surfHCache) { var ks = new List<string>(); foreach (var k in _surfHCache.Keys) { ks.Add($"({k.Item1},{k.Item2})"); if (ks.Count >= 4) break; } present = string.Join(",", ks); }
            return $"({ox},{oz}) present[{present}]";
        }

        // Surface Y at a world point read straight from the BAKE (whole-world, deterministic) — unlike
        // TrySampleSurfaceY which only knows generated/visited zones (_surfHCache). Used by the FarLands bridge
        // to feed distant terrain where no zone is loaded. v6 crossings bakes only (current format); step==1.
        // Returns false if the zone isn't in the bake, the layout is unsupported, or the column has no surface.
        internal static bool TryGetBakeSurfaceY(float worldX, float worldZ, out float sh)
        {
            sh = 0f;
            float s = ActiveScale();
            var (ox, oz) = ZoneOriginFromWorld(worldX, worldZ, s);
            if (!TryGetBakeZone(ox, oz, out var e) || e == null) return false;
            if (e.colCross == null) return false;            // v5 dense layout not supported here
            int owned = e.nsx;
            if (e.nsz != owned || owned <= 0) return false;  // expect the step==1 owned WxW grid
            int ix = Mathf.RoundToInt(worldX / s) - ox;
            int iz = Mathf.RoundToInt(worldZ / s) - oz;
            if (ix < 0 || ix >= owned || iz < 0 || iz >= e.nsz) return false;
            int col = ix * e.nsz + iz;
            int ncols = e.nsx * e.nsz;
            // lazily build the per-column prefix-sum into colCross (counts are the low 7 bits of colNCross)
            var xoff = e.colXOff;
            if (xoff == null)
            {
                xoff = new int[ncols + 1];
                for (int c = 0; c < ncols; c++) xoff[c + 1] = xoff[c] + (e.colNCross[c] & 0x7F);
                e.colXOff = xoff;   // benign race: all threads compute the same array
            }
            int nc = e.colNCross[col] & 0x7F;
            if (nc == 0) return false;                       // no crossing in this column → no clean surface
            // crossings are sorted ascending and stored in bakCy units (relative to e.extLo); the topmost is
            // the surface. FLOOR to the highest SOLID voxel so this matches the LIVE surface real content conforms
            // to (TrySampleSurfaceY/PopulateSparseFromBake use `(extLo+cy)*s` at the last solid cy = floor(crossing)).
            // Returning the raw sub-voxel crossing left it up to ~1m HIGH → FarLands far rocks floated above the
            // real ones (the duplicate-rock bug). world Y = (floor(crossing) + e.extLo) * s.
            float top = e.colCross[xoff[col] + nc - 1];
            sh = ((float)Math.Floor(top) + e.extLo) * s;
            return true;
        }

        // Raw voxel surface Y at a world point (highest solid), or false if that zone's surfH isn't cached yet.
        // Used by the vegetation-conform patch to snap height and build a finite-diff surface normal.
        internal static bool TrySampleSurfaceY(float worldX, float worldZ, out float sh)
        {
            sh = 0f;
            float s = ActiveScale();
            int overlap = _overlap;
            var (ox, oz) = ZoneOriginFromWorld(worldX, worldZ, s);
            (int bw, int extLo, float zs, float[] surfH) entry;
            lock (_surfHCache)
                if (!_surfHCache.TryGetValue((ox, oz), out entry)) return false;
            // Fractional column coordinate within the zone buffer, then bilinear-blend the 4 surrounding columns
            // (nearest-neighbor rounding snapped trees to a column and read a neighbour's Y on slopes).
            float fx = worldX / s - (ox - overlap);
            float fz = worldZ / s - (oz - overlap);
            int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, entry.bw - 1), x1 = Mathf.Clamp(x0 + 1, 0, entry.bw - 1);
            int z0 = Mathf.Clamp(Mathf.FloorToInt(fz), 0, entry.bw - 1), z1 = Mathf.Clamp(z0 + 1, 0, entry.bw - 1);
            float tx = Mathf.Clamp01(fx - x0), tz = Mathf.Clamp01(fz - z0);
            float v00 = entry.surfH[x0 * entry.bw + z0], v10 = entry.surfH[x1 * entry.bw + z0];
            float v01 = entry.surfH[x0 * entry.bw + z1], v11 = entry.surfH[x1 * entry.bw + z1];
            // Any NaN among the 4 (unset column) → can't interpolate cleanly; fall back to nearest valid corner.
            if (float.IsNaN(v00) || float.IsNaN(v10) || float.IsNaN(v01) || float.IsNaN(v11))
            {
                float nn = !float.IsNaN(v00) ? v00 : !float.IsNaN(v10) ? v10 : !float.IsNaN(v01) ? v01 : v11;
                if (float.IsNaN(nn)) return false;
                sh = nn;
                return true;
            }
            sh = Mathf.Lerp(Mathf.Lerp(v00, v10, tx), Mathf.Lerp(v01, v11, tx), tz);
            return true;
        }

        // Surface probe shared by the veg conform gate AND the debug viz, so they can never disagree.
        // Returns false if the centre column is unknown (surfH miss). Otherwise fills sh (bilinear surface Y),
        // normal (central-difference, for tree tilt orientation), and reject. Reject fires on EITHER:
        //   (a) averaged tilt too steep (normal.y < cos maxTilt), or
        //   (b) footprint support: the ground drops away faster than maxTilt in ANY of the 4 directions under
        //       the base — this catches cliff edges the central-difference normal averages into looking flat,
        //       the "trunk dangling over a void" case.
        // 8 unit directions (axes + diagonals) for the footprint support ring.
        static readonly (float dx, float dz)[] _ringDirs =
        {
            (1,0),(-1,0),(0,1),(0,-1),
            (0.7071f,0.7071f),(0.7071f,-0.7071f),(-0.7071f,0.7071f),(-0.7071f,-0.7071f),
        };

        internal static bool TrySurfaceConform(float x, float z, float maxTiltDeg, out float sh, out Vector3 normal, out bool reject)
        {
            normal = Vector3.up; reject = false;
            if (!TrySampleSurfaceY(x, z, out sh)) return false;
            // Axis samples for the tilt-orientation normal (central difference).
            const float d = 2f;
            bool gpx = TrySampleSurfaceY(x + d, z, out float hpx), gmx = TrySampleSurfaceY(x - d, z, out float hmx);
            bool gpz = TrySampleSurfaceY(x, z + d, out float hpz), gmz = TrySampleSurfaceY(x, z - d, out float hmz);
            bool axisOk = gpx && gmx && gpz && gmz;
            if (axisOk)
                normal = new Vector3(-(hpx - hmx) / (2f * d), 1f, -(hpz - hmz) / (2f * d)).normalized;

            float cosT = Mathf.Cos(maxTiltDeg * Mathf.Deg2Rad);
            float tanT = Mathf.Tan(maxTiltDeg * Mathf.Deg2Rad);

            // Footprint support: sample an 8-direction ring at the base radius. The ground must not fall away
            // faster than maxTilt in ANY direction — this catches thin/diagonal ridges the 4-axis normal misses.
            float r = _vegSupportRadiusEff;
            int valid = 0; float maxDrop = 0f;
            foreach (var (ux, uz) in _ringDirs)
                if (TrySampleSurfaceY(x + ux * r, z + uz * r, out float hr))
                { valid++; maxDrop = Mathf.Max(maxDrop, sh - hr); }

            bool tiltBad = axisOk && normal.y < cosT;
            // Need a quorum of valid ring samples before trusting the support verdict (avoid over-rejecting at
            // uncarved zone borders where most samples miss).
            bool supportBad = valid >= 5 && maxDrop > r * tanT;
            reject = tiltBad || supportBad;
            return true;
        }

        // ── BakeSdfSetup ─────────────────────────────────────────────────────────
        static void BakeSdfSetup(
            int ox, int oz, int overlap, float s, int extLo, int bh, int bw, int cw4,
            WorldGenerator? wg, List<(Vector2 pos, float extR)> nearbyLocs,
            Voxheim.Core.HeightGrid? heightGrid = null)
        {
            var pipeline = _pipeline;
            int pLen     = pipeline.Length;
            int nb2Size  = cw4 * cw4;

            // Ensure bkModeParams sized [pipelineIdx][paramIdx][cellIdx]
            if (_cb.bkModeParams == null || _cb.bkModeParams.Length < pLen)
                _cb.bkModeParams = new float[pLen][][];
            for (int mi = 0; mi < pLen; mi++)
            {
                int nParams = pipeline[mi].ParamCount;
                if (_cb.bkModeParams[mi] == null || _cb.bkModeParams[mi].Length < nParams)
                    _cb.bkModeParams[mi] = new float[nParams][];
                for (int pi2 = 0; pi2 < nParams; pi2++)
                    if (_cb.bkModeParams[mi][pi2] == null || _cb.bkModeParams[mi][pi2].Length < nb2Size)
                        _cb.bkModeParams[mi][pi2] = new float[nb2Size];
            }

            // Ensure bkModeAux sized
            if (_cb.bkModeAux == null || _cb.bkModeAux.Length < pLen)
                _cb.bkModeAux = new float[pLen][][];
            for (int mi = 0; mi < pLen; mi++)
                if (_cb.bkModeAux[mi] == null)
                    _cb.bkModeAux[mi] = Array.Empty<float[]>();

            // Ensure per-mode coarse baseline arrays (surface-anchored modes only)
            if (_cb.bkModeBaseline == null || _cb.bkModeBaseline.Length < pLen)
                _cb.bkModeBaseline = new float[pLen][];
            for (int mi = 0; mi < pLen; mi++)
                if (pipeline[mi].SurfaceAnchored &&
                    (_cb.bkModeBaseline[mi] == null || _cb.bkModeBaseline[mi]!.Length < nb2Size))
                    _cb.bkModeBaseline[mi] = new float[nb2Size];

            // Gradient arrays sized based on cw4+1 grid
            int mdSize = (cw4 + 1) * (cw4 + 1);
            if (_cb.bk2dTgX     == null || _cb.bk2dTgX.Length     < mdSize) _cb.bk2dTgX     = new float[mdSize];
            if (_cb.bk2dTgZ     == null || _cb.bk2dTgZ.Length     < mdSize) _cb.bk2dTgZ     = new float[mdSize];
            if (_cb.bk2dBlurH   == null || _cb.bk2dBlurH.Length   < mdSize) _cb.bk2dBlurH   = new float[mdSize];
            if (_cb.bk2dGradMag == null || _cb.bk2dGradMag.Length < mdSize) _cb.bk2dGradMag = new float[mdSize];

            // Floor depth/fade grids
            if (_cb.bk2dFlD     == null || _cb.bk2dFlD.Length     < nb2Size) _cb.bk2dFlD     = new float[nb2Size];
            if (_cb.bk2dFlFade  == null || _cb.bk2dFlFade.Length  < nb2Size) _cb.bk2dFlFade  = new float[nb2Size];
            if (_cb.bk2dFlLevel == null || _cb.bk2dFlLevel.Length < nb2Size) _cb.bk2dFlLevel = new float[nb2Size];

            // Populate floor arrays from blended profiles
            for (int i = 0; i < nb2Size && _blendedProfs != null && i < _blendedProfs.Length; i++)
            {
                _cb.bk2dFlD!    [i] = _blendedProfs[i].floorDepth;
                _cb.bk2dFlFade! [i] = _blendedProfs[i].floorFade;
                _cb.bk2dFlLevel![i] = _blendedProfs[i].floorLevel;
            }

            // BakeBegin for each mode
            foreach (var mode in pipeline)
                mode.BakeBegin(ref _cb, nb2Size, bh, cw4);

            // Check if any mode requiring grad field is active
            bool anyMdActive = pipeline.Any(m => m.NeedsGradField &&
                _cb.bkModeParams != null && m.PipelineIndex >= 0 &&
                _cb.bkModeParams[m.PipelineIndex][0].Any(v => v > 0f));

            // BlurRadius: max across all grad-field modes
            float mdBlurRadius = pipeline.Where(m => m.NeedsGradField).Select(m => m.GradBlurRadius).DefaultIfEmpty(128f).Max();
            mdBlurRadius = Mathf.Clamp(mdBlurRadius, 16f, 2048f);

            if (anyMdActive && wg != null)
            {
                ComputeGradField(wg, (ox - overlap) * s, (oz - overlap) * s, cw4 + 1, mdBlurRadius, CellVox * s,
                                 _cb.bk2dTgX!, _cb.bk2dTgZ!, _cb.bk2dBlurH!, _cb.bk2dGradMag!);
                // estimate island center as peak of blurH in coarse grid
                float peakH = float.MinValue;
                _mdPeakX = 0f; _mdPeakZ = 0f;
                for (int cx4 = 0; cx4 < cw4; cx4++)
                for (int cz4 = 0; cz4 < cw4; cz4++)
                {
                    float h = _cb.bk2dBlurH![cx4 * cw4 + cz4];
                    if (h > peakH) { peakH = h; _mdPeakX = (ox - overlap + cx4 * CellVox) * s; _mdPeakZ = (oz - overlap + cz4 * CellVox) * s; }
                }
            }

            SetupMark("prep+grad");
            // Main coarse cell loop
            for (int cx4 = 0; cx4 < cw4; cx4++)
            for (int cz4 = 0; cz4 < cw4; cz4++)
            {
                int   cx4w  = Math.Min(cx4 * CellVox, bw - 1);
                int   cz4w  = Math.Min(cz4 * CellVox, bw - 1);
                int   gx4   = ox - overlap + cx4w, gz4 = oz - overlap + cz4w;
                float wx4   = gx4 * s, wz4 = gz4 * s;
                int   cellIdx = cx4 * cw4 + cz4;

                var args = new BakeCellArgs {
                    worldX = wx4, worldZ = wz4,
                    cx4 = cx4, cz4 = cz4, cellIdx = cellIdx, cw4 = cw4, bh = bh,
                    s = s, extLoS = extLo * s,
                    wg = wg!
                };

                if (_composeMode == 1) continue;   // Path B bakes per-mode inside the sequential compose below
                if (_blendMode == 1)
                    foreach (var mode in pipeline)
                        BakeColumnSdfBlend(mode, ref _cb, in args, cw4);
                else
                    foreach (var mode in pipeline)
                        mode.BakeColumn(ref _cb, in args);
            }

            // ── Path B (composeMode=1): TRUE sequential composition into a running iso-coarse SDF ──
            // For each mode in pipeline order: surface-anchored modes derive their {elevation, frame}
            // from the running field of PRIOR modes (so they conform to the built-up surface); the mode
            // bakes; its column composes into the running field; an isotropic eikonal redistances it so
            // the next mode reads a true distance field. FillPhase1 trilinearly upsamples the result.
            if (_composeMode == 1)
            {
                int cvXZ = CellVox, cvY = CellVoxY;
                int ch = (bh + cvY - 1) / cvY + 1;              // coarse-Y levels (Y cell = cvY voxels), +1 guard
                int cellCount = cw4 * cw4;
                if (_runSDF     == null || _runSDF.Length     < cellCount * ch) _runSDF     = new float[cellCount * ch];
                _runLen = cellCount * ch;
                if (_composeInH == null || _composeInH.Length < cellCount)
                { _composeInH = new float[cellCount]; _composeInGX = new float[cellCount]; _composeInGZ = new float[cellCount]; _composeInGMag = new float[cellCount]; }
                if (_composeHCell == null || _composeHCell.Length < cellCount)
                { _composeHCell = new float[cellCount]; }
                if (_composeModeFloorY == null || _composeModeFloorY.Length < cellCount) _composeModeFloorY = new float[cellCount];
                for (int c = 0; c < cellCount; c++) _composeModeFloorY[c] = NoModeFloor;   // reset per zone; modes record their per-cell floor during the aux passes
                _composeInHValid = false;   // set per mode once _composeInH holds that mode's incoming surface
                float scale2  = _scale ?? 1f;
                float extLoS2 = extLo * s;
                float xzStep  = cvXZ * s;                        // XZ world spacing
                float yStep   = cvY  * s;                        // Y world spacing (aniso-aware eikonal below)

                SetupMark("cells");
                // (1) init the running field = groundworked base column per cell; cache hCell/floorY.
                for (int cx4 = 0; cx4 < cw4; cx4++)
                for (int cz4 = 0; cz4 < cw4; cz4++)
                {
                    int cell = cx4 * cw4 + cz4, cbaseC = cell * ch;
                    int cxw = CellVoxel(cx4, cvXZ, bw), czw = CellVoxel(cz4, cvXZ, bw);
                    float wx = (ox - overlap + cxw) * s, wz = (oz - overlap + czw) * s;
                    float hCell = heightGrid != null ? heightGrid[cxw - overlap, czw - overlap] * s
                                : (wg != null ? GroundHeight(wx, wz, wg) : 0f);
                    _composeHCell![cell]  = hCell;
                    InitRunColumn(_runSDF!, cbaseC, ch, extLoS2, yStep, hCell);
                }

                // Eikonal redistance is only needed if a mode in THIS zone reads the running field as a distance
                // metric (surface_blobs). Non-blob zones (meadows/BF/swamp) skip it entirely — big per-zone save.
                bool needsEikonal = _eikonal;
                if (needsEikonal)
                {
                    needsEikonal = false;
                    foreach (var m in pipeline)
                        if (m.NeedsEikonal && m.PipelineIndex >= 0
                            && _cb.bkModeParams![m.PipelineIndex][0].Any(v => v > 0f)) { needsEikonal = true; break; }
                }

                // (2) per mode: [derive incoming] -> bake -> compose -> redistance.
                bool eikLazy = EikLazy, eikEnd = EikMode == 2, eikDirty = false;   // eikDirty: field changed since the last redistance
                bool firstBlobViz = true;   // only the first surface_blobs mode clears the zone overlay; later ones append
                SetupMark("runinit");
                string? prevMode = null;
                // avoidlocations: snapshot the field before a subscribed mode; after it, blend back by the location mask
                int avoidMi = -1;
                if (_avoidSnap == null || _avoidSnap.Length < cellCount * ch) _avoidSnap = new float[cellCount * ch];
                void FinishAvoid()
                {
                    if (avoidMi < 0) return;
                    var fade = _cb.bkModeParams![avoidMi][_pipeline[avoidMi].AvoidLocationsIdx];
                    for (int cx4 = 0; cx4 < cw4; cx4++)
                    for (int cz4 = 0; cz4 < cw4; cz4++)
                    {
                        int cell = cx4 * cw4 + cz4;
                        if (fade[cell] <= 0f) continue;
                        float wx = (ox - overlap + CellVoxel(cx4, cvXZ, bw)) * s, wz = (oz - overlap + CellVoxel(cz4, cvXZ, bw)) * s;
                        if (AvoidBlend(_runSDF!, cell * ch, _avoidSnap!, cell * ch, ch, AvoidFactor(nearbyLocs, wx, wz, fade[cell]))) eikDirty = true;
                    }
                    avoidMi = -1;
                    SetupMark("avoidlocations");
                }
                // pt_composedump: the running surface at the dumped column after each mode (which mode moves it)
                int dumpCell = -1; string? dumpPrev = null;
                if (Plugin._composeDumpSb != null)
                    for (int cx4 = 0; cx4 < cw4 && dumpCell < 0; cx4++)
                    for (int cz4 = 0; cz4 < cw4; cz4++)
                        if (ox - overlap + CellVoxel(cx4, cvXZ, bw) == Plugin._composeDumpVX && oz - overlap + CellVoxel(cz4, cvXZ, bw) == Plugin._composeDumpVZ)
                        { dumpCell = cx4 * cw4 + cz4; Plugin._composeDumpSb.AppendLine($"# stages cell={dumpCell} hCell={_composeHCell![dumpCell]:F3}"); break; }
                void DumpStage()
                {
                    if (dumpCell < 0 || dumpPrev == null) return;
                    int dmi = Array.FindIndex(pipeline, m => m.Name == dumpPrev);
                    float amp = dmi >= 0 ? _cb.bkModeParams![pipeline[dmi].PipelineIndex][0][dumpCell] : 0f;
                    Plugin._composeDumpSb!.AppendLine($"# stage after {dumpPrev}: surface={SurfaceElevation(_runSDF!, dumpCell * ch, ch, extLoS2, yStep):F3} amp={amp:F3}");
                    dumpPrev = null;
                }
                if (dumpCell >= 0) Plugin._composeDumpSb!.AppendLine($"# stage init: surface={SurfaceElevation(_runSDF!, dumpCell * ch, ch, extLoS2, yStep):F3}");
                bool fullResSurf = cvXZ == 1 && cvY == 1 && Math.Max(_bakeCoarseXZ, 1) == 1 && Math.Max(_bakeCoarseY, 1) == 1;
                foreach (var mode in pipeline)
                {
                    _zoneSurf.on = false;
                    if (prevMode != null) SetupMark(prevMode);
                    FinishAvoid();
                    DumpStage();
                    prevMode = mode.Name;
                    int mi = mode.PipelineIndex;
                    if (mi < 0) continue;

                    // Skip modes with NO active cell in this zone (all params zero). Otherwise EVERY mode —
                    // including the slow Lua ones — runs its full per-cell bake on every zone even where no
                    // nearby biome uses it (the "gabor/contour logs far away" bug + a big share of live cost).
                    // Biome blending is preserved: cells near a biome border get non-zero params from the
                    // neighbour profile, so the mode still runs where it actually contributes.
                    {
                        var p0a = _cb.bkModeParams?[mi]?[0];
                        bool active = false;
                        if (p0a != null) for (int pi = 0; pi < p0a.Length; pi++) if (p0a[pi] > 0f) { active = true; break; }
                        if (!active) continue;
                    }
                    dumpPrev = mode.Name;
                    if (mode.AvoidLocationsIdx >= 0 && nearbyLocs.Count > 0 && _cb.bkModeParams![mi][mode.AvoidLocationsIdx].Any(v => v > 0f))
                    { Array.Copy(_runSDF!, _avoidSnap!, cellCount * ch); avoidMi = mi; }

                    // SurfaceBlobs: SDF→SDF operator — union noise-modulated balls onto EVERY surface
                    // (floors + ceilings) via |D| − rEff, reading the running distance field in place.
                    // Needs eikonal=true for metric |D|. Skips the normal bake/compose path.
                    if (needsEikonal && eikLazy && eikDirty && (eikEnd ? mode is SurfaceBlobs : mode.NeedsEikonal))
                    { RedistanceEikonal(_runSDF!, cw4, cw4, ch, xzStep, xzStep, yStep, 2); eikDirty = false; EikCount(); SetupMark("eikonal"); }
                    if (mode is SurfaceBlobs)
                    {
                        // Discrete spheres CENTERED ON the surface → clear hemispheres. Snap a jittered
                        // 3D lattice to the surface (c = p − D·∇D), then union min(runSDF, |x−c| − r).
                        int cc = (cw4 / 2) * cw4 + (cw4 / 2);
                        float maxR = _cb.bkModeParams![mi][0][cc];           // amplitude = MAX radius / gate
                        if (maxR <= 0f) { continue; }
                        // In-zone surface samples read this carve's own field (full res only — see ZoneSurf).
                        if (fullResSurf)
                            _zoneSurf = new ZoneSurf { on = true, ox = ox, oz = oz, overlap = overlap, cw4 = cw4, ch = ch, bh = bh,
                                                       upTo = mi, s = s, extLoS = extLoS2, buf = _zoneSurf.buf };
                        long sh0 = _surfHits, sr0 = _surfReused, sc0 = _surfComputed, st0 = _surfTicks; CsProfReset();
                        long tBlob0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        float minR = _cb.bkModeParams![mi][2][cc];           // minradius (0 ⇒ fixed radius)
                        if (minR < 0f) minR = 0f; if (minR > maxR) minR = maxR;
                        // Stamp shape: oriented along the (composed) surface normal stored per blob.
                        float stretchN = _cb.bkModeParams![mi][3][cc]; if (stretchN <= 0f) stretchN = 1f;  // scale along N
                        float taper    = _cb.bkModeParams![mi][4][cc]; if (taper < 0f) taper = 0f; if (taper > 1f) taper = 1f;
                        float pnorm    = _cb.bkModeParams![mi][5][cc]; if (pnorm < 1f) pnorm = 2f;          // cross-section exponent
                        float stretchG = _cb.bkModeParams![mi][11][cc]; if (stretchG <= 0f) stretchG = 1f; // scale along G (downslope)
                        float stretchT = _cb.bkModeParams![mi][12][cc]; if (stretchT <= 0f) stretchT = 1f; // scale along T (cross-slope)
                        float taperPow = _cb.bkModeParams![mi][13][cc]; if (taperPow <= 0f) taperPow = 1f; // taper curve
                        // Distribution (Tier 2): acceptance bias on which lattice points become stamps.
                        float coverage    = _cb.bkModeParams![mi][6][cc];
                        int   bias        = Mathf.RoundToInt(_cb.bkModeParams![mi][7][cc]);
                        float biasSpacing = Mathf.Max(_cb.bkModeParams![mi][8][cc], 0.001f);
                        float biasWidth   = Mathf.Clamp(_cb.bkModeParams![mi][9][cc], 0f, 0.5f);
                        float biasPhase   = _cb.bkModeParams![mi][10][cc];
                        float slopeLo     = _cb.bkModeParams![mi][14][cc];
                        float slopeHi     = _cb.bkModeParams![mi][15][cc];
                        float altLo       = _cb.bkModeParams![mi][16][cc];
                        float altHi       = _cb.bkModeParams![mi][17][cc];
                        float clusterFreq = _cb.bkModeParams![mi][18][cc];
                        float clusterThr  = _cb.bkModeParams![mi][19][cc];
                        float aspectLo    = _cb.bkModeParams![mi][20][cc];
                        float aspectHi    = _cb.bkModeParams![mi][21][cc];
                        float curvLo      = _cb.bkModeParams![mi][22][cc];
                        float curvHi      = _cb.bkModeParams![mi][23][cc];
                        bool  carve       = _cb.bkModeParams![mi][24][cc] > 0.5f;
                        float fuse        = Mathf.Max(0f, _cb.bkModeParams![mi][25][cc]);
                        int   chainN      = Mathf.Max(0, Mathf.RoundToInt(_cb.bkModeParams![mi][26][cc]));
                        float chainStep   = _cb.bkModeParams![mi][27][cc];
                        float chainWander = _cb.bkModeParams![mi][28][cc];
                        float chainInward = Mathf.Clamp01(_cb.bkModeParams![mi][29][cc]);
                        float chainOutward = Mathf.Clamp01(_cb.bkModeParams![mi][74][cc]);   // launch along +N (out of the wall) → buttress/spout
                        float chainGravity = _cb.bkModeParams![mi][75][cc];                  // >0 = projectile parabola (accumulating downward accel)
                        float chainLaunchUp = _cb.bkModeParams![mi][76][cc];                 // initial upward velocity → lob + steep descent
                        float chainTaper = Mathf.Clamp(_cb.bkModeParams![mi][77][cc], 0.05f, 1f);  // radius mult at chain end (progress-from-root → branches inherit)
                        float canalMeander = _cb.bkModeParams![mi][78][cc];                        // routed-canal lateral snake amplitude (0 = straight)
                        float pathSource     = _cb.bkModeParams![mi][79][cc];                       // 0 = legacy/corridor, 1 = caldera loop source
                        float calderaSpacing = _cb.bkModeParams![mi][80][cc];                       // caldera site lattice spacing
                        float calderaRad     = _cb.bkModeParams![mi][81][cc];                       // caldera ring radius (max of roll)
                        float calderaRadMin  = _cb.bkModeParams![mi][82][cc];                       // caldera ring radius (min of roll; 0 = fixed)
                        float calderaWiggle  = _cb.bkModeParams![mi][83][cc];                       // caldera ring organic wobble fraction
                        float ridgeRatio  = _cb.bkModeParams![mi][30][cc];
                        float branchProb  = _cb.bkModeParams![mi][31][cc];
                        float branchAngle = _cb.bkModeParams![mi][32][cc];
                        int   branchDepth = Mathf.Max(0, Mathf.RoundToInt(_cb.bkModeParams![mi][33][cc]));
                        float flowSteer   = _cb.bkModeParams![mi][34][cc];
                        float flowFreq    = _cb.bkModeParams![mi][35][cc];
                        float hubSeek     = _cb.bkModeParams![mi][36][cc];
                        float hubSpacing  = _cb.bkModeParams![mi][37][cc];
                        float keepDepth   = _cb.bkModeParams![mi][38][cc];
                        float chainLevel  = Mathf.Clamp01(_cb.bkModeParams![mi][39][cc]);
                        bool  tile        = _cb.bkModeParams![mi][40][cc] > 0.5f && wg != null;
                        bool  chainHoriz  = _cb.bkModeParams![mi][45][cc] > 0.5f;   // launch chain horizontally (flat biomes)
                        float forestLo    = _cb.bkModeParams![mi][46][cc];          // vanilla GetForestFactor band gate
                        float forestHi    = _cb.bkModeParams![mi][47][cc];
                        float liftFrac    = _cb.bkModeParams![mi][48][cc];          // lift stamp off the surface by liftfrac·radius
                        float blobSeaAtt  = _cb.bkModeParams![mi][49][cc];          // sea-level radius attenuation (like isotropic modes)
                        float blobSeaFade = _cb.bkModeParams![mi][50][cc];
                        float blobSeaLvl  = _cb.bkModeParams![mi][51][cc];
                        bool  taperFlip   = _cb.bkModeParams![mi][52][cc] > 0.5f;   // taper the −N base (bell opens up) instead of the +N tip
                        bool  flatCap     = _cb.bkModeParams![mi][53][cc] > 0.5f;   // cylinder form: round cross-section + flat caps
                        float coastSeed   = _cb.bkModeParams![mi][54][cc];          // >0: seed only within this of the Ocean biome + aim inland
                        float chainRoute  = _cb.bkModeParams![mi][55][cc];          // >0: Voronoi-corridor route instead of hashed walk
                        float atriumRad   = _cb.bkModeParams![mi][56][cc];          // >0: carve a dome of this radius at each merge-junction atrium site
                        float atriumLift  = _cb.bkModeParams![mi][57][cc];          // dome centre lift above water floor (fraction of radius)
                        float atriumMrg   = _cb.bkModeParams![mi][58][cc];          // merge-junction cluster radius
                        float atriumNz    = _cb.bkModeParams![mi][59][cc];          // per-site radius jitter fraction
                        float breachRad   = _cb.bkModeParams![mi][60][cc];          // >0: vertical shaft radius from atrium up through surface
                        float breachStep  = _cb.bkModeParams![mi][61][cc];          // shaft stamp spacing
                        float atriumFill  = _cb.bkModeParams![mi][62][cc];          // dome height as fraction of floor→surface depth
                        float atriumMinD  = _cb.bkModeParams![mi][63][cc];          // min overburden to place an atrium
                        float atriumLumps = _cb.bkModeParams![mi][64][cc];          // satellite stamp count (noise)
                        float atriumAngFrac = _cb.bkModeParams![mi][65][cc];        // fraction of satellites that are angular
                        float atriumAngP  = _cb.bkModeParams![mi][66][cc];          // Lp exponent for angular satellites
                        bool  openTop     = _cb.bkModeParams![mi][67][cc] > 0.5f;   // >0: upward-open parabolic trough carve (gorges)
                        float openTopK    = Mathf.Max(0.5f, _cb.bkModeParams![mi][68][cc]);  // half-width at rise above the datum
                        float openTopP    = Mathf.Max(0.25f, _cb.bkModeParams![mi][69][cc]); // floor-profile exponent (2=parabola, higher=fat bell)
                        float openTopBase = _cb.bkModeParams![mi][70][cc];          // floor datum world-Y (sea level)
                        float openTopRise = Mathf.Max(1f, _cb.bkModeParams![mi][71][cc]); // height above datum where half-width = k
                        float openTopNz   = _cb.bkModeParams![mi][72][cc];          // floor-noise amplitude (m)
                        float openTopNzF  = _cb.bkModeParams![mi][73][cc];          // floor-noise frequency
                        float chainSlope  = _cb.bkModeParams![mi][41][cc];
                        float biomeMajority = _cb.bkModeParams![mi][42][cc];
                        float skyOpen     = _cb.bkModeParams![mi][43][cc];
                        float concaveRatio = _cb.bkModeParams![mi][44][cc];
                        // Peak (un-blended) radius across all biomes that use this mode → the CONSTANT radius to use when
                        // biomemajority gates in (so the tube doesn't shrink with the biome blend near the edge).
                        float peakMaxR = maxR, peakMinR = minR;
                        foreach (var kv in _biomeParams)
                        {
                            var bp = kv.Value;
                            if (bp != null && mi < bp.Length && bp[mi] != null && bp[mi].Length > 2)
                            { if (bp[mi][0] > peakMaxR) peakMaxR = bp[mi][0]; if (bp[mi][2] > peakMinR) peakMinR = bp[mi][2]; }
                        }
                        // PATH-SOURCE modes (caldera): the SHAPE params (stretchN=height, taper, pnorm, stretchT/G,
                        // taperPow) are read ONCE at the zone-centre cell and are biome-BLENDED. The ring crosses many
                        // zones, each sampling a different blended value → teeth size VARIES PER ZONE and none reach
                        // full height (coastFade/edge zones dilute toward the stretchN=1 default). Take the unblended
                        // PEAK across biomes that run the mode so every zone stamps identical full-size teeth.
                        if (pathSource >= 0.5f)
                        {
                            foreach (var kv in _biomeParams)
                            {
                                var P = kv.Value; if (P == null || mi >= P.Length || P[mi] == null) continue; var q = P[mi];
                                if (q.Length < 14 || q[0] <= 0f) continue;                     // biome doesn't run this mode
                                if (q[3]  > stretchN) stretchN = q[3];
                                if (q[4]  > taper)    taper    = q[4];
                                if (q[5]  > pnorm)    pnorm    = q[5];
                                if (q[11] > stretchG) stretchG = q[11];
                                if (q[12] > stretchT) stretchT = q[12];
                                if (q[13] > taperPow) taperPow = q[13];
                            }
                        }
                        float freq = _cb.bkModeParams![mi][1][cc];
                        float L = freq > 1e-4f ? 1f / freq : 20f;              // lattice spacing (world units)
                        // Stamp reach grows with the largest axis stretch; sets the no-merge spacing.
                        float reach = maxR * Mathf.Max(1f, Mathf.Max(stretchN, Mathf.Max(stretchG, stretchT)));
                        if (openTop) reach = Mathf.Max(reach, openTopK);   // trough half-width can exceed the ellipsoid reach
                        // (3) Enforce L >= 2*reach only for HARD ADD, so discrete bumps don't merge into mush.
                        // Carve (tunnels) or fused add (continuous spines/coral) WANT merging → frequency sets
                        // density directly. Merge-intent decouples seed spacing from stamp size.
                        if (!carve && fuse <= 0f) L = Mathf.Max(L, 2f * reach);
                        // Total reach includes the chain walk, so seeds near a border whose chain enters this
                        // zone are still enumerated (lattice padding only; chains still truncate across zones).
                        float totalReach = reach + chainN * Mathf.Abs(chainStep);
                        float ox0 = (ox - overlap), oz0 = (oz - overlap);

                        // trilinear sample of the running field at a world position
                        float SampleD(float wx, float wy, float wz)
                        {
                            float gx = (wx / s - ox0) / cvXZ, gz = (wz / s - oz0) / cvXZ, gy = (wy - extLoS2) / yStep;
                            gx = Mathf.Clamp(gx, 0f, cw4 - 1.001f); gz = Mathf.Clamp(gz, 0f, cw4 - 1.001f); gy = Mathf.Clamp(gy, 0f, ch - 1.001f);
                            int x0 = (int)gx, z0 = (int)gz, y0 = (int)gy; float fx = gx - x0, fz = gz - z0, fy = gy - y0;
                            int x1 = x0 + 1, z1 = z0 + 1, y1 = y0 + 1;
                            float V(int x, int z, int y) => _runSDF![(x * cw4 + z) * ch + y];
                            float c00 = V(x0,z0,y0) + (V(x0,z0,y1)-V(x0,z0,y0))*fy, c01 = V(x0,z1,y0) + (V(x0,z1,y1)-V(x0,z1,y0))*fy;
                            float c10 = V(x1,z0,y0) + (V(x1,z0,y1)-V(x1,z0,y0))*fy, c11 = V(x1,z1,y0) + (V(x1,z1,y1)-V(x1,z1,y0))*fy;
                            float c0 = c00 + (c01-c00)*fz, c1 = c10 + (c11-c10)*fz;
                            return c0 + (c1-c0)*fx;
                        }
                        // deterministic hash jitter in [0,1)
                        float Hash(int a, int b, int c2) { float n = Mathf.Sin(a*127.1f + b*311.7f + c2*74.7f) * 43758.5453f; return n - Mathf.Floor(n); }
                        // GLOBAL composed surface (base ground + formation relief, from the shared noise) — a pure
                        // function of x,z, identical in every zone. Snapping the seed/walk to this (tile mode) makes
                        // the whole chain a pure global function → every zone regenerates it identically and carves
                        // its slice → full-length cross-zone tunnels, following the REAL surface (no vanilla bias).
                        float GH(float wx, float wz) => ComposedSurfaceHeight(wx, wz, wg, mi);

                        // (1) In-field test: is a world point (plus the gradient stencil ±h) fully inside
                        // the input field this zone actually covers? SampleD clamps out-of-range reads,
                        // which would snap the SAME lattice point to DIFFERENT places in adjacent zones →
                        // seams. Instead we skip a point whose stencil isn't covered here; the neighbour
                        // zone that DOES cover it snaps it identically (shared overlap region agrees), so
                        // any sphere reaching this zone is placed with a matching center. Requires the
                        // blob reach (rad) to sit within the running field's overlap margin.
                        bool InField(float wx, float wy, float wz)
                        {
                            float gx = (wx / s - ox0) / cvXZ, gz = (wz / s - oz0) / cvXZ, gy = (wy - extLoS2) / yStep;
                            return gx >= 0f && gx <= cw4 - 1.001f && gz >= 0f && gz <= cw4 - 1.001f && gy >= 0f && gy <= ch - 1.001f;
                        }

                        // world extent of the running field
                        float wxLo = ox0 * s, wxHi = (ox0 + bw) * s, wzLo = oz0 * s, wzHi = (oz0 + bw) * s;
                        float wyLo = extLoS2, wyHi = extLoS2 + (ch - 1) * yStep;
                        // (2) Pad the lattice range by the blob reach so a sphere straddling this zone's
                        // boundary is enumerated (and drawn) by every zone it touches — its center may sit
                        // outside the owned region but within reach. Points beyond coverage get InField-skipped.
                        // latPad spans the FULL chain reach so every zone a chain passes through enumerates
                        // the (global, deterministic) seed and regenerates the identical walk → chains TILE
                        // seam-free across zones. Cost grows with chain length (more seeds enumerated per zone).
                        int latPad = Mathf.CeilToInt(totalReach / L) + 1;
                        int li0 = Mathf.FloorToInt(wxLo/L)-latPad, li1 = Mathf.FloorToInt(wxHi/L)+latPad;
                        int lj0 = Mathf.FloorToInt(wzLo/L)-latPad, lj1 = Mathf.FloorToInt(wzHi/L)+latPad;
                        int lk0 = Mathf.FloorToInt(wyLo/L)-latPad, lk1 = Mathf.FloorToInt(wyHi/L)+latPad;

                        // precompute surface-snapped centers (+ per-blob radius, rolled from the GLOBAL lattice
                        // index so a blob straddling a zone border gets the same radius in both zones — no seam).
                        var centers = new List<Vector3>(256);
                        var radii   = new List<float>(256);
                        var normals = new List<Vector3>(256);   // N: composed-surface normal (stamp axis)
                        var tangG   = new List<Vector3>(256);   // G: downslope tangent
                        var tangT   = new List<Vector3>(256);   // T = N×G: cross-slope tangent
                        var shaftStamps = new List<(Vector3 c, float r)>();   // breach shafts: carved HARD (fuse=0) in a separate pass so the mode's smooth-fuse doesn't shrink the thin column into a cork
                        // connector tubes: atrium → its canal neighbours, carved in-buffer so a dome is never a sealed
                        // bubble (pocket-removal cork fix). Same hard pass as shafts.
                        var connectorStamps = new List<(Vector3 c, float r)>();
                        // atrium dome+satellite stamps: carved in their OWN pass with their OWN ellipsoid shape (per-stamp
                        // stretch + horizontal axis), DECOUPLED from the canal tube shape they'd otherwise share via the mode stretch
                        var atriumStamps = new List<(Vector3 c, float r, float sN, float sG, float sT, float gx, float gz, float p)>();
                        float h = 1.5f;   // gradient sample step
                        float curvMin = 9999f, curvMax = -9999f, curvSum = 0f; int curvCnt = 0;   // curvature-range diag
                        var work = new List<(Vector3 pos, Vector3 dir, int left, int depth, int seg)>(64);   // chain-branch worklist (reused)
                        int branchEvents = 0;   // diag: how many times a chain forked
                        float maxChainReach = 0f;   // diag: farthest any stamp gets from its seed (proves chain length)
                        // Debug overlay (Tier viz). Only the live/main-thread path captures (not parallel bake), and
                        // only seeds OWNED by this zone draw — so a chain tiled into N zones is drawn once, by its
                        // owner. TODO: multi SurfaceBlobs modes/zone will clobber (BeginZone clears); fine for 1 mode.
                        bool viz = Plugin._debugViz && !_parallelBakeActive                                   // per-mode isolation: if vizMode is set, ONLY that mode draws
                                   && (string.IsNullOrEmpty(Plugin._vizMode) || mode.Name == Plugin._vizMode);
                        if (viz) { if (firstBlobViz) DebugViz.BeginZone(ox, oz); else DebugViz.SetZone(ox, oz); firstBlobViz = false; }
                        int ownW = bw - 2 * overlap;
                        float ownXLo = ox * s, ownXHi = (ox + ownW) * s, ownZLo = oz * s, ownZHi = (oz + ownW) * s;
                        var colSeed = new Color(0.7f, 0.2f, 1f);   // purple = accepted seed (drawn along the surface normal)
                        var colPath = new Color(1f, 0.15f, 0.1f);  // red = tunnel chain
                        var colCand = new Color(0.45f, 0.45f, 0.45f); // grey = near-surface lattice candidate (rejected by a gate if no purple on it)
                        // PATH-SOURCE modes (pathsource≥0.5, e.g. caldera_rim) stamp ONLY along their path — skip the
                        // default lattice SCATTER entirely, else coverage=1 carves blobs across the whole biome (the
                        // "purple ticks everywhere, no ring" bug). The guard on the outer loop makes it run zero iterations.
                        SetupMark(mode.Name + ":params");   // sub-span of this mode (contiguous: the parts sum to the mode's time)
                        // Tile seeds: XZ + surface snap.
                        void SeedXZ(int a, int b, out float sx, out float sz) { sx = (a + Hash(a, b, 0)) * L; sz = (b + Hash(b+7, a-3, 0)) * L; }
                        void SeedSurface(float sx, float sz, out float g, out float gx, out float gz)
                        {
                            g  = ComposedSurfaceSample(sx, sz, wg, mi);
                            gx = (ComposedSurfaceSample(sx+h,sz,wg,mi) - ComposedSurfaceSample(sx-h,sz,wg,mi)) / (2f*h);
                            gz = (ComposedSurfaceSample(sx,sz+h,wg,mi) - ComposedSurfaceSample(sx,sz-h,wg,mi)) / (2f*h);
                        }
                        for (int li = li0; li <= li1 && pathSource < 0.5f; li++)
                        for (int lj = lj0; lj <= lj1; lj++)
                        for (int lk = lk0; lk <= lk1; lk++)
                        {
                            float px, pz;
                            if (tile) SeedXZ(li, lj, out px, out pz);
                            else { px = (li + Hash(li, lj, lk)) * L; pz = (lj + Hash(lj+7, li-3, lk)) * L; }
                            float py = (lk + Hash(lk+13, li+5, lj-2)) * L;
                            float nx, ny, nz; Vector3 ctr;
                            if (tile)
                            {
                                // GLOBAL surface snap → every zone computes the SAME seed (= cross-zone propagation).
                                // 2D lattice (one per li,lj, elevation-independent) snapped to the global composed surface;
                                // N from its gradient. Accuracy is VERIFIED via the occlusion overlay (purple must poke
                                // out of the terrain). ComposedSurfaceHeight returns the OUTER surface, so no openAbove needed.
                                if (lk != lk0) continue;
                                SeedSurface(px, pz, out float ghc, out float ggx, out float ggz);
                                nx = -ggx; ny = 1f; nz = -ggz;
                                float nl = Mathf.Sqrt(nx*nx+ny*ny+nz*nz); if (nl < 1e-4f) continue; nx/=nl; ny/=nl; nz/=nl;
                                ctr = new Vector3(px, ghc, pz);
                            }
                            else
                            {
                                // Reliable per-zone field snap (reference): read the ACTUAL composed field, keep points
                                // near a surface, snap c = p − D·∇D. Accurate but zone-local (can't tile).
                                if (!InField(px-h, py-h, pz-h) || !InField(px+h, py+h, pz+h)) continue;
                                float Dp = SampleD(px, py, pz);
                                if (Mathf.Abs(Dp) > L) continue;                   // lattice point not near a surface
                                nx = SampleD(px+h,py,pz) - SampleD(px-h,py,pz);
                                ny = SampleD(px,py+h,pz) - SampleD(px,py-h,pz);
                                nz = SampleD(px,py,pz+h) - SampleD(px,py,pz-h);
                                float nl = Mathf.Sqrt(nx*nx+ny*ny+nz*nz); if (nl < 1e-4f) continue; nx/=nl; ny/=nl; nz/=nl;
                                ctr = new Vector3(px - Dp*nx, py - Dp*ny, pz - Dp*nz);     // snap to surface
                            }
                            // LATTICE VIZ: every near-surface candidate (passed |Dp|<L) gets a small grey tick, drawn
                            // BEFORE the gates. Accepted seeds later draw a purple normal on top → lone grey = a lattice
                            // point rejected by a gate (sky-open/slope/coverage/etc.); shows the seeding field + culling.
                            bool capCand = viz && ctr.x >= ownXLo && ctr.x < ownXHi && ctr.z >= ownZLo && ctr.z < ownZHi;
                            if (capCand) DebugViz.Line(new[] { ctr - new Vector3(0f, 1.5f, 0f), ctr + new Vector3(0f, 1.5f, 0f) }, colCand, 0.3f);
                            // OUTER-surface only: reject internal surfaces (overhang undersides, formation pockets,
                            // tube walls) whose normals point every which way. If going straight UP from the seed hits
                            // solid within 40m, it's enclosed → skip. Keeps seeds on the open mountainside (N outward,
                            // −N into the rock) so tunnels are predictable.
                            // skyopen: >0.5 = sky-exposed OUTER surfaces only; <−0.5 = strictly INTERNAL (reject
                            // anything open to sky); in between (0) = either. The internal-only case is the real
                            // "not open sky" we wanted for cave ledges without the hillside teeth.
                            if (!tile && (skyOpen > 0.5f || skyOpen < -0.5f))
                            {
                                bool openAbove = true;
                                float upTop = Mathf.Min(wyHi, ctr.y + 40f);
                                for (float uy = ctr.y + 2f; uy <= upTop; uy += 4f)
                                    if (SampleD(ctr.x, uy, ctr.z) < 0f) { openAbove = false; break; }
                                if (skyOpen > 0.5f && !openAbove) continue;   // sky-only: drop enclosed
                                if (skyOpen < -0.5f && openAbove) continue;   // internal-only: drop sky-exposed
                            }
                            // Tile seeds are 2D (one per li,lj, processed at this zone's lk0 which VARIES per zone),
                            // so any hash keyed on lk would differ between zones → the same seed gets accepted/sized
                            // differently → chains fail to tile (flat cut at the boundary). Fix all tile hashes to lk=0.
                            int hk = tile ? 0 : lk;
                            // Per-stamp biome amplitude: read at THIS stamp's cell, not the single zone-center cc,
                            // so features are full-size where the biome is present and skipped where it isn't
                            // (fixes blended-down sub-meter stamps in border zones).
                            int scx = Mathf.Clamp((int)((ctr.x/s - ox0)/cvXZ + 0.5f), 0, cw4-1);
                            int scz = Mathf.Clamp((int)((ctr.z/s - oz0)/cvXZ + 0.5f), 0, cw4-1);
                            int scell = scx*cw4 + scz;
                            float smaxR = _cb.bkModeParams![mi][0][scell];
                            if (smaxR <= 0f) continue;
                            float sminR = _cb.bkModeParams![mi][2][scell]; if (sminR < 0f) sminR = 0f; if (sminR > smaxR) sminR = smaxR;
                            // Sea-level radius attenuation (per-mode, matches the isotropic modes): shrink the stamp
                            // toward 0 as the SURFACE (ctr.y) approaches sealevel. seafade=0 → off.
                            if (blobSeaFade > 0f)
                            {
                                float seaFac = blobSeaAtt + (1f - blobSeaAtt) * Mathf.Clamp01((ctr.y - blobSeaLvl) / blobSeaFade);
                                if (seaFac < 1f) { smaxR *= seaFac; sminR *= seaFac; if (smaxR <= 0f) continue; }
                            }
                            // Biome-MAJORITY gate (global, so it tiles): only keep the seed where THIS mode's biome is the
                            // dominant one at the point, and then use the CONSTANT peak radius (no blend fade → full-size
                            // features that cut off cleanly at the biome edge instead of trailing off into neighbours).
                            if (biomeMajority > 0f && wg != null)
                            {
                                var domB = wg.GetBiome(ctr.x, ctr.z);
                                bool usesMode = _biomeParams.TryGetValue(domB, out var bpd) && mi < bpd.Length && bpd[mi] != null && bpd[mi].Length > 0 && bpd[mi][0] > 0f;
                                if (!usesMode) continue;
                                smaxR = peakMaxR; sminR = peakMinR;
                            }
                            // Surface frame {N, G, T} up front (gates below use T for the ridge detector).
                            var N = new Vector3(nx, ny, nz);
                            var gh = new Vector3(nx, 0f, nz);
                            if (gh.sqrMagnitude < 1e-6f) gh = new Vector3(1f, 0f, 0f);
                            float gdn = gh.x*nx + gh.y*ny + gh.z*nz;
                            var G = new Vector3(gh.x - gdn*nx, gh.y - gdn*ny, gh.z - gdn*nz);
                            float gl = G.magnitude;
                            if (gl < 1e-5f) { var f2 = new Vector3(1f,0f,0f); float d2 = f2.x*nx+f2.y*ny+f2.z*nz; G = new Vector3(f2.x-d2*nx, f2.y-d2*ny, f2.z-d2*nz); gl = G.magnitude; }
                            G /= gl;
                            var T = Vector3.Cross(N, G);

                            // Principal-curvature RIDGE detector (orientation-agnostic). Build the 2×2 tangent
                            // Hessian in the (G,T) plane at a broad scale, eigendecompose → fast curvature k1
                            // (across) and slow k2 (along). A ridge = k1 strongly > |k2|. Keep only those, and
                            // realign the frame so G runs along the slow axis (the ridgeline) → stretchg elongates
                            // the stamp down the crest. Flat/dome/valley points fail the ratio and are skipped.
                            if (ridgeRatio > 0f)
                            {
                                const float hR = 8f;
                                float d0 = SampleD(ctr.x, ctr.y, ctr.z);
                                var gp = G * hR; var tp = T * hR;
                                float Dgg = SampleD(ctr.x+gp.x, ctr.y+gp.y, ctr.z+gp.z) + SampleD(ctr.x-gp.x, ctr.y-gp.y, ctr.z-gp.z) - 2f*d0;
                                float Dtt = SampleD(ctr.x+tp.x, ctr.y+tp.y, ctr.z+tp.z) + SampleD(ctr.x-tp.x, ctr.y-tp.y, ctr.z-tp.z) - 2f*d0;
                                float Dgt = (SampleD(ctr.x+gp.x+tp.x, ctr.y+gp.y+tp.y, ctr.z+gp.z+tp.z)
                                           + SampleD(ctr.x-gp.x-tp.x, ctr.y-gp.y-tp.y, ctr.z-gp.z-tp.z)
                                           - SampleD(ctr.x+gp.x-tp.x, ctr.y+gp.y-tp.y, ctr.z+gp.z-tp.z)
                                           - SampleD(ctr.x-gp.x+tp.x, ctr.y-gp.y+tp.y, ctr.z-gp.z+tp.z)) * 0.25f;
                                float tr = Dgg + Dtt;
                                float disc = Mathf.Sqrt(Mathf.Max(0f, (Dgg - Dtt)*(Dgg - Dtt)*0.25f + Dgt*Dgt));
                                float k1 = tr*0.5f + disc, k2 = tr*0.5f - disc;    // k1 = fast/across, k2 = slow/along
                                float ratio = k1 / Mathf.Max(Mathf.Abs(k2), 0.05f);
                                if (ratio < curvMin) curvMin = ratio; if (ratio > curvMax) curvMax = ratio; curvSum += ratio; curvCnt++;
                                if (!(k1 > 0.3f && k1 >= ridgeRatio * Mathf.Abs(k2))) continue;   // not an anisotropic convex ridge
                                // eigenvector of the MAX curvature (fast/across) in the (G,T) basis:
                                float theta = 0.5f * Mathf.Atan2(2f*Dgt, Dgg - Dtt);
                                float cs = Mathf.Cos(theta), sn = Mathf.Sin(theta);
                                var fastDir = cs*G + sn*T;      // across the ridge
                                var slowDir = -sn*G + cs*T;     // along the ridge (ridgeline)
                                G = slowDir.normalized; T = fastDir.normalized;   // stretchg now elongates along the crest
                            }
                            // CONCAVE gate (inverse of ridgeratio): keep only anisotropic concave surfaces — the fast
                            // (largest-|curvature|) axis bends AWAY (into air), like a tube ceiling or dome underside.
                            // For stalactites decorating cave/tunnel undersides. Realign G along the trough (low-curv axis).
                            if (concaveRatio > 0f)
                            {
                                const float hR = 8f;
                                float d0 = SampleD(ctr.x, ctr.y, ctr.z);
                                var gp = G * hR; var tp = T * hR;
                                float Dgg = SampleD(ctr.x+gp.x, ctr.y+gp.y, ctr.z+gp.z) + SampleD(ctr.x-gp.x, ctr.y-gp.y, ctr.z-gp.z) - 2f*d0;
                                float Dtt = SampleD(ctr.x+tp.x, ctr.y+tp.y, ctr.z+tp.z) + SampleD(ctr.x-tp.x, ctr.y-tp.y, ctr.z-tp.z) - 2f*d0;
                                float Dgt = (SampleD(ctr.x+gp.x+tp.x, ctr.y+gp.y+tp.y, ctr.z+gp.z+tp.z)
                                           + SampleD(ctr.x-gp.x-tp.x, ctr.y-gp.y-tp.y, ctr.z-gp.z-tp.z)
                                           - SampleD(ctr.x+gp.x-tp.x, ctr.y+gp.y-tp.y, ctr.z+gp.z-tp.z)
                                           - SampleD(ctr.x-gp.x+tp.x, ctr.y-gp.y+tp.y, ctr.z-gp.z+tp.z)) * 0.25f;
                                float tr = Dgg + Dtt;
                                float disc = Mathf.Sqrt(Mathf.Max(0f, (Dgg - Dtt)*(Dgg - Dtt)*0.25f + Dgt*Dgt));
                                float k1 = tr*0.5f + disc, k2 = tr*0.5f - disc;    // k2 = most concave (min curvature)
                                if (!(k2 < -0.3f && -k2 >= concaveRatio * Mathf.Abs(k1))) continue;   // not an anisotropic concave underside
                                // align G along the trough (the LOW-curvature slow axis = k1's eigenvector):
                                float theta = 0.5f * Mathf.Atan2(2f*Dgt, Dgg - Dtt);
                                float cs = Mathf.Cos(theta), sn = Mathf.Sin(theta);
                                var k1Dir = cs*G + sn*T;        // along the trough (low curvature)
                                var k2Dir = -sn*G + cs*T;       // across (concave)
                                G = k1Dir.normalized; T = k2Dir.normalized;
                            }
                            // Distribution gates (Tier 2): keep the stamp only if it passes every active gate.
                            if (coverage < 1f && Hash(li+401, lj+211, hk+307) > coverage) continue;  // thin
                            if (slopeLo > 0f || slopeHi < 180f)                                       // slope/orientation (0 floor → 90 wall → 180 ceiling)
                            {
                                float slopeDeg = Mathf.Acos(Mathf.Clamp(ny, -1f, 1f)) * Mathf.Rad2Deg;
                                if (slopeDeg < slopeLo || slopeDeg > slopeHi) continue;
                            }
                            if (ctr.y < altLo || ctr.y > altHi) continue;                            // altitude band
                            Vector3 coastInland = Vector3.zero; float coastOceanD = 0f;               // inland direction + ocean distance for coast-seeded canals
                            if (coastSeed > 0f)                                                      // seed ONLY where the Ocean biome is within coastSeed (the shoreline) — deterministic ring scan
                            {
                                if (wg == null || !NearestOcean(wg, ctr.x, ctr.z, coastSeed, out coastInland, out coastOceanD)) continue;
                                if (_canalDiag < 40) { _canalDiag++; Log.LogInfo($"[PT-canal] seed ({ctr.x:F0},{ctr.z:F0}) y={ctr.y:F0} oceanD={coastOceanD:F0} inland=({coastInland.x:F2},{coastInland.z:F2})"); }
                            }
                            if (forestLo > -9000f || forestHi < 9000f)                               // native vanilla forest-density field (lower = denser trees)
                            {
                                float ff = WorldGenerator.GetForestFactor(new Vector3(ctr.x, 0f, ctr.z));
                                if (ff < forestLo || ff > forestHi) continue;
                            }
                            if (clusterFreq > 0f &&                                                   // global noise mask → patches
                                Plugin._noisePool![15].GetNoise(ctr.x * clusterFreq, ctr.z * clusterFreq, 0f) < clusterThr) continue;
                            if (aspectLo > 0f || aspectHi < 360f)                                     // aspect: compass direction the slope faces
                            {
                                float asp = Mathf.Atan2(nz, nx) * Mathf.Rad2Deg; if (asp < 0f) asp += 360f;
                                if (asp < aspectLo || asp > aspectHi) continue;
                            }
                            if (curvLo > -9000f || curvHi < 9000f)                                    // simple cross-slope curvature gate (superseded by ridgeratio when set)
                            {
                                const float hR = 8f;
                                float d0 = SampleD(ctr.x, ctr.y, ctr.z);
                                float cT = SampleD(ctr.x + hR*T.x, ctr.y + hR*T.y, ctr.z + hR*T.z)
                                         + SampleD(ctr.x - hR*T.x, ctr.y - hR*T.y, ctr.z - hR*T.z) - 2f*d0;
                                if (cT < curvLo || cT > curvHi) continue;
                            }
                            if (bias == 1)                                                            // contour: periodic elevation → rings
                            {
                                float rr = ctr.y / biasSpacing + biasPhase; rr -= Mathf.Floor(rr);
                                if (Mathf.Min(rr, 1f - rr) > biasWidth) continue;
                            }
                            else if (bias == 2)                                                       // ridge: periodic aspect → radial ribs down-slope
                            {
                                float asp = Mathf.Atan2(nz, nx) * Mathf.Rad2Deg; if (asp < 0f) asp += 360f;
                                float rr = asp / biasSpacing + biasPhase; rr -= Mathf.Floor(rr);
                                if (Mathf.Min(rr, 1f - rr) > biasWidth) continue;
                            }
                            // Network-driven: when corridorGraph is on, canals (and atriums) come from the shared
                            // CorridorNetwork stamped once per zone below — the per-seed lattice emission is skipped so
                            // we don't double-carve or scatter off-network mouth balls.
                            if (Plugin._corridorGraph && chainRoute > 0.5f) continue;
                            // uniform radius roll in [minR, maxR] from the lattice index (decorrelated hash seeds)
                            float seedR = sminR > 0f ? sminR + (smaxR - sminR) * Hash(li*2+1, lj*2+1, hk*2+1) : smaxR;
                            if (liftFrac != 0f) ctr += N * (liftFrac * seedR);   // lift the stamp off the surface by liftfrac·radius → ball sits proud
                            centers.Add(ctr);
                            normals.Add(N); tangG.Add(G); tangT.Add(T);
                            radii.Add(seedR);

                            bool capSeed = viz && ctr.x >= ownXLo && ctr.x < ownXHi && ctr.z >= ownZLo && ctr.z < ownZHi;
                            // Seed marker drawn ALONG the surface normal N (from under the surface to above it) so we can
                            // confirm the snap landed ON the composed surface and see its orientation. Generalizes to any
                            // tier: spines will use the same call with their own color at their accept site.
                            if (capSeed) DebugViz.Line(new[] { ctr - N * 2f, ctr + N * 6f }, colSeed, 0.7f);

                            // Voronoi-corridor route (chainroute>0): instead of the hashed walk, fetch the canal's
                            // routed polyline (CanalRouter over the deterministic location set, cached per seed) and
                            // emit stamps along it. Same downstream stamping + native coverage blend. Seam-free: the
                            // route is a pure function of (seed pos, global location set), identical in every zone.
                            // Routed canals are routed-ONLY: never fall back to the hashed walk (it would carve a
                            // DIFFERENT, mismatched canal). And only route with the COMPLETE location set — routing
                            // over a partial set (or caching a null from one) would be wrong for every later zone.
                            if (chainRoute > 0.5f && coastSeed > 0f && coastInland.sqrMagnitude > 1e-6f && wg != null && Plugin._locationsCached)
                            {
                                var rpoly = GetCanalRoute(ctr, coastInland, chainN * Mathf.Abs(chainStep));
                                if (rpoly != null && rpoly.Count >= 2)
                                {
                                    float tScale = 0.5f + 0.5f * Hash(li * 7 + 3, lj * 7 + 9, hk * 7 + 1);
                                    float stepLen = Mathf.Max(1f, Mathf.Abs(chainStep));
                                    var runPts = capSeed ? new List<Vector3> { rpoly[0] } : null;
                                    for (int pi = 1; pi < rpoly.Count; pi++)
                                    {
                                        Vector3 a = rpoly[pi - 1], b = rpoly[pi];
                                        float segLen = Vector3.Distance(a, b);
                                        int nst = Mathf.Max(1, Mathf.RoundToInt(segLen / stepLen));
                                        Vector3 dir = (b - a); dir.y = 0f;
                                        if (dir.sqrMagnitude < 1e-6f) dir = new Vector3(1f, 0f, 0f);
                                        dir = dir.normalized;
                                        var pG = dir;
                                        var pN = Vector3.up - Vector3.Dot(Vector3.up, pG) * pG;
                                        if (pN.sqrMagnitude < 1e-5f) pN = Vector3.Cross(pG, Vector3.right);
                                        pN = pN.normalized;
                                        var pT = Vector3.Cross(pN, pG).normalized;
                                        for (int st = 1; st <= nst; st++)
                                        {
                                            var pos = Vector3.Lerp(a, b, (float)st / nst);
                                            runPts?.Add(pos);
                                            float dr = (pos - ctr).magnitude; if (dr > maxChainReach) maxChainReach = dr;
                                            float swell = 0.5f + 0.5f * Plugin._noisePool![11].GetNoise(pos.x * 0.07f, pos.y * 0.07f, pos.z * 0.07f);
                                            float cr = (sminR + (smaxR - sminR) * Mathf.Clamp01(swell)) * tScale;
                                            // lift the stamp center UP by liftfrac·radius → with more stretchn the channel
                                            // grows taller upward while a matching lift keeps the floor from dropping deeper.
                                            var cpos = pos + pN * (liftFrac * cr);
                                            centers.Add(cpos); normals.Add(pN); tangG.Add(pG); tangT.Add(pT); radii.Add(cr);
                                        }
                                    }
                                    if (runPts != null && runPts.Count >= 2) DebugViz.Line(runPts, colPath, 0.8f);
                                }
                            }

                            // Tier 4 — chain propagation: walk child stamps from this seed. The walk is derived
                            // ONLY from the global lattice index (li,lj,lk), so every zone within totalReach of
                            // the seed regenerates the IDENTICAL chain → tunnels tile seam-free across zones.
                            // Skipped entirely when chainroute is on (routed canals are routed-only, no fallback).
                            if (chainRoute <= 0.5f && chainN > 0 && chainStep != 0f)
                            {
                                Vector3 dir0;
                                if (tile)
                                {
                                    // +N = spring OUT of the surface (chainoutward → buttress/arch that leaves the cliff and,
                                    // with chaingravity, arcs back down); −N = bore INTO the mountainside (tunnel). Both seed
                                    // from the GLOBAL composed surface above, so either tiles seam-free across zones.
                                    dir0 = (chainOutward > 0f ? N : -N).normalized;
                                }
                                else
                                {
                                    dir0 = new Vector3(Hash(li+71, lj+131, lk+191) * 2f - 1f,
                                                      (Hash(li+211, lj+17, lk+99) * 2f - 1f) * 0.35f,   // horizontal-biased
                                                       Hash(li+37, lj+223, lk+53) * 2f - 1f);
                                    if (dir0.sqrMagnitude < 1e-6f) dir0 = new Vector3(1f, 0f, 0f);
                                    dir0 = dir0.normalized;
                                    if (chainInward > 0f)                                             // aim into the mountainside (horizontal −N)
                                    {
                                        var inwardH = new Vector3(-N.x, 0f, -N.z);
                                        // On flat ground −N points straight down → its horizontal projection is ~0. For flat
                                        // biomes use a hashed horizontal azimuth instead of diving along −N.
                                        Vector3 aim;
                                        if (inwardH.sqrMagnitude > 1e-4f) aim = inwardH.normalized;
                                        else if (chainHoriz) { float a = Hash(li + 53, lj + 91, hk + 17) * 6.2831853f; aim = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)); }
                                        else aim = -N;
                                        dir0 = Vector3.Lerp(dir0, aim, chainInward);
                                        if (dir0.sqrMagnitude < 1e-6f) dir0 = aim;
                                        dir0 = dir0.normalized;
                                    }
                                    if (chainOutward > 0f)                                            // aim OUT of the wall into the cavity (+N) → buttress arm; chainlevel/slope then droop it down
                                    {
                                        dir0 = Vector3.Lerp(dir0, N, chainOutward);
                                        if (dir0.sqrMagnitude < 1e-6f) dir0 = N;
                                        dir0 = dir0.normalized;
                                    }
                                }
                                // Force a horizontal launch regardless of surface normal (flat biomes like Plains, where
                                // −N dives straight down). chainslope/chainlevel then govern any gentle descent/leveling.
                                if (chainHoriz)
                                {
                                    dir0.y = 0f;
                                    if (dir0.sqrMagnitude < 1e-6f) { float a = Hash(li + 59, lj + 83, hk + 23) * 6.2831853f; dir0 = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)); }   // hk (not lk) so tile seeds hash identically across zones
                                    dir0 = dir0.normalized;
                                }
                                // Coast-seeded canals: launch INLAND = away from the nearest ocean (deterministic ring scan,
                                // captured at the gate). Pure function of world position → identical in every zone → seam-free.
                                if (coastSeed > 0f && coastInland.sqrMagnitude > 1e-6f) dir0 = coastInland;
                                // Per-tunnel variety (hashed from the seed → constant for this chain, consistent across
                                // zones): width class (some narrow tunnels) and slope class (some shallow, some descending).
                                float tScale = 0.5f + 0.5f * Hash(li*7+3, lj*7+9, hk*7+1);               // overall width multiplier
                                float tSlope = chainSlope * (0.1f + 1.8f * Hash(li*13+2, lj*13+8, hk*13+4)); // this tunnel's descent
                                // Branching walk via a worklist (pos,dir,stepsLeft,depth,segId). Every decision is
                                // hashed from (li,lj,lk, seg, step) → the whole tree is a pure function of the seed,
                                // so it tiles across zones. Capped at maxEmit stamps / branchDepth to bound cost.
                                work.Clear();
                                // Coast-seeded canals: START the chain OUT in the ocean (seaward of the seed by the ocean
                                // distance + a buffer) so the mouth is continuous open water a ship can sail straight into.
                                Vector3 chainStart = ctr;
                                if (coastSeed > 0f && coastInland.sqrMagnitude > 1e-6f)   // start seaward in the ocean, pinned to SEA LEVEL (chainlevel holds it there)
                                    chainStart = new Vector3(ctr.x - coastInland.x * (coastOceanD + 24f), RiverWaterLevel, ctr.z - coastInland.z * (coastOceanD + 24f));
                                work.Add((chainStart, dir0, chainN, 0, 0));
                                int segCounter = 0, emitted = 0, maxEmit = chainN * 4;
                                while (work.Count > 0 && emitted < maxEmit)
                                {
                                    var sgd = work[work.Count - 1]; work.RemoveAt(work.Count - 1);
                                    var pos = sgd.pos; var dir = sgd.dir; int left = sgd.left, dep = sgd.depth, seg = sgd.seg;
                                    // projectile vertical speed. ROOT arch (dep 0) gets the upward lob; BRANCHES start at 0 so
                                    // they peel off and arc DOWN under gravity instead of re-lobbing upward into the field ceiling.
                                    float gvy = (dep == 0) ? chainLaunchUp : 0f;
                                    List<Vector3>? runPts = capSeed ? new List<Vector3> { pos } : null;
                                    for (int cs = 1; cs <= left && emitted < maxEmit; cs++)
                                    {
                                        // wander applies to BOTH (hk-keyed, so it's identical across zones → still tiles);
                                        // flow/hub/keepdepth/level are the non-tile free-walk path only.
                                        if (chainWander > 0f)
                                            dir += chainWander * new Vector3(Hash(li+seg*701 + cs*13 + 1, lj+seg*307 + cs*7 + 3,  hk+seg*509 + cs*5 + 9) * 2f - 1f,
                                                                            (Hash(li+seg*701 + cs*17 + 5, lj+seg*307 + cs*11 + 2, hk+seg*509 + cs*3 + 8) * 2f - 1f) * 0.35f,
                                                                             Hash(li+seg*701 + cs*19 + 7, lj+seg*307 + cs*23 + 4, hk+seg*509 + cs*29 + 6) * 2f - 1f);
                                        if (!tile)
                                        {
                                            if (flowSteer > 0f)                                           // steer toward a coherent flow field
                                            {
                                                float fx = pos.x*flowFreq, fy = pos.y*flowFreq, fz = pos.z*flowFreq;
                                                var flow = new Vector3(Plugin._noisePool![8].GetNoise(fx, fy, fz),
                                                                       Plugin._noisePool![9].GetNoise(fx+13.1f, fy+7.7f, fz+3.3f),
                                                                       Plugin._noisePool![10].GetNoise(fx-5.5f, fy-9.9f, fz+11.1f));
                                                if (flow.sqrMagnitude > 1e-6f) dir += flowSteer * flow.normalized;
                                            }
                                            if (hubSeek > 0f && hubSpacing > 1f)                          // steer toward the nearest deterministic hub
                                            {
                                                int hx = Mathf.FloorToInt(pos.x / hubSpacing), hz = Mathf.FloorToInt(pos.z / hubSpacing);
                                                float jx = (Hash(hx*131+5, hz*197+9, 7) - 0.5f) * hubSpacing * 0.4f;
                                                float jz = (Hash(hx*233+3, hz*97+11, 13) - 0.5f) * hubSpacing * 0.4f;
                                                float hubX = (hx + 0.5f) * hubSpacing + jx, hubZ = (hz + 0.5f) * hubSpacing + jz;
                                                var toHub = new Vector3(hubX - pos.x, 0f, hubZ - pos.z);
                                                if (toHub.sqrMagnitude > 1f) dir = Vector3.Lerp(dir, toHub.normalized, hubSeek);
                                            }
                                            if (keepDepth > 0f)   // bend back into rock if it would surface (needs the per-zone field)
                                            {
                                                var nextp = pos + dir * chainStep;
                                                float dsurf = SampleD(nextp.x, nextp.y, nextp.z);
                                                if (dsurf > -keepDepth)
                                                {
                                                    var grad = new Vector3(SampleD(pos.x+h,pos.y,pos.z) - SampleD(pos.x-h,pos.y,pos.z),
                                                                           SampleD(pos.x,pos.y+h,pos.z) - SampleD(pos.x,pos.y-h,pos.z),
                                                                           SampleD(pos.x,pos.y,pos.z+h) - SampleD(pos.x,pos.y,pos.z-h));
                                                    if (grad.sqrMagnitude > 1e-6f) { dir = Vector3.Lerp(dir, -grad.normalized, 0.8f); dir = dir.normalized; }
                                                }
                                            }
                                        }
                                        Vector3 stepVec;
                                        if (chainGravity > 0f)
                                        {
                                            // PROJECTILE (TIME-stepped): horizontal velocity is held CONSTANT (one chainStep
                                            // of horizontal travel per step) while vertical speed integrates a constant
                                            // downward accel. So horizontal reach grows linearly and drop grows quadratically
                                            // → a true parabola that keeps TRAVELLING forward as it falls (a long graceful
                                            // arch), instead of stalling vertical like an arc-length walk would. Deterministic
                                            // per step (gvy = −chainGravity·cs, heading from hashed wander) → tiles.
                                            gvy -= chainGravity;
                                            Vector3 dh = new Vector3(dir.x, 0f, dir.z);
                                            if (dh.sqrMagnitude < 1e-6f) dh = new Vector3(1f, 0f, 0f);
                                            dh = dh.normalized;
                                            stepVec = (dh + Vector3.up * gvy) * chainStep;   // horizontal = chainStep (const), vertical = gvy·chainStep (grows)
                                            dir = stepVec.sqrMagnitude > 1e-6f ? stepVec.normalized : new Vector3(0f, -1f, 0f);
                                        }
                                        else
                                        {
                                            // level-out: relax dir.y toward the target slope each step so the inward −N
                                            // launch flattens as it extends. chainslope=0 → horizontal; >0 → gentle descent.
                                            // Pure per-step → tiles. (both paths)
                                            if (chainLevel > 0f) dir.y = Mathf.Lerp(dir.y, -tSlope, chainLevel);
                                            if (dir.sqrMagnitude < 1e-6f) dir = new Vector3(1f, 0f, 0f);
                                            dir = dir.normalized;
                                            stepVec = dir * chainStep;
                                        }
                                        pos += stepVec;
                                        runPts?.Add(pos);
                                        float dr = (pos - ctr).magnitude; if (dr > maxChainReach) maxChainReach = dr;   // reach from seed
                                        // Organic width: smooth pinch/swell ALONG the tube (low-freq noise at pos) scaled by
                                        // the per-tunnel width class → coherent swells, not per-stamp noise; some tunnels narrow.
                                        float swell = 0.5f + 0.5f * Plugin._noisePool![11].GetNoise(pos.x*0.07f, pos.y*0.07f, pos.z*0.07f);
                                        float cr = (sminR + (smaxR - sminR) * Mathf.Clamp01(swell)) * tScale;
                                        if (chainTaper < 1f)   // thin the radius along the chain. prog = steps from ROOT / chainN, so a branch
                                        {                      // (left continues from the parent) inherits the parent's thinning instead of resetting.
                                            float prog = chainN > 0 ? Mathf.Clamp01((chainN - left + cs) / (float)chainN) : 0f;
                                            cr *= Mathf.Lerp(1f, chainTaper, prog);
                                        }
                                        // Orient the stamp to the PATH: G = travel direction (so stretchg elongates ALONG
                                        // the tube → smooth capsule, not beads), N = vertical-ish perp, T = cross. stretchn/
                                        // stretcht set the cross-section dims; pnorm its shape (round→square).
                                        var pG = dir;
                                        var pN = Vector3.up - Vector3.Dot(Vector3.up, pG) * pG;
                                        if (pN.sqrMagnitude < 1e-5f) pN = Vector3.Cross(pG, Vector3.right);
                                        pN = pN.normalized;
                                        var pT = Vector3.Cross(pN, pG).normalized;
                                        centers.Add(pos); normals.Add(pN); tangG.Add(pG); tangT.Add(pT); radii.Add(cr); emitted++;
                                        if (branchProb > 0f && dep < branchDepth && left - cs > 1
                                            && Hash(li+seg*131 + cs*53 + 11, lj+seg*197 + cs*29 + 7, hk+seg*233 + cs*61 + 3) < branchProb)
                                        {
                                            // hk (=0 under tile), NOT lk — tile seeds run at each zone's own lk0, so lk-keyed
                                            // branch decisions would differ per zone → forks fail to tile (seam). Mirror the chain's hk fix.
                                            var rnd = new Vector3(Hash(li+seg*51+cs, lj+seg*91+cs, hk+seg*71+cs) * 2f - 1f,
                                                                  Hash(li+seg*53+cs, lj+seg*97+cs, hk+seg*73+cs) * 2f - 1f,
                                                                  Hash(li+seg*59+cs, lj+seg*101+cs, hk+seg*79+cs) * 2f - 1f);
                                            var axis = Vector3.Cross(dir, rnd);
                                            if (axis.sqrMagnitude < 1e-6f) axis = Vector3.Cross(dir, Vector3.up);
                                            axis = axis.normalized;
                                            float sgn = Hash(li+seg*7+cs, lj+seg*11+cs, hk+seg*13+cs) < 0.5f ? -1f : 1f;
                                            var bdir = (Quaternion.AngleAxis(sgn * branchAngle, axis) * dir).normalized;
                                            if (bdir.y > 0f) { bdir.y = 0f; if (bdir.sqrMagnitude < 1e-6f) bdir = new Vector3(dir.x, 0f, dir.z); bdir = bdir.normalized; }   // branches never launch UPWARD → no climbing into the field ceiling
                                            segCounter++; branchEvents++;
                                            work.Add((pos, bdir, left - cs, dep + 1, segCounter));
                                        }
                                    }
                                    if (runPts != null && runPts.Count >= 2) DebugViz.Line(runPts, colPath, 0.8f);
                                }
                            }
                        }
                        SetupMark(mode.Name + ":lattice");   // sub-span of this mode (contiguous: the parts sum to the mode's time)

                        // CALDERA (graph-free macro path): consume the caldera IPathSource and stamp along its loops —
                        // the same follower as the canal block below, but with no corridor-graph precondition. Gated
                        // by pathsource (default 0 → skipped). Tooth shape comes from the mode's brush params downstream.
                        if (pathSource >= 0.5f && wg != null)
                        {
                            float zcx2 = 0.5f * (wxLo + wxHi), zcz2 = 0.5f * (wzLo + wzHi);
                            float zhalf2 = 0.5f * Mathf.Sqrt((wxHi - wxLo) * (wxHi - wxLo) + (wzHi - wzLo) * (wzHi - wzLo));
                            int biomeMask2 = 0;
                            if (biomeMajority > 0f)
                                foreach (var kv in _biomeParams) { var bp = kv.Value; if (bp != null && mi < bp.Length && bp[mi] != null && bp[mi].Length > 0 && bp[mi][0] > 0f) biomeMask2 |= (int)kv.Key; }
                            var caldera = new CalderaPathSource(wg, calderaSpacing, calderaRadMin, calderaRad, calderaWiggle, biomeMask2);
                            var loopScratch = new List<Vector3[]>();
                            caldera.PolylinesNear(new Vector2(zcx2, zcz2), zhalf2 + reach + Mathf.Max(calderaRad, 128f), loopScratch);
                            // DISTINCT PILLARS: space stamps ~3× the pillar radius apart so they read as separate
                            // columns around the ring, not a continuous smear. (Legibility pass — tune later.)
                            float cStep2 = Mathf.Max(8f, peakMaxR * 3f);
                            // NOTE: caldera center+ring VIZ is drawn by Plugin.DrawCalderaOverlay() (a main-thread overlay
                            // off the path source), NOT here — carve-time viz can't show for bake-SERVED zones (they never
                            // carve). This branch only stamps the pillar geometry.
                            foreach (var poly in loopScratch)
                            {
                                for (int pi = 1; pi < poly.Length; pi++)
                                {
                                    Vector3 a = poly[pi - 1], b = poly[pi];
                                    float segLen = Vector3.Distance(a, b);
                                    int nst = Mathf.Max(1, Mathf.RoundToInt(segLen / cStep2));
                                    Vector3 dir = b - a; dir.y = 0f; if (dir.sqrMagnitude < 1e-6f) dir = new Vector3(1f, 0f, 0f); dir = dir.normalized;
                                    var pG = dir;
                                    var pN = Vector3.up - Vector3.Dot(Vector3.up, pG) * pG; if (pN.sqrMagnitude < 1e-5f) pN = Vector3.Cross(pG, Vector3.right); pN = pN.normalized;
                                    var pT = Vector3.Cross(pN, pG).normalized;
                                    for (int st = 1; st <= nst; st++)
                                    {
                                        var pos = Vector3.Lerp(a, b, (float)st / nst);
                                        if (biomeMask2 != 0 && (biomeMask2 & (int)wg.GetBiome(pos.x, pos.z)) == 0) continue;
                                        float cr = peakMaxR;                                   // constant radius — no swell wobble (legibility pass)
                                        var cpos = pos + pN * (liftFrac * cr);
                                        centers.Add(cpos); normals.Add(pN); tangG.Add(pG); tangT.Add(pT); radii.Add(cr);
                                        if (cr > maxChainReach) maxChainReach = cr;
                                    }
                                }
                            }
                        }
                        SetupMark(mode.Name + ":pathsource");   // sub-span of this mode (contiguous: the parts sum to the mode's time)

                        // NETWORK-DRIVEN CANALS + ATRIUMS: the shared CorridorNetwork (coast mouths routed inland and
                        // unioned) is the single source. We stamp its canal polylines near this zone, and atriums are
                        // the network's junctions → ON the carved tunnels by construction (no connector hack).
                        if (chainRoute > 0.5f && wg != null && Plugin._locationsCached && Plugin._corridorGraph)
                        {
                            float zcx = 0.5f * (wxLo + wxHi), zcz = 0.5f * (wzLo + wzHi);
                            // half-DIAGONAL of the carved extent (zone+overlap), not half-side: a zone's farthest cell
                            // is at the corner, so a feature reaching that corner sits up to the diagonal away from the
                            // zone centre. Querying with the side radius makes corner-band atriums/canals captured by
                            // one zone but not its neighbour → a seam (half-carved cork split on the zone boundary).
                            float zhalf = 0.5f * Mathf.Sqrt((wxHi - wxLo) * (wxHi - wxLo) + (wzHi - wzLo) * (wzHi - wzLo));
                            // CANONICAL params for the network key — per-cell reads are biome-BLENDED so they vary
                            // slightly every zone; feeding those to GetNetwork changed the cache key per zone → the
                            // whole global network rebuilt every carve → stall. Use the peak (unblended, max over
                            // biomes using the mode), identical everywhere → one build, cached.
                            var net = GetModeNetwork(mi, coverage, atriumMrg, atriumRad, atriumMinD, chainN, chainStep, biomeMajority, out int biomeMask);
                            SetupMark(mode.Name + ":netget");   // sub-span of this mode (contiguous: the parts sum to the mode's time)
                            if (net != null)
                            {
                                float cStep = Mathf.Max(1f, Mathf.Abs(chainStep));
                                // CANAL TUBES: stamp along each network canal polyline near the zone (swell-noised radius).
                                var canalScratch = new List<Vector3[]>();
                                // path-source abstraction: canals consume the corridor network THROUGH IPathSource
                                // (pure pass-through here; lets the blob mode select other registered sources later).
                                IPathSource pathSrc = new CorridorPathSource(net);
                                float stampR = zhalf + reach + 128f;
                                pathSrc.PolylinesNear(new Vector2(zcx, zcz), stampR, canalScratch);
                                // Polylines come back WHOLE (a canal can run for km); only stamps within stampR of the
                                // zone can reach it. Each stamp is a pure function of its global position, so skipping
                                // the far ones changes nothing in this zone (seam-safe). Measured: 8 zones at ~15s setup.
                                long _stT0 = System.Diagnostics.Stopwatch.GetTimestamp(); int _stAll = 0, _stKept = 0;
                                float stampR2 = (stampR + 8f) * (stampR + 8f);
                                foreach (var poly in canalScratch)
                                {
                                    var runPts = viz ? new List<Vector3> { poly[0] } : null;
                                    for (int pi = 1; pi < poly.Length; pi++)
                                    {
                                        Vector3 a = poly[pi - 1], b = poly[pi];
                                        float segLen = Vector3.Distance(a, b);
                                        int nst = Mathf.Max(1, Mathf.RoundToInt(segLen / cStep));
                                        Vector3 dir = b - a; dir.y = 0f; if (dir.sqrMagnitude < 1e-6f) dir = new Vector3(1f, 0f, 0f); dir = dir.normalized;
                                        var pG = dir;
                                        var pN = Vector3.up - Vector3.Dot(Vector3.up, pG) * pG; if (pN.sqrMagnitude < 1e-5f) pN = Vector3.Cross(pG, Vector3.right); pN = pN.normalized;
                                        var pT = Vector3.Cross(pN, pG).normalized;
                                        for (int st = 1; st <= nst; st++)
                                        {
                                            var pos = Vector3.Lerp(a, b, (float)st / nst);
                                            _stAll++;
                                            { float ddx = pos.x - zcx, ddz = pos.z - zcz; if (ddx * ddx + ddz * ddz > stampR2) continue; }
                                            _stKept++;
                                            if (biomeMask != 0 && (biomeMask & (int)wg.GetBiome(pos.x, pos.z)) == 0) continue;   // canal only carves in its biome(s)
                                            runPts?.Add(pos);
                                            float swell = 0.5f + 0.5f * Plugin._noisePool![11].GetNoise(pos.x * 0.07f, pos.y * 0.07f, pos.z * 0.07f);
                                            float cr = peakMinR + (peakMaxR - peakMinR) * Mathf.Clamp01(swell);
                                            // XZ MEANDER: snake the tube centre side-to-side within its routed corridor (low-freq,
                                            // decorrelated from swell → a slow horizontal wander, not jitter). Deterministic (pure
                                            // fn of world pos; the polyline/frame are global) → seam-free. ±0.7·cr stays overlapped
                                            // with the adjacent stamp (cStep≈5m < tube Ø) so the tunnel never pinches off.
                                            float meander = canalMeander > 0f ? Plugin._noisePool![11].GetNoise(pos.x * 0.035f + 1234.5f, pos.z * 0.035f - 987.6f) : 0f;
                                            var cpos = pos + pN * (liftFrac * cr) + pT * (meander * canalMeander * cr);
                                            centers.Add(cpos); normals.Add(pN); tangG.Add(pG); tangT.Add(pT); radii.Add(cr);
                                            if (cr > maxChainReach) maxChainReach = cr;
                                        }
                                    }
                                    if (runPts != null && runPts.Count >= 2 && poly[0].x >= ownXLo && poly[0].x < ownXHi && poly[0].z >= ownZLo && poly[0].z < ownZHi)
                                        DebugViz.Line(runPts, colPath, 0.8f);
                                }

                                double _stMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _stT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                                if (_stMs > 200 && System.Threading.Interlocked.Increment(ref _slowStampLogs) <= 30)
                                    Log.LogInfo($"[PT-canalstamp] ({ox},{oz}) {mode.Name}: {canalScratch.Count} canals, {_stAll} stamp points, {_stKept} kept, {_stMs:F0}ms");

                                SetupMark(mode.Name + ":tubes");   // sub-span of this mode (contiguous: the parts sum to the mode's time)
                                // ATRIUM DOMES at network junctions — depth-scaled, noisy (central + satellites), with a
                                // breach shaft. On the network by construction, so always reachable via the canals.
                                if (atriumRad > 0f)
                                {
                                    // capture radius must cover the dome's TRUE reach: core ellipsoid major (domeR·sG,
                                    // sG up to ~1.26) + satellite spread (~1.67·domeR). Underestimating it makes corner
                                    // zones miss the atrium → a seam-aligned cork. 1.8× is a safe envelope.
                                    float atriumMaxR = atriumRad * 1.8f;
                                    var atriumScratch = new List<LocationVoronoi.Atrium>(16);
                                    net.AtriumsNear(new Vector2(zcx, zcz), zhalf + atriumMaxR, atriumScratch);
                                    foreach (var atr in atriumScratch)
                                    {
                                        var apos = atr.Pos;
                                        uint hh = (uint)((int)apos.x * 73856093) ^ (uint)((int)apos.y * 19349663); hh ^= hh >> 13; hh *= 2246822519u; hh ^= hh >> 16;
                                        float H(int kq) { uint x = hh + (uint)kq * 2654435761u; x ^= x >> 15; x *= 2246822519u; x ^= x >> 13; return x / 4294967295f; }

                                        float floorY = RiverWaterLevel;
                                        float surfH = ComposedSurfaceSample(apos.x, apos.y, wg, mi);   // COMPOSED surface as this mode sees it, not vanilla GroundHeight → dome sized to the real walkable surface + breach reaches it
                                        float depth = surfH - floorY;
                                        if (depth < Mathf.Max(atriumMinD, 1f)) continue;             // no overburden → skip
                                        float domeH = depth * Mathf.Clamp01(atriumFill <= 0f ? 0.85f : atriumFill);
                                        domeH *= 1f + (H(1) - 0.5f) * 2f * Mathf.Max(0f, atriumNz);
                                        float vertHalf = Mathf.Min(0.5f * domeH, atriumRad);        // atriumRad caps BOTH height and width
                                        float domeR = vertHalf;
                                        float centerY = floorY + vertHalf + atriumLift * domeR;
                                        // per-atrium ELLIPSOID: area-preserving horizontal aspect on a hashed axis, its OWN
                                        // stretch frame — decoupled from the canal tube shape (own pass below).
                                        float elong = 1f + H(11) * 0.6f;                            // aspect 1.0 .. 1.6
                                        float sN = 1f, sG = Mathf.Sqrt(elong), sT = 1f / Mathf.Sqrt(elong);
                                        float eang = H(10) * 6.2831853f; float gx = Mathf.Cos(eang), gz = Mathf.Sin(eang);
                                        // whole-CHAMBER angularity for a hashed fraction — the core is big enough to show
                                        // facets at coarse live res (small satellites are not), so this is what you'll actually see
                                        float coreP = H(13) < atriumAngFrac ? Mathf.Max(2.05f, atriumAngP) : 2f;
                                        atriumStamps.Add((new Vector3(apos.x, centerY, apos.y), domeR, sN, sG, sT, gx, gz, coreP));   // core
                                        if (domeR > maxChainReach) maxChainReach = domeR;
                                        RecordCarvedAtrium(new Vector3(apos.x, centerY, apos.y));
                                        // DEBUG: paint the carve volumes so a cork can be judged directly — does a stamp
                                        // cover it (carve failed) or is it a placement gap? Core ellipsoid axes = GREEN.
                                        bool atrViz = viz && apos.x >= ownXLo && apos.x < ownXHi && apos.y >= ownZLo && apos.y < ownZHi;
                                        if (atrViz)
                                        {
                                            var ac0 = new Vector3(apos.x, centerY, apos.y);
                                            var gdir = new Vector3(gx, 0f, gz); var tdir = new Vector3(-gz, 0f, gx);
                                            var gcol = new Color(0.1f, 0.9f, 0.2f);
                                            DebugViz.Line(new[] { ac0 - Vector3.up * domeR * sN, ac0 + Vector3.up * domeR * sN }, gcol, 0.6f);
                                            DebugViz.Line(new[] { ac0 - gdir * domeR * sG, ac0 + gdir * domeR * sG }, gcol, 0.6f);
                                            DebugViz.Line(new[] { ac0 - tdir * domeR * sT, ac0 + tdir * domeR * sT }, gcol, 0.6f);
                                        }

                                        int lumps = Mathf.Clamp(Mathf.RoundToInt(atriumLumps), 0, 24);
                                        for (int kl = 0; kl < lumps; kl++)
                                        {
                                            float ang = H(kl * 4 + 2) * 6.2831853f;
                                            float rho = (0.25f + 0.6f * H(kl * 4 + 3)) * domeR;
                                            float hoff = (H(kl * 4 + 4) - 0.35f) * domeH;
                                            float subr = (0.35f + 0.3f * H(kl * 4 + 5)) * domeR;
                                            var sc = new Vector3(apos.x + rho * Mathf.Cos(ang), centerY + hoff, apos.y + rho * Mathf.Sin(ang));
                                            // a cfg-tunable fraction of satellites are ANGULAR (superellipsoid) → boxy bosses/ledges; rest round
                                            float sp = H(kl * 4 + 6) < atriumAngFrac ? Mathf.Max(2.05f, atriumAngP) : 2f;
                                            atriumStamps.Add((sc, subr, sN, sG, sT, gx, gz, sp));   // satellites share the atrium's ellipsoid frame
                                            if (atrViz)   // satellite extent = CYAN tick (vertical, ±subr·sN)
                                                DebugViz.Line(new[] { sc - Vector3.up * subr * sN, sc + Vector3.up * subr * sN }, new Color(0f, 0.8f, 0.9f), 0.5f);
                                        }

                                        // CONNECTORS: short tubes from the dome out along each used canal edge, at the
                                        // canal level — guarantees the dome has an exit carved IN THIS buffer so pocket-
                                        // removal never sees it as a sealed bubble (the seam-cork fix). Deterministic
                                        // (pure fn of apos + link), carved HARD below.
                                        float connR = Mathf.Max(peakMinR, 4f);
                                        if (atr.Links != null)
                                            foreach (var lp in atr.Links)
                                            {
                                                float ldx = lp.x - apos.x, ldz = lp.y - apos.y;
                                                float ldist = Mathf.Sqrt(ldx * ldx + ldz * ldz);
                                                if (ldist < 1f) continue;
                                                float clen = Mathf.Min(ldist, 50f);           // reach far enough to exit the dome vicinity / meet the canal
                                                float inv = 1f / ldist;
                                                int nseg = Mathf.Max(1, Mathf.RoundToInt(clen / 5f));
                                                float connY = RiverWaterLevel + liftFrac * connR;   // sit at the CANAL level (tubes ride up by liftfrac·r) — not deeper than the sewer
                                                for (int sgi = 0; sgi <= nseg; sgi++)
                                                {
                                                    float t = (float)sgi / nseg * clen;
                                                    connectorStamps.Add((new Vector3(apos.x + ldx * inv * t, connY, apos.y + ldz * inv * t), connR));
                                                }
                                            }

                                        if (breachRad > 0f)
                                        {
                                            // The union samples XZ at COARSE cell resolution, so a thin shaft under-
                                            // resolves near the surface exit and leaves an uncarved plug ("cork"). Fix:
                                            // floor the radius to ≥~1 coarse cell so it's always sampled, and FLARE it
                                            // open toward the surface (funnel) so the mouth is reliably wide + clean.
                                            // Clamp the shaft radius to ≥~0.8 coarse cells: a disk that wide always
                                            // contains a sample column regardless of alignment (worst case ~0.71·cell on
                                            // the diagonal), so the center can't under-resolve into a cork — at coarse
                                            // live res OR bake res 1 (where breachRad already dominates and this is a
                                            // no-op). Keeps the shaft only as wide as sampling demands → no crater.
                                            // ≥1.3 coarse cells so a 3×3 block of sample columns (incl. the centre) is
                                            // always covered regardless of axis↔grid alignment — a narrower shaft aliases
                                            // into a carved ring + solid centre pillar (divot + cork). Width no longer
                                            // causes a floor divot now that the bottom rests ON the floor (y0 below).
                                            float surfTop = Mathf.Max(surfH, floorY);
                                            // span floor → surface, but rest the shaft's BOTTOM on the floor rather than
                                            // centring a sphere there (which carved a bowl a full radius below the floor
                                            // → the divot). Lowest stamp's underside ≈ floorY clears the dead-centre cork
                                            // without digging under the floor.
                                            float y0 = centerY, y1 = surfTop + 10f;
                                            if (viz && apos.x >= ownXLo && apos.x < ownXHi && apos.y >= ownZLo && apos.y < ownZHi)
                                                DebugViz.Line(new[] { new Vector3(apos.x, centerY, apos.y), new Vector3(apos.x, y1, apos.y) }, new Color(0.2f, 0.45f, 1f), 0.8f);
                                            int nsh = Mathf.Max(1, Mathf.RoundToInt((y1 - y0) / Mathf.Max(breachStep, 2f)));
                                            for (int sh = 0; sh <= nsh; sh++)
                                            {
                                                float yy = Mathf.Lerp(y0, y1, (float)sh / nsh);
                                                float t = Mathf.Clamp01(Mathf.InverseLerp(centerY, surfTop, yy));   // 0 at dome, 1 at surface
                                                float r = breachRad * (1f + 0.4f * t);                               // mild funnel: ~1.4× at the mouth (no crater)
                                                shaftStamps.Add((new Vector3(apos.x, yy, apos.y), r));
                                            }
                                        }
                                    }
                                }
                                SetupMark(mode.Name + ":atriums");   // sub-span of this mode (contiguous: the parts sum to the mode's time)
                            }
                        }

                        // DIAG: field Y window vs how deep/far the stamps go, + how many stamps fall OUTSIDE this
                        // zone's field (Y below floor / above top, or XZ outside) → can't be carved here.
                        float fieldYlo = extLoS2, fieldYhi = extLoS2 + (ch - 1) * yStep;
                        float minCY = 1e9f, maxCY = -1e9f; int belowField = 0, aboveField = 0, outsideXZ = 0;
                        for (int ci = 0; ci < centers.Count; ci++)
                        {
                            var c = centers[ci];
                            if (c.y < minCY) minCY = c.y; if (c.y > maxCY) maxCY = c.y;
                            if (c.y < fieldYlo) belowField++;
                            else if (c.y > fieldYhi) aboveField++;
                            if (c.x < wxLo || c.x > wxHi || c.z < wzLo || c.z > wzHi) outsideXZ++;
                        }
                        Log.LogDebug($"[PT-blobs-diag] ({ox},{oz}) fieldY=[{fieldYlo:F0},{fieldYhi:F0}] stampY=[{minCY:F0},{maxCY:F0}] centers={centers.Count} belowField={belowField} aboveField={aboveField} outsideXZ={outsideXZ}");

                        // Spatial buckets (cell = reach) so each voxel tests only stamps in its 27 neighbour
                        // buckets, not all N. Turns the union from O(voxels*centers) into O(voxels*localCenters).
                        // bsz MUST cover the largest stamp radius: atrium domes (r≫corridor maxR) would otherwise be
                        // truncated to a reach-sized CUBE because distant voxels never test the big stamp.
                        float maxStampR = 0f;
                        for (int ci = 0; ci < radii.Count; ci++) if (radii[ci] > maxStampR) maxStampR = radii[ci];
                        float stampStretch = Mathf.Max(1f, Mathf.Max(stretchN, Mathf.Max(stretchG, stretchT)));
                        float bsz = Mathf.Max(Mathf.Max(reach, maxStampR * stampStretch), 1f);
                        if (openTop) bsz = Mathf.Max(bsz, openTopK);   // ensure buckets cover the full trough half-width
                        var buckets = new Dictionary<long, List<int>>(centers.Count + 1);
                        long BKey(int bx, int by, int bz) => ((long)(bx + 100000) * 200003L + (by + 100000)) * 200003L + (bz + 100000);
                        for (int ci = 0; ci < centers.Count; ci++)
                        {
                            var cc2 = centers[ci];
                            // openTop: XZ-only bucketing (by=0) — the carve is a vertical column, so a voxel at ANY height
                            // must find its near-centreline stamp regardless of the stamp's own Y.
                            long key = BKey(Mathf.FloorToInt(cc2.x/bsz), openTop ? 0 : Mathf.FloorToInt(cc2.y/bsz), Mathf.FloorToInt(cc2.z/bsz));
                            if (!buckets.TryGetValue(key, out var lst)) { lst = new List<int>(); buckets[key] = lst; }
                            lst.Add(ci);
                        }
                        SetupMark(mode.Name + ":diag+buckets");   // sub-span of this mode (contiguous: the parts sum to the mode's time)

                        // union spheres into the running field
                        int dbgHit = 0;
                        for (int cx4 = 0; cx4 < cw4; cx4++)
                        for (int cz4 = 0; cz4 < cw4; cz4++)
                        {
                            int cell = cx4 * cw4 + cz4, cbaseC = cell * ch;
                            if (_cb.bkModeParams![mi][0][cell] <= 0f) continue;
                            int cxw = CellVoxel(cx4, cvXZ, bw), czw = CellVoxel(cz4, cvXZ, bw);
                            float wx = (ox0 + cxw) * s, wz = (oz0 + czw) * s;
                            // openTop STRICT biome confinement: never carve the gorge outside a biome whose profile uses
                            // this mode (chains tile 600m and would otherwise bleed into the mountains). Per-column, seam-free.
                            if (openTop && wg != null)
                            {
                                var gb = wg.GetBiome(wx, wz);
                                bool gorgeBiome = _biomeParams.TryGetValue(gb, out var bpg) && mi < bpg.Length && bpg[mi] != null && bpg[mi].Length > 0 && bpg[mi][0] > 0f;
                                if (!gorgeBiome) continue;
                                // Yield to protected locations: don't carve the gorge through/around a location pad (the
                                // carved ring left the pad standing as a cylindrical mound). <1 = within protection influence.
                                if (LocationFactor(wx, wz, nearbyLocs) < 1f) continue;
                            }
                            for (int cyc = 0; cyc < ch; cyc++)
                            {
                                float wy = extLoS2 + cyc * yStep;
                                float best = 1e9f;
                                int vbx = Mathf.FloorToInt(wx/bsz), vby = openTop ? 0 : Mathf.FloorToInt(wy/bsz), vbz = Mathf.FloorToInt(wz/bsz);
                                int dbyLo = openTop ? 0 : -1, dbyHi = openTop ? 0 : 1;   // openTop stamps live in the by=0 plane
                                for (int dbx = -1; dbx <= 1; dbx++)
                                for (int dby = dbyLo; dby <= dbyHi; dby++)
                                for (int dbz = -1; dbz <= 1; dbz++)
                                {
                                    if (!buckets.TryGetValue(BKey(vbx+dbx, vby+dby, vbz+dbz), out var blist)) continue;
                                    for (int bi = 0; bi < blist.Count; bi++)
                                    {
                                    int ci = blist[bi];
                                    var c = centers[ci]; var N = normals[ci]; var G = tangG[ci]; var T = tangT[ci];
                                    float rr = radii[ci];
                                    float dx = wx-c.x, dy = wy-c.y, dz = wz-c.z;
                                    // Project into the surface frame {N, G, T}, scale each axis independently,
                                    // taper the tangential radii toward the +N tip. Reduces EXACTLY to |d|-r at
                                    // defaults (all stretch=1, taper=0, p=2); eikonal re-normalizes the metric after.
                                    float dN = dx*N.x + dy*N.y + dz*N.z;
                                    float dG = dx*G.x + dy*G.y + dz*G.z;
                                    float dT = dx*T.x + dy*T.y + dz*T.z;
                                    float RN = rr*stretchN, RG = rr*stretchG, RT = rr*stretchT;
                                    if (openTop)
                                    {
                                        // Upward-OPEN, functionally-infinite parabola from a SEA-LEVEL datum (+noise), NOT the
                                        // stamp centre. The stamp only supplies the centreline XZ; floor = base + noise, walls =
                                        // base + rise·(d_h/k)^p rising from it. Carve EVERYTHING above → open to the sky; width
                                        // grows with height (no cap). d_h = horizontal distance from the centreline.
                                        float dh = Mathf.Sqrt(dG*dG + dT*dT);
                                        float baseY = openTopBase + (openTopNz != 0f
                                            ? openTopNz * Plugin._noisePool![11].GetNoise(wx * openTopNzF, 0f, wz * openTopNzF) : 0f);
                                        float floorWorldY = baseY + openTopRise * Mathf.Pow(dh / openTopK, openTopP);
                                        float oddd = floorWorldY - wy;   // <0 above the parabolic floor = inside (carve), unbounded up
                                        if (oddd < best) best = oddd;
                                        continue;   // skip the closed-ellipsoid path
                                    }
                                    float dNt = taperFlip ? -dN : dN;                          // flip → taper the −N base (bell opens up)
                                    float tn = dNt > 0f ? dNt / RN : 0f; if (tn > 1f) tn = 1f;  // 0 at un-tapered end → 1 at tapered end
                                    float shrink = taper * (taperPow == 1f ? tn : Mathf.Pow(tn, taperPow));
                                    float tf = 1f - shrink; if (tf < 0.02f) tf = 0.02f;         // tangential taper factor
                                    float uN = dN / RN, uG = dG / (RG*tf), uT = dT / (RT*tf);
                                    float radial = pnorm == 2f ? Mathf.Sqrt(uG*uG + uT*uT)
                                                 : Mathf.Pow(Mathf.Pow(Mathf.Abs(uG),pnorm) + Mathf.Pow(Mathf.Abs(uT),pnorm), 1f/pnorm);
                                    float comb;
                                    if (flatCap) comb = Mathf.Max(radial, Mathf.Abs(uN));            // cylinder: round side × flat caps
                                    else if (pnorm == 2f) comb = Mathf.Sqrt(uN*uN + uG*uG + uT*uT);  // rounded ellipsoid
                                    else comb = Mathf.Pow(Mathf.Pow(Mathf.Abs(uN),pnorm) + Mathf.Pow(Mathf.Abs(uG),pnorm) + Mathf.Pow(Mathf.Abs(uT),pnorm), 1f/pnorm);
                                    float dd = (comb - 1f) * rr;
                                    if (dd < best) best = dd;
                                    }
                                }
                                ref float r = ref _runSDF![cbaseC + cyc];
                                // Operator: add (union=min) or carve (subtract=max(r,-stamp)); fuse = smooth blend.
                                float nr = carve
                                    ? (fuse > 0f ? -Smin(-r, best, fuse) : Mathf.Max(r, -best))
                                    : (fuse > 0f ?  Smin(r, best, fuse)  : Mathf.Min(r, best));
                                if (nr != r) { r = nr; dbgHit++; }
                            }
                        }
                        SetupMark(mode.Name + ":voxels");   // sub-span of this mode (contiguous: the parts sum to the mode's time)

                        // ATRIUM DOMES — carved in their OWN pass with their OWN ellipsoid shape (per-stamp stretch
                        // sN/sG/sT on a hashed horizontal axis), DECOUPLED from the canal tube shape. Smooth-subtract
                        // with the mode fuse for an organic shell (wide feature → fuse doesn't cork it like the shaft).
                        foreach (var a in atriumStamps)
                        {
                            float aReach = a.r * Mathf.Max(a.sN, Mathf.Max(a.sG, a.sT)) * 1.5f;   // ×1.5 so angular (box-corner) stamps aren't clipped by the XZ cull
                            float aReach2 = aReach * aReach;
                            for (int cx4 = 0; cx4 < cw4; cx4++)
                            for (int cz4 = 0; cz4 < cw4; cz4++)
                            {
                                int cell = cx4 * cw4 + cz4;
                                // NO amplitude gate here: the atrium is a network feature (biome-confined at placement),
                                // not the per-cell sewer mode — gating it by the canal amplitude leaves holes and, where
                                // that amplitude disagrees across a zone boundary, a seam-aligned cork.
                                int cxw = CellVoxel(cx4, cvXZ, bw), czw = CellVoxel(cz4, cvXZ, bw);
                                float wx = (ox0 + cxw) * s, wz = (oz0 + czw) * s;
                                float ddx = wx - a.c.x, ddz = wz - a.c.z;
                                if (ddx * ddx + ddz * ddz > aReach2) continue;
                                float dG = ddx * a.gx + ddz * a.gz, dT = -ddx * a.gz + ddz * a.gx;   // horizontal ellipse axes
                                int cbaseC = cell * ch;
                                for (int cyc = 0; cyc < ch; cyc++)
                                {
                                    float wy = extLoS2 + cyc * yStep;
                                    float dN = wy - a.c.y;
                                    float uN = dN / (a.r * a.sN), uG = dG / (a.r * a.sG), uT = dT / (a.r * a.sT);
                                    float comb = a.p == 2f
                                        ? Mathf.Sqrt(uN * uN + uG * uG + uT * uT)                                                 // round ellipsoid
                                        : Mathf.Pow(Mathf.Pow(Mathf.Abs(uN), a.p) + Mathf.Pow(Mathf.Abs(uG), a.p) + Mathf.Pow(Mathf.Abs(uT), a.p), 1f / a.p);   // angular superellipsoid
                                    float dd = (comb - 1f) * a.r;
                                    ref float rf = ref _runSDF![cbaseC + cyc];
                                    // angular stamps (p>2) carve HARD so their edges survive; round stamps smooth-blend
                                    // (fuse) for an organic shell. Smooth-subtract rounds corners → angular looks round.
                                    rf = (a.p > 2f || fuse <= 0f) ? Mathf.Max(rf, -dd) : -Smin(-rf, dd, fuse);
                                }
                            }
                        }
                        SetupMark(mode.Name + ":domes");   // sub-span of this mode (contiguous: the parts sum to the mode's time)

                        // BREACH SHAFTS — carved HARD (fuse=0) as round spheres, AFTER the fused union. The mode's
                        // smooth-fuse shrinks thin carves by ~fuse at their boundary, which seals this narrow column
                        // into a cork right under the mouth; a hard subtract leaves it clean. Same coarse-XZ sampling
                        // (one column per cell) as the union, so geometry stays consistent.
                        foreach (var (sc, sr) in shaftStamps)
                        {
                            float sr2 = sr * sr;
                            for (int cx4 = 0; cx4 < cw4; cx4++)
                            for (int cz4 = 0; cz4 < cw4; cz4++)
                            {
                                int cell = cx4 * cw4 + cz4;
                                int cxw = CellVoxel(cx4, cvXZ, bw), czw = CellVoxel(cz4, cvXZ, bw);   // no amplitude gate: shaft is a network feature
                                float wx = (ox0 + cxw) * s, wz = (oz0 + czw) * s;
                                float dxz2 = (wx - sc.x) * (wx - sc.x) + (wz - sc.z) * (wz - sc.z);
                                if (dxz2 > sr2) continue;
                                int cbaseC = cell * ch;
                                for (int cyc = 0; cyc < ch; cyc++)
                                {
                                    float wy = extLoS2 + cyc * yStep;
                                    float dy = wy - sc.y;
                                    float air = sr - Mathf.Sqrt(dxz2 + dy * dy);   // >0 inside the shaft sphere
                                    if (air > 0f) { ref float rf = ref _runSDF![cbaseC + cyc]; if (air > rf) rf = air; }
                                }
                            }
                        }
                        SetupMark(mode.Name + ":shafts");   // sub-span of this mode (contiguous: the parts sum to the mode's time)

                        // CONNECTOR TUBES — same hard sphere subtract as shafts; guarantees each dome has carved exits
                        // in its own buffer so pocket-removal never seals it (the seam-cork fix).
                        foreach (var (sc, sr) in connectorStamps)
                        {
                            float sr2 = sr * sr;
                            for (int cx4 = 0; cx4 < cw4; cx4++)
                            for (int cz4 = 0; cz4 < cw4; cz4++)
                            {
                                int cell = cx4 * cw4 + cz4;
                                int cxw = CellVoxel(cx4, cvXZ, bw), czw = CellVoxel(cz4, cvXZ, bw);
                                float wx = (ox0 + cxw) * s, wz = (oz0 + czw) * s;
                                float dxz2 = (wx - sc.x) * (wx - sc.x) + (wz - sc.z) * (wz - sc.z);
                                if (dxz2 > sr2) continue;
                                int cbaseC = cell * ch;
                                for (int cyc = 0; cyc < ch; cyc++)
                                {
                                    float wy = extLoS2 + cyc * yStep;
                                    float dy = wy - sc.y;
                                    float air = sr - Mathf.Sqrt(dxz2 + dy * dy);
                                    if (air > 0f) { ref float rf = ref _runSDF![cbaseC + cyc]; if (air > rf) rf = air; }
                                }
                            }
                        }
                        SetupMark(mode.Name + ":connectors");   // sub-span of this mode (contiguous: the parts sum to the mode's time)
                        _zoneSurf.on = false;
                        {
                            double blobMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tBlob0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                            long nc = _surfComputed - sc0;
                            if (blobMs > 500.0 || System.Threading.Interlocked.Increment(ref _surfLogN) <= 20)
                                if (Verbose) Log.LogInfo($"[PT-surfnode] zone ({ox},{oz}) {mode.Name} cv={cvXZ}x{cvY} {blobMs:F0}ms: nodes computed={nc} " +
                                    $"({((_surfTicks - st0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(nc, 1)):F2}ms each) " +
                                    $"reused(in-zone)={_surfReused - sr0} cached={_surfHits - sh0} | composed {CsProfReport()}");
                        }
                        Log.LogDebug($"[PT-blobs] centers={centers.Count} L={L:F0} rad=[{minR:F1},{maxR:F1}] stretchN={stretchN:F1} carve={carve} branches={branchEvents} branchprob={branchProb:F2} flow={flowSteer:F2} hub={hubSeek:F2} maxreach={maxChainReach:F0}m ridgeratio={ridgeRatio:F1} solidVoxels={dbgHit} curv=[{curvMin:F3},{curvMax:F3}] shafts={shaftStamps.Count}");
                        if (needsEikonal && !eikLazy) { SetupMark(mode.Name); RedistanceEikonal(_runSDF!, cw4, cw4, ch, xzStep, xzStep, yStep, 2); EikCount(); SetupMark("eikonal"); }
                        else eikDirty = true;
                        continue;
                    }

                    bool anchored = mode.SurfaceAnchored;

                    // composed-surface elevation (zero-crossing of the running field) per cell: the mode's incoming
                    // surface — the anchor for surface-anchored modes and the depth reference for depth-banded ones.
                    if (anchored || mode.ReadsIncomingSurface)
                        for (int cell = 0; cell < cellCount; cell++)
                            _composeInH![cell] = SurfaceElevation(_runSDF!, cell * ch, ch, extLoS2, yStep);
                    _composeInHValid = true;
                    if (anchored)
                    {
                        // DIAGNOSTIC: how far the incoming (composed) surface departs from the bare base
                        // ground. >0 ⇒ this mode is conforming to PRIOR modes (composition working);
                        // ~0 ⇒ it's only seeing vanilla ground (wiring bug). Logged once per mode/zone.
                        {
                            float maxD = 0f;
                            for (int cell = 0; cell < cellCount; cell++)
                                maxD = Mathf.Max(maxD, Mathf.Abs(_composeInH![cell] - _composeHCell![cell]));
                            Log.LogDebug($"[PT-compose] {mode.Name}: incoming surface vs base ground maxΔ={maxD:F1}m (>0 ⇒ conforming to prior modes)");
                        }
                        // ...then the downslope frame from that elevation field (central difference).
                        for (int cx4 = 0; cx4 < cw4; cx4++)
                        for (int cz4 = 0; cz4 < cw4; cz4++)
                        {
                            int cell = cx4 * cw4 + cz4;
                            int xm = ((cx4 > 0 ? cx4 - 1 : cx4) * cw4 + cz4), xp = ((cx4 < cw4 - 1 ? cx4 + 1 : cx4) * cw4 + cz4);
                            int zm = (cx4 * cw4 + (cz4 > 0 ? cz4 - 1 : cz4)), zp = (cx4 * cw4 + (cz4 < cw4 - 1 ? cz4 + 1 : cz4));
                            float gx = (_composeInH![xp] - _composeInH![xm]) / (2f * xzStep);
                            float gz = (_composeInH![zp] - _composeInH![zm]) / (2f * xzStep);
                            float mag = Mathf.Sqrt(gx * gx + gz * gz), inv = 1f / (mag + 1e-4f);
                            _composeInGX![cell] = gx * inv; _composeInGZ![cell] = gz * inv; _composeInGMag![cell] = mag;
                        }
                        _composeIncoming = true;
                    }
                    SetupMark(anchored ? "anchor" : mode.Name);

                    // bake this mode (respecting blendMode) with incoming inputs active for anchored modes
                    for (int cx4 = 0; cx4 < cw4; cx4++)
                    for (int cz4 = 0; cz4 < cw4; cz4++)
                    {
                        int cxw = CellVoxel(cx4, cvXZ, bw), czw = CellVoxel(cz4, cvXZ, bw);
                        var bargs = new BakeCellArgs {
                            worldX = (ox - overlap + cxw) * s, worldZ = (oz - overlap + czw) * s,
                            cx4 = cx4, cz4 = cz4, cellIdx = cx4 * cw4 + cz4, cw4 = cw4, bh = bh,
                            s = s, extLoS = extLoS2, wg = wg!
                        };
                        if (_blendMode == 1) BakeColumnSdfBlend(mode, ref _cb, in bargs, cw4);
                        else                 mode.BakeColumn(ref _cb, in bargs);
                    }
                    _composeIncoming = false;
                    SetupMark(mode.Name);

                    // compose this mode's coarse-sampled column into the running field
                    var aux = _cb.bkModeAux![mi][0];
                    string blend = mode.Blend;
                    float k = mode.BlendK * scale2;
                    // Anti-alias the coarse-Y compose: instead of POINT-sampling the mode's full-Y output every cvY
                    // levels (which undersamples near-Nyquist periodic relief like the strata floors → terraces),
                    // BOX-AVERAGE over a ±halfWin window. PER-PROFILE (composeSmoothY): 0 = pure point-sample (the
                    // ORIGINAL behaviour — e.g. mountains keep crisp spines), >0 = low-pass (plains strata). Read per
                    // cell from the blended profile so one biome's smoothing can NEVER bleed into another's.
                    for (int cell = 0; cell < cellCount; cell++)
                    {
                        if (_cb.bkModeParams![mi][0][cell] <= 0f) continue;   // mode inactive here
                        int halfWin = (_blendedProfs != null && cell < _blendedProfs.Length) ? Mathf.RoundToInt(_blendedProfs[cell].composeSmoothY) : 0;
                        ComposeCellColumn(blend, k, aux, cell * bh, _runSDF!, cell * ch, ch, cvY, bh, extLoS2, yStep, _composeHCell![cell], halfWin, scale2);
                    }

                    // redistance so the next mode reads a true distance field — only when enabled
                    // (current modes read zero-crossing elevation/normal, which don't need |grad|=1;
                    // this per-mode pass is what makes fine coarseXZ explode, so it's off by default).
                    SetupMark("compose");
                    if (needsEikonal && !eikLazy) { RedistanceEikonal(_runSDF!, cw4, cw4, ch, xzStep, xzStep, yStep, 2); EikCount(); SetupMark("eikonal"); }
                    else eikDirty = true;
                    prevMode = null;
                }
                if (prevMode != null) SetupMark(prevMode);
                FinishAvoid();
                DumpStage();
                if (needsEikonal && eikLazy && eikDirty)   // one final pass: the output field is a true distance (terracing fix)
                { RedistanceEikonal(_runSDF!, cw4, cw4, ch, xzStep, xzStep, yStep, 2); EikCount(); SetupMark("eikonal"); }
            }
            SetupMark("tail");
        }

        // ── Carve geometry + surface-stage one-liners, shared by FillPhase1/setup and the composed surface ──
        // Coarse cells across a zone of bw voxels, +1 far-side guard cell (see cw4Early).
        internal static int CarveCellCount(int bw) => (bw + CellVox - 1) / CellVox + 1;
        // Voxel offset (from ox−overlap) of coarse cell c, clamped to the zone's last voxel.
        internal static int CellVoxel(int c, int cellVox, int bw) => Math.Min(c * cellVox, bw - 1);
        // Running field init: the base column (y − hCell) over ch coarse-Y levels.
        internal static void InitRunColumn(float[] run, int cbase, int ch, float extLoS, float yStep, float hCell)
        { for (int cyc = 0; cyc < ch; cyc++) run[cbase + cyc] = (extLoS + cyc * yStep) - hCell; }
        // Where carving re-solidifies: the HIGHER of the surface-relative floor and the absolute floorLevel.
        internal static float ProfileFloorY(float effectiveH, float floorDepth, float floorLevel) => Mathf.Max(effectiveH - floorDepth, floorLevel);
        // Full-res surface shift: move the column so its base surface lands at the exact per-column height.
        internal static float SurfaceCorr(float hCellInterp, float effectiveH) => Plugin._surfaceFullRes ? hCellInterp - effectiveH : 0f;

        // ONE final per-voxel stage: crossfade the composed field back toward the base by the profile floor fade,
        // the river dome and the location factor. Shared by the carve and the composed surface.
        internal static float EffectiveH(float h0, float wx, float wz, WorldGenerator wg)
            => h0;   // heightmap modes are already in h0 (composed into GetBiomeHeight — CanvasInjection)

        // The surface of one column of the running field (full-res Y, run[rbase + cy]): the carve's per-voxel tail —
        // surface correction, per-mode floor, profile floor fade, river protection — then the topmost crossing.
        // Shared by the composed surface and the full-res carve's in-zone surface lookup (ZoneSurf).
        internal static float ColumnSurface(float[] run, int rbase, float[] buf, int bh, float extLoS, float s,
            float wx, float wz, WorldGenerator wg, float hCell, float effH, CaveProfile prof, float modeFloorY)
        {
            float floorY = ProfileFloorY(effH, prof.floorDepth, prof.floorLevel);
            RiverColumn(wx, wz, wg, out float rs, out float rdt);
            for (int cy = 0; cy < bh; cy++)
            {
                float worldY = extLoS + cy * s, baseSDF = worldY - effH;
                float combined = ModeFloorClamp(run[rbase + cy] + SurfaceCorr(hCell, effH), worldY, modeFloorY);
                buf[cy] = FinalVoxel(baseSDF, combined, worldY, floorY, prof.floorFade, rs, rdt, 1f);
            }
            return SurfaceElevation(buf, 0, bh, extLoS, s);
        }

        // Per-mode floor: intersect the carve with the half-space above the (column-interpolated) floor Y.
        internal static float ModeFloorClamp(float combined, float worldY, float modeFloorY)
            => modeFloorY > -1e8f ? Math.Min(combined, worldY - modeFloorY) : combined;

        internal static float FinalVoxel(float baseSDF, float combined, float worldY, float floorY, float profFlFade,
            float riverSuppress, float riverDomeTop, float locFacV)
        {
            float _fade = profFlFade > 0f ? Mathf.Clamp01((worldY - floorY) / profFlFade) : 1f;
            float riverFac = 1f - riverSuppress * DomeBandFactor(worldY, riverDomeTop, Plugin._riverBandFade);   // per-voxel river dome vault
            return baseSDF + (combined - baseSDF) * locFacV * riverFac * _fade;
        }

        // ONE compose step: fold a mode's column (aux, full-res Y at cbaseF) into the running coarse field column
        // (run at cbaseC, ch coarse-Y levels) with the mode's blend op. The carve calls this per cell; the composed
        // surface calls it for the one cell its point lies in.
        internal static void ComposeCellColumn(string blend, float k, float[] aux, int cbaseF, float[] run, int cbaseC,
            int ch, int cvY, int bh, float extLoS2, float yStep, float hCell, int halfWin, float scale2)
        {
                        for (int cyc = 0; cyc < ch; cyc++)
                        {
                            int cyf = Math.Min(cyc * cvY, bh - 1);
                            float worldY = extLoS2 + cyc * yStep;
                            float raw = aux[cbaseF + cyf] * scale2;
                            if (halfWin > 0)
                            {
                                int wlo = Math.Max(0, cyf - halfWin), whi = Math.Min(bh - 1, cyf + halfWin);
                                float sum = 0f; int n = 0;
                                for (int wy = wlo; wy <= whi; wy++) { sum += aux[cbaseF + wy]; n++; }
                                raw = (sum / n) * scale2;
                            }
                            // No coarse floor clamp here anymore — the profile floor is re-solidified PER COLUMN via
                            // the _fade stage (uses per-column profFlD), so it's smooth instead of coarse-cell-stepped.
                            float sdf = raw;
                            ref float r = ref run[cbaseC + cyc];
                            switch (blend)
                            {
                                case "smoothmax": r = Plugin.SmoothMax(r, sdf, k); break;
                                case "max":       if (sdf > r) r = sdf; break;
                                case "add":       r += sdf - (worldY - hCell); break;
                                case "subtract":  r -= sdf - (worldY - hCell); break;
                                // "min" = union (add solid). The mode's aux is SOLID-ONLY (negative below its surface,
                                // 0 above). Plain min(r, aux) clamps the AIR side (positive r above the surface) down to
                                // 0 wherever aux==0 → the zero-crossing snaps to the first 0-voxel = integer Y = terracing.
                                // SDF union: take the NEARER surface's distance. Below a raising mode's surface (aux<0) that's
                                // its solid; ABOVE it (0<aux<r) that's the mode's own small air distance — take it too, else r
                                // snaps back to baseSDF (large, the raised surface sits well above vanilla) → a C0 jump at the
                                // surface → the crossing pins to integer-Y → surface terracing. Sentinel-safe: never take the
                                // exact 0 (amplitude-gated / solid-only "no air distance" columns), which would clamp the whole
                                // air column to 0 → the ocean-flat terracing (220420c). amp==0 cells are skipped above (~2595).
                                default:          if (sdf < r && sdf != 0f) r = sdf; break; // "min" (SDF union, sentinel-safe)
                            }
                        }
        }

        // Topmost surface elevation (world units) from a coarse SDF column [baseIdx .. baseIdx+ch).
        // Scans top→down for the first air(>0)-above / solid(<=0)-below transition and linearly
        // interpolates the zero-crossing. Falls back to window extremes if all-air or all-solid.
        static float SurfaceElevation(float[] f, int baseIdx, int ch, float extLoS, float yStep)
        {
            for (int cyc = ch - 1; cyc > 0; cyc--)
            {
                float hi = f[baseIdx + cyc], lo = f[baseIdx + cyc - 1];
                if (hi > 0f && lo <= 0f)
                {
                    float t = (hi == lo) ? 0f : (0f - lo) / (hi - lo);   // fraction lo→hi where sdf=0
                    return extLoS + (cyc - 1 + t) * yStep;
                }
            }
            return f[baseIdx] > 0f ? extLoS : extLoS + (ch - 1) * yStep;
        }

        // Bilinear over the 4 XZ corner values (v00=base, v10=+x, v01=+z, v11=+xz).
        static float Bilerp(float v00, float v10, float v01, float v11, float fx, float fz)
            => (v00 * (1f - fx) + v10 * fx) * (1f - fz) + (v01 * (1f - fx) + v11 * fx) * fz;

        // Polynomial smooth-min: blends two SDFs with a rounded seam of radius k (k=0 → hard min).
        // Smooth-max (for carve) is -Smin(-a,-b,k); we call Smin(-r, best, fuse) and negate.
        static float Smin(float a, float b, float k)
        {
            if (k <= 0f) return Mathf.Min(a, b);
            float h = Mathf.Clamp01(0.5f + 0.5f * (b - a) / k);
            return Mathf.Lerp(b, a, h) - k * h * (1f - h);
        }

        // Anisotropic 3-D eikonal redistance (fast sweeping) in place: rewrites |value| to true world
        // distance from the zero-crossing (|grad|=1) while preserving sign and the surface. Grid nx*nz
        // columns of height bh, layout [(cx*nz+cz)*bh + cy]; per-axis world spacings hx,hz (XZ), hy (Y)
        // — anisotropy handled in the Godunov solve. Fully deterministic (fixed sweep orders).
        static void EikCount() { if (_captureField) _capEikRuns++; }
        static void RedistanceEikonal(float[] f, int nx, int nz, int bh, float hx, float hy, float hz, int rounds)
        {
            int n = nx * nz * bh;
            const float BIG = 1e9f;
            var d = _eikScratch;
            if (d == null || d.Length < n) { d = new float[n]; _eikScratch = d; }
            int SX = nz * bh, SZ = bh, SY = 1;
            for (int i = 0; i < n; i++) d[i] = BIG;
            // Freeze the interface band: nodes adjacent to a sign change get a subcell distance.
            for (int cx = 0; cx < nx; cx++)
            for (int cz = 0; cz < nz; cz++)
            for (int cy = 0; cy < bh; cy++)
            {
                int i = (cx * nz + cz) * bh + cy;
                float fi = f[i], best = BIG;
                void Chk(float fj, float h)
                {
                    if (fi == 0f || fi * fj < 0f)
                    {
                        float t  = fi == 0f ? 0f : Mathf.Abs(fi) / (Mathf.Abs(fi) + Mathf.Abs(fj));
                        float dd = t * h; if (dd < best) best = dd;
                    }
                }
                if (cx > 0)      Chk(f[i - SX], hx);
                if (cx < nx - 1) Chk(f[i + SX], hx);
                if (cz > 0)      Chk(f[i - SZ], hz);
                if (cz < nz - 1) Chk(f[i + SZ], hz);
                if (cy > 0)      Chk(f[i - SY], hy);
                if (cy < bh - 1) Chk(f[i + SY], hy);
                if (best < BIG) d[i] = best;
            }
            // Fast sweeping: 8 direction combos × rounds.
            for (int r = 0; r < rounds; r++)
            for (int sx = 0; sx < 2; sx++)
            for (int sz = 0; sz < 2; sz++)
            for (int sy = 0; sy < 2; sy++)
            {
                int x0 = sx == 0 ? 0 : nx - 1, x1 = sx == 0 ? nx : -1, dx = sx == 0 ? 1 : -1;
                int z0 = sz == 0 ? 0 : nz - 1, z1 = sz == 0 ? nz : -1, dz = sz == 0 ? 1 : -1;
                int y0 = sy == 0 ? 0 : bh - 1, y1 = sy == 0 ? bh : -1, dy = sy == 0 ? 1 : -1;
                for (int cx = x0; cx != x1; cx += dx)
                for (int cz = z0; cz != z1; cz += dz)
                for (int cy = y0; cy != y1; cy += dy)
                {
                    int i = (cx * nz + cz) * bh + cy;
                    float ax = Mathf.Min(cx > 0 ? d[i - SX] : BIG, cx < nx - 1 ? d[i + SX] : BIG);
                    float az = Mathf.Min(cz > 0 ? d[i - SZ] : BIG, cz < nz - 1 ? d[i + SZ] : BIG);
                    float ay = Mathf.Min(cy > 0 ? d[i - SY] : BIG, cy < bh - 1 ? d[i + SY] : BIG);
                    float u = SolveEikonal(ax, ay, az, hx, hy, hz);
                    if (u < d[i]) d[i] = u;
                }
            }
            for (int i = 0; i < n; i++) f[i] = f[i] < 0f ? -d[i] : d[i];
        }

        // Godunov solve of the anisotropic eikonal at one node: min upwind neighbor distance per axis
        // (ax,ay,az) with world spacings (hx,hy,hz). Adds axes lowest-first until consistent.
        static float SolveEikonal(float ax, float ay, float az, float hx, float hy, float hz)
        {
            Span<float> a = stackalloc float[3]; a[0] = ax; a[1] = ay; a[2] = az;
            Span<float> h = stackalloc float[3]; h[0] = hx; h[1] = hy; h[2] = hz;
            for (int p = 0; p < 3; p++)
            for (int q = p + 1; q < 3; q++)
                if (a[q] < a[p]) { float ta = a[p]; a[p] = a[q]; a[q] = ta; float th = h[p]; h[p] = h[q]; h[q] = th; }
            float u = a[0] + h[0];
            if (u <= a[1]) return u;
            float i0 = 1f / (h[0] * h[0]), i1 = 1f / (h[1] * h[1]);
            {
                float A = i0 + i1, B = -2f * (a[0] * i0 + a[1] * i1), C = a[0] * a[0] * i0 + a[1] * a[1] * i1 - 1f;
                float disc = B * B - 4f * A * C;
                if (disc >= 0f) { float uu = (-B + Mathf.Sqrt(disc)) / (2f * A); if (uu <= a[2]) return uu; u = uu; }
            }
            {
                float i2 = 1f / (h[2] * h[2]);
                float A = i0 + i1 + i2, B = -2f * (a[0] * i0 + a[1] * i1 + a[2] * i2);
                float C = a[0] * a[0] * i0 + a[1] * a[1] * i1 + a[2] * a[2] * i2 - 1f;
                float disc = B * B - 4f * A * C;
                if (disc >= 0f) return (-B + Mathf.Sqrt(disc)) / (2f * A);
            }
            return u;
        }

        // SDF-blend driver: instead of one BakeColumn on cross-biome-averaged params (which chirps
        // when frequencies differ), bake each contributing biome's column at ITS OWN params — with
        // amplitude scaled by coverageFrac so the mode fades toward its own correct off-state — then
        // weighted-average the output columns among present biomes. Full-coverage boundaries
        // (both biomes have the mode) reduce to a pure crisp crossfade. Interior cells (one present
        // biome, coverageFrac=1) reduce to a single bake, identical cost to the param path.
        // Leaves bkModeParams[mi][0] (the ComputeVoxel amplitude gate) as BakeBlendedProfiles set it.
        static void BakeColumnSdfBlend(ModeDefinition mode, ref CarveBuffers cb, in BakeCellArgs args, int cw4)
        {
            int mi = mode.PipelineIndex;
            if (mi < 0) return;
            int idx = args.cellIdx, bh = args.bh, baseIdx = idx * bh;
            int cellCount = cw4 * cw4;
            float[] outCol = cb.bkModeAux![mi][0];

            float totW     = (_biomeTotW  != null && idx < _biomeTotW.Length)  ? _biomeTotW[idx] : 0f;
            float presentW = (_sdfPresentW != null) ? _sdfPresentW[mi * cellCount + idx] : 0f;
            if (presentW <= 0f || totW <= 0f)
            {
                for (int cy = 0; cy < bh; cy++) outCol[baseIdx + cy] = 0f;
                // Mode fully absent here, but the baseline field must still be defined for neighbors'
                // bilinear correction. Canonical value = unwarped ground (matches param mode, where the
                // blended warp params → 0 at fully-absent cells). Prevents stale-baseline boundary spikes.
                if (mode.SurfaceAnchored && cb.bkModeBaseline != null
                    && mi < cb.bkModeBaseline.Length && cb.bkModeBaseline[mi] != null)
                    cb.bkModeBaseline[mi]![idx] = Plugin.GroundHeight(args.worldX, args.worldZ, args.wg ?? WorldGenerator.instance);
                return;
            }
            float coverageFrac = presentW / totW;

            var P  = cb.bkModeParams![mi];
            int nP = mode.ParamCount;
            float gate = P[0][idx];   // totW-normalized amplitude for the gate; clobbered below, restored after

            Span<float> accum = stackalloc float[bh];
            for (int cy = 0; cy < bh; cy++) accum[cy] = 0f;

            // Surface-anchored modes store per-biome coarse addh into bkModeBaseline during BakeColumn;
            // each biome overwrites it, so we crossfade the baseline with the SAME weights as the column
            // (else the full-res correction in PrepareColumn uses only the last biome's addh at multi-biome cells).
            bool surfAnch = mode.SurfaceAnchored && cb.bkModeBaseline != null
                            && mi < cb.bkModeBaseline.Length && cb.bkModeBaseline[mi] != null;
            float baseAccum = 0f;

            int n = _sdfBiomeN![idx];
            var biomeParams = _biomeParams;
            for (int k = 0; k < n; k++)
            {
                int   biomeInt = _sdfBiomeInt![idx * MaxBiomeSlots + k];
                float w        = _sdfBiomeW  ![idx * MaxBiomeSlots + k];
                if (w <= 0f) continue;
                if (!biomeParams.TryGetValue((Heightmap.Biome)biomeInt, out var bp)) continue;
                float[]? mp = (mi < bp.Length) ? bp[mi] : null;
                if (mp == null) continue;                       // biome lacks this mode (only diluted coverage)
                float ampB = mp.Length > 0 ? mp[0] : 0f;
                if (ampB <= 0f) continue;
                // Feed this biome's params to the mode; amplitude coverage-faded so it fades toward off.
                for (int pi = 0; pi < nP; pi++) P[pi][idx] = (pi < mp.Length) ? mp[pi] : 0f;
                P[0][idx] = ampB * coverageFrac;
                mode.BakeColumn(ref cb, in args);               // writes into outCol[baseIdx..] (and bkModeBaseline[mi][idx] if surface-anchored)
                for (int cy = 0; cy < bh; cy++) accum[cy] += w * outCol[baseIdx + cy];
                if (surfAnch) baseAccum += w * cb.bkModeBaseline![mi]![idx];
            }

            float rcp = 1f / presentW;
            for (int cy = 0; cy < bh; cy++) outCol[baseIdx + cy] = accum[cy] * rcp;
            if (surfAnch) cb.bkModeBaseline![mi]![idx] = baseAccum * rcp;   // crossfaded baseline matches crossfaded column
            P[0][idx] = gate;   // restore the ComputeVoxel amplitude gate
        }

        // Shared gradient field computation used by both BakeSdfSetup and pt_gradmap.
        // originX/Z: world position of coarse cell (0,0). cw: grid width (cw4). blurRadius: wu.
        // Output arrays are cw*cw, indexed [cx*cw+cz]. tgX/tgZ: normalized gradient (uphill dir).
        // blurH: smoothed height at each coarse point. gradMag: raw gradient magnitude (height/wu).
        // hStep: world-unit spacing between samples (pass 4*s from BakeSdfSetup; 4f when s≈1)
        internal static void ComputeGradField(WorldGenerator wg, float originX, float originZ,
            int cw, float blurRadius, float hStep, float[] tgX, float[] tgZ, float[] blurH, float[] gradMag)
        {
            int blurCells     = (int)(Mathf.Clamp(blurRadius, 16f, 2048f) / hStep);
            int padCells      = blurCells + 1;
            int gw2           = cw + 2 * padCells;
            float wxOrig      = originX - padCells * hStep;
            float wzOrig      = originZ - padCells * hStep;

            var hGrid    = new float[gw2 * gw2];
            var hTmp     = new float[gw2 * gw2];
            var blurGrid = new float[gw2 * gw2];

            for (int gi = 0; gi < gw2; gi++)
            for (int gj = 0; gj < gw2; gj++)
                hGrid[gi * gw2 + gj] = GroundHeight(wxOrig + gi * hStep, wzOrig + gj * hStep, wg);

            for (int gj = 0; gj < gw2; gj++)
            {
                float sum = 0f; int cnt = 0;
                for (int gi = 0; gi < blurCells && gi < gw2; gi++) { sum += hGrid[gi * gw2 + gj]; cnt++; }
                for (int gi = 0; gi < gw2; gi++)
                {
                    if (gi + blurCells < gw2) { sum += hGrid[(gi + blurCells) * gw2 + gj]; cnt++; }
                    if (gi - blurCells - 1 >= 0) { sum -= hGrid[(gi - blurCells - 1) * gw2 + gj]; cnt--; }
                    hTmp[gi * gw2 + gj] = sum / cnt;
                }
            }
            for (int gi = 0; gi < gw2; gi++)
            {
                float sum = 0f; int cnt = 0;
                for (int gj = 0; gj < blurCells && gj < gw2; gj++) { sum += hTmp[gi * gw2 + gj]; cnt++; }
                for (int gj = 0; gj < gw2; gj++)
                {
                    if (gj + blurCells < gw2) { sum += hTmp[gi * gw2 + gj + blurCells]; cnt++; }
                    if (gj - blurCells - 1 >= 0) { sum -= hTmp[gi * gw2 + gj - blurCells - 1]; cnt--; }
                    blurGrid[gi * gw2 + gj] = sum / cnt;
                }
            }

            for (int cx = 0; cx < cw; cx++)
            for (int cz = 0; cz < cw; cz++)
            {
                int gi = cx + padCells, gj = cz + padCells;
                float gdx = (blurGrid[(gi + 1) * gw2 + gj] - blurGrid[(gi - 1) * gw2 + gj]) * 0.5f;
                float gdz = (blurGrid[gi * gw2 + gj + 1]   - blurGrid[gi * gw2 + gj - 1])   * 0.5f;
                float gdm = Mathf.Sqrt(gdx * gdx + gdz * gdz);
                int cidx = cx * cw + cz;
                gradMag[cidx] = gdm;
                if (gdm > 0.001f) { gdx /= gdm; gdz /= gdm; } else { gdx = 1f; gdz = 0f; }
                tgX[cidx]   = gdx;
                tgZ[cidx]   = gdz;
                blurH[cidx] = blurGrid[gi * gw2 + gj];
            }
        }

        // Per-zone-center gradient cache for continuous cross-boundary grad field.
        // Keyed by zone coordinate (zone = floor(world / ZoneSize)). Cleared on config reload.
        internal static class ZoneGradCache
        {
            const float ZoneSize = 64f;
            static readonly Dictionary<(int, int), (float tgX, float tgZ, float mag)> _cache = new();
            static readonly object _lock = new();

            public static void Clear() { lock (_lock) _cache.Clear(); }

            static (float tgX, float tgZ, float mag) Compute(WorldGenerator wg, int zx, int zz, float blurRadius)
            {
                float cx = (zx + 0.5f) * ZoneSize;
                float cz = (zz + 0.5f) * ZoneSize;
                float r  = Mathf.Max(blurRadius, ZoneSize * 0.5f);
                // 8-direction ring: cardinal + diagonal. Diagonal weight 0.5 (projected onto axes).
                float hpx = Plugin.GroundHeight(cx + r, cz, wg),     hnx = Plugin.GroundHeight(cx - r, cz, wg);
                float hpz = Plugin.GroundHeight(cx, cz + r, wg),     hnz = Plugin.GroundHeight(cx, cz - r, wg);
                float hpp = Plugin.GroundHeight(cx + r, cz + r, wg), hnn = Plugin.GroundHeight(cx - r, cz - r, wg);
                float hpn = Plugin.GroundHeight(cx + r, cz - r, wg), hnp = Plugin.GroundHeight(cx - r, cz + r, wg);
                float gx = ((hpx - hnx) + 0.5f * ((hpp - hnp) + (hpn - hnn))) / (4f * r);
                float gz = ((hpz - hnz) + 0.5f * ((hpp - hpn) + (hnp - hnn))) / (4f * r);
                float mag = Mathf.Sqrt(gx * gx + gz * gz);
                float inv = 1f / (mag + 0.001f);
                return (gx * inv, gz * inv, mag);
            }

            static (float tgX, float tgZ, float mag) Get(WorldGenerator wg, int zx, int zz, float blurRadius)
            {
                lock (_lock)
                    if (_cache.TryGetValue((zx, zz), out var v)) return v;
                var r = Compute(wg, zx, zz, blurRadius);
                lock (_lock) { _cache[(zx, zz)] = r; return r; }
            }

            public static (float tgX, float tgZ, float mag) Sample(WorldGenerator wg, float wx, float wz, float blurRadius)
            {
                // Bicubic (smoothstep) interpolation between surrounding zone-center gradients — C1 continuous.
                float fx = wx / ZoneSize - 0.5f;
                float fz = wz / ZoneSize - 0.5f;
                int zx0 = Mathf.FloorToInt(fx), zz0 = Mathf.FloorToInt(fz);
                float bfx = Mathf.SmoothStep(0f, 1f, fx - zx0);
                float bfz = Mathf.SmoothStep(0f, 1f, fz - zz0);

                var (tx00, tz00, m00) = Get(wg, zx0,     zz0,     blurRadius);
                var (tx10, tz10, m10) = Get(wg, zx0 + 1, zz0,     blurRadius);
                var (tx01, tz01, m01) = Get(wg, zx0,     zz0 + 1, blurRadius);
                var (tx11, tz11, m11) = Get(wg, zx0 + 1, zz0 + 1, blurRadius);

                float w00 = (1-bfx)*(1-bfz), w10 = bfx*(1-bfz);
                float w01 = (1-bfx)*bfz,      w11 = bfx*bfz;

                float tgX = tx00*w00 + tx10*w10 + tx01*w01 + tx11*w11;
                float tgZ = tz00*w00 + tz10*w10 + tz01*w01 + tz11*w11;
                float mag  = m00*w00  + m10*w10  + m01*w01  + m11*w11;

                float len = Mathf.Sqrt(tgX*tgX + tgZ*tgZ);
                if (len > 0.001f) { tgX /= len; tgZ /= len; }
                return (tgX, tgZ, mag);
            }
        }

        // Vanilla-matching ground height. WorldGenerator.GetHeight is SINGLE-BIOME (steps ~tens of
        // meters at biome boundaries); vanilla's rendered terrain is a per-zone bilinear blend of the
        // 4 corner biomes' height functions, computed by HeightmapBuilder.Build. We reuse that exact
        // pure function (private, via reflection — vanilla runs it on its own worker thread, so it's
        // thread-safe) per 64m zone, cache the 65×65 grid, and bilinear-sample it. No replication.
        internal static class VanillaHeight
        {
            const int   Wv       = 64;      // heightmap width; verts = Wv+1. Near terrain = 64m @ scale 1.
            const int   Num      = Wv + 1;  // 65
            const float ZoneSize = 64f;
            const float ZoneHalf = 32f;

            static System.Reflection.MethodInfo? _build;
            static object? _builder;
            static bool _init, _ok;
            static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), float[]?> _cache = new();

            public static void Clear() { _cache.Clear(); _count = 0; }
            // Bounded: a pure function of (zone, world), so dropping it all just means rebuilding grids as they're asked
            // for. Without a bound the whole-world bake left one grid per zone it touched (measured: ~194 MB and growing).
            const int Cap = 4096;   // zones (~17 KB each → ~70 MB)
            static int _count;

            static void Init()
            {
                if (_init) return;
                _init = true;
                try
                {
                    _builder = HeightmapBuilder.instance;
                    _build   = typeof(HeightmapBuilder).GetMethod("Build",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    _ok = _builder != null && _build != null;
                    if (!_ok) Log.LogWarning("[ProceduralTerrain] VanillaHeight: reflection unavailable, using GetHeight fallback");
                }
                catch (System.Exception e) { _ok = false; Log.LogWarning($"[ProceduralTerrain] VanillaHeight init failed: {e.Message}"); }
            }

            static float[]? BuildZone((int, int) z, WorldGenerator wg)
            {
                try
                {
                    var center = new Vector3(z.Item1 * ZoneSize, 0f, z.Item2 * ZoneSize);
                    var data   = new HeightmapBuilder.HMBuildData(center, Wv, 1f, false, wg);
                    _build!.Invoke(_builder, new object[] { data });
                    var list = data.m_baseHeights;
                    if (System.Threading.Interlocked.Increment(ref _count) > Cap) Clear();
                    return (list != null && list.Count >= Num * Num) ? list.ToArray() : null;
                }
                catch (System.Exception e) { Log.LogWarning($"[ProceduralTerrain] VanillaHeight build failed: {e.Message}"); return null; }
            }

            public static float Sample(float wx, float wz, WorldGenerator wg)
            {
                Init();
                if (!_ok) return wg.GetHeight(wx, wz);
                int zx = Mathf.FloorToInt((wx + ZoneHalf) / ZoneSize);
                int zz = Mathf.FloorToInt((wz + ZoneHalf) / ZoneSize);
                var grid = _cache.GetOrAdd((zx, zz), key => BuildZone(key, wg));
                if (grid == null) return wg.GetHeight(wx, wz);
                float ox = zx * ZoneSize - ZoneHalf;   // world pos of vertex (l=0,k=0)
                float oz = zz * ZoneSize - ZoneHalf;
                float lx = Mathf.Clamp(wx - ox, 0f, Wv);
                float lz = Mathf.Clamp(wz - oz, 0f, Wv);
                int il = Mathf.Min((int)lx, Wv - 1), ik = Mathf.Min((int)lz, Wv - 1);
                float fx = lx - il, fz = lz - ik;
                // vanilla layout: m_baseHeights[k*Num + l], vertex world = (ox+l, oz+k)
                float h00 = grid[ik * Num + il],           h10 = grid[ik * Num + il + 1];
                float h01 = grid[(ik + 1) * Num + il],     h11 = grid[(ik + 1) * Num + il + 1];
                float a = h00 + (h10 - h00) * fx;
                float b = h01 + (h11 - h01) * fx;
                return a + (b - a) * fz;
            }
        }

        // Ground surface height: vanilla-blended (matches rendered terrain) when _vanillaHeight, else raw single-biome.
        internal static float GroundHeight(float wx, float wz, WorldGenerator? wg)
        {
            if (wg == null) return 0f;
            return _vanillaHeight ? VanillaHeight.Sample(wx, wz, wg) : wg.GetHeight(wx, wz);
        }

        // Acceleration for the cave-seed surface query: ComposedSurfaceHeight is a smooth 2D scalar but each exact
        // call root-finds the formation column (~30 noise evals). Seeds hammer it ~5×/candidate over a wide lattice,
        // so we memoize it on a FIXED WORLD-ALIGNED grid (same nodes for every zone → seeds stay identical across
        // zones → tiling preserved) and bilinear-sample. NOT a heightmap of the terrain — the field stays full 3D;
        // this is a throwaway cache of the surface-elevation function used only to anchor seeds. World-aligned grid
        // step is coarse because the mountain surface is low-frequency; the interp error is sub-metre.
        const float SurfGridStep = 8f;
        const int   SurfCacheCap = 262144;   // ~512², a few MB; FIFO-bounded so it can't grow unbounded over a bake
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, int), float> _composedSurfCache = new();
        static readonly System.Collections.Concurrent.ConcurrentQueue<(int, int, int)> _composedSurfOrder = new();
        internal static void ClearComposedSurfCache() { _composedSurfCache.Clear(); while (_composedSurfOrder.TryDequeue(out _)) { } }

        [ThreadStatic] internal static long _surfHits, _surfReused, _surfComputed, _surfTicks;   // SurfNode counters (this thread)

        // A full-res carve's own field as the surface source for nodes inside its zone (no second pipeline run): the
        // carve's field at bake resolution IS the composed column there (same blend, extent, bake and compose calls).
        // Only the zone's OWNED columns (composed resolves a point to its owning zone) at exact column positions.
        internal struct ZoneSurf
        {
            public bool on; public int ox, oz, overlap, cw4, ch, bh, upTo; public float s, extLoS;
            public float[] buf;
            public bool TryGet(float wx, float wz, int stage, WorldGenerator wg, out float v)
            {
                v = 0f;
                if (!on || stage != upTo) return false;
                var (zx, zz) = ZoneOriginFromWorld(wx, wz, s);
                if (zx != ox || zz != oz) return false;
                float fx = wx / s - (ox - overlap), fz = wz / s - (oz - overlap);
                int cx = Mathf.RoundToInt(fx), cz = Mathf.RoundToInt(fz);
                if (Math.Abs(fx - cx) > 1e-3f || Math.Abs(fz - cz) > 1e-3f || (uint)cx >= (uint)cw4 || (uint)cz >= (uint)cw4) return false;
                int cell = cx * cw4 + cz;
                bool any = false;
                foreach (var m in _pipeline)
                {
                    int mi = m.PipelineIndex;
                    if (mi >= upTo) break;
                    if (m is SurfaceBlobs || mi < 0) continue;
                    if (_cb.bkModeParams![mi][0][cell] > 0f) { any = true; break; }
                }
                float h0 = GroundHeight(wx, wz, wg), effH = EffectiveH(h0, wx, wz, wg);
                if (!any) { v = effH; return true; }
                if (buf == null || buf.Length < bh) buf = new float[bh];
                v = ColumnSurface(_runSDF!, cell * ch, buf, bh, extLoS, s, wx, wz, wg, _composeHCell![cell], effH,
                                  _blendedProfs![cell], _composeModeFloorY![cell]);
                if (_zoneSurfChecks < 40)   // measured agreement with the composed function (first few only)
                {
                    _zoneSurfChecks++;
                    var self = this; _zoneSurf.on = false;
                    float comp = ComposedSurfaceHeight(wx, wz, wg, stage);
                    _zoneSurf = self;
                    Log.LogInfo($"[PT-zonesurf] ({wx:F0},{wz:F0}) stage={stage} carve={v:F3} composed={comp:F3} Δ={v - comp:+0.000;-0.000}");
                }
                return true;
            }
        }
        [ThreadStatic] internal static ZoneSurf _zoneSurf;
        static int _zoneSurfChecks, _surfLogN;

        static float SurfNode(int gx, int gz, WorldGenerator wg, int upTo)
        {
            var key = (gx, gz, upTo);
            if (_composedSurfCache.TryGetValue(key, out var v)) { _surfHits++; return v; }
            float nx = gx * SurfGridStep, nz = gz * SurfGridStep;
            if (_zoneSurf.TryGet(nx, nz, upTo, wg, out v)) _surfReused++;
            else
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                v = ComposedSurfaceHeight(nx, nz, wg, upTo);
                _surfComputed++; _surfTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            }
            if (_composedSurfCache.TryAdd(key, v))
            {
                _composedSurfOrder.Enqueue(key);
                while (_composedSurfCache.Count > SurfCacheCap && _composedSurfOrder.TryDequeue(out var old))
                    if (!old.Equals(key)) _composedSurfCache.TryRemove(old, out _);
            }
            return v;
        }

        // Bilinear sample of the cached composed surface — the cheap replacement for a per-query ComposedSurfaceHeight.
        internal static float ComposedSurfaceSample(float wx, float wz, WorldGenerator? wg, int upTo = int.MaxValue)
        {
            if (wg == null) return 0f;
            float fx = wx / SurfGridStep, fz = wz / SurfGridStep;
            int gx = Mathf.FloorToInt(fx), gz = Mathf.FloorToInt(fz);
            float tx = fx - gx, tz = fz - gz;
            if (upTo > _pipeline.Length) upTo = _pipeline.Length;   // one cache key for "the whole pipeline"
            float h00 = SurfNode(gx, gz, wg, upTo),     h10 = SurfNode(gx + 1, gz, wg, upTo);
            float h01 = SurfNode(gx, gz + 1, wg, upTo), h11 = SurfNode(gx + 1, gz + 1, wg, upTo);
            float a = h00 + (h10 - h00) * tx, b = h01 + (h11 - h01) * tx;
            return a + (b - a) * tz;
        }

        // GLOBAL composed ground surface = base ground + the formation mode's relief, evaluated straight from
        // the shared noise pool — a pure function of (x,z), identical in every zone. This is the surface the
        // per-zone running field produces at its zero-crossing, but computable ANYWHERE, so a neighbour zone can
        // snap a tunnel seed to the exact same point the owner did → chains tile across zones. Uses the DOMINANT
        // biome's formation params (GetBiome is a cheap global function every zone agrees on); biome param-blending
        // is skipped (the surface is ~continuous and the seed only needs a few-metre-accurate, CONSISTENT point).
        // The composed surface = the carve's SURFACE STAGE (base + formation modes, biome/coast blend, blend op, floor
        // fade, river protection) for the one column at (wx,wz), at the bake's XZ resolution, read as its topmost
        // crossing. Same calls as FillPhase1 — stored zone blend weights → BlendCell → BakeColumnSdfBlend/BakeColumn
        // → ComposeCellColumn → FinalVoxel — run on this thread's composed buffers (swapped in, then restored), so it
        // is safe to call from inside a carve. upTo = a pipeline position: the surface as the mode there sees it (its
        // incoming field; the carve's _composeInH is the same value in-zone). Default = the whole pipeline — what
        // locations ride on. Cave seeds/atriums pass their own mode's position. Not included: zone-field brushes
        // (SurfaceBlobs read neighbouring cells), groundwork and location protection.
        struct BlendCtx
        {
            public CaveProfile[]? profs; public float[]? totW, sdfW, presentW; public int[]? sdfInt, sdfN;
            public CarveBuffers cb;
            public float[]? inH, modeFloor; public bool inValid;
            public static BlendCtx Capture() => new BlendCtx { profs = _blendedProfs, totW = _biomeTotW, sdfW = _sdfBiomeW,
                presentW = _sdfPresentW, sdfInt = _sdfBiomeInt, sdfN = _sdfBiomeN, cb = _cb,
                inH = _composeInH, modeFloor = _composeModeFloorY, inValid = _composeInHValid };
            public void Install() { _blendedProfs = profs; _biomeTotW = totW; _sdfBiomeW = sdfW; _sdfPresentW = presentW;
                _sdfBiomeInt = sdfInt; _sdfBiomeN = sdfN; _cb = cb;
                _composeInH = inH; _composeModeFloorY = modeFloor; _composeInHValid = inValid; }
        }
        [ThreadStatic] static BlendCtx _composedCtx;
        [ThreadStatic] static float[]? _composedRun, _composedBuf;

        // The carve cell (bake XZ resolution) a world point falls in, blended into this thread's blend outputs at
        // cell 0. Callers must have swapped in their own BlendCtx and set the coarse override (see below).
        static void BlendPointIntoCell0(float wx, float wz, float s, int overlap, WorldGenerator wg, out float cellX, out float cellZ)
            => BlendPointIntoCell0(wx, wz, s, overlap, wg, out cellX, out cellZ, out _, out _, out _);
        // Also returns the zone's knownVanilla flag and (when not vanilla) its canonical Y extent, as the carve has them.
        static void BlendPointIntoCell0(float wx, float wz, float s, int overlap, WorldGenerator wg, out float cellX, out float cellZ,
            out bool knownVanilla, out int extLo, out int extHi)
        {
            int cellVox = CellVox;
            var (ox, oz) = ZoneOriginFromWorld(wx, wz, s);
            int bw = ZoneWidthVox + 2 * overlap;
            int cw4 = CarveCellCount(bw);
            extLo = extHi = 0;
            knownVanilla = IsKnownVanilla(ox, oz, ZoneWidthVox, s, wg);
            int cx4 = Mathf.Clamp(Mathf.RoundToInt((wx / s - (ox - overlap)) / cellVox), 0, cw4 - 1);
            int cz4 = Mathf.Clamp(Mathf.RoundToInt((wz / s - (oz - overlap)) / cellVox), 0, cw4 - 1);
            cellX = (ox - overlap + CellVoxel(cx4, cellVox, bw)) * s; cellZ = (oz - overlap + CellVoxel(cz4, cellVox, bw)) * s;
            long _zt0 = System.Diagnostics.Stopwatch.GetTimestamp(); long _zbm0 = _zbMisses;
            var zb = GetZoneBlendWeights(cw4, ox, oz, overlap, s, wg);
            if (_zbMisses != _zbm0) { _csZbMiss++; _csZbT += System.Diagnostics.Stopwatch.GetTimestamp() - _zt0; }
            if (!knownVanilla)
            {
                if (!zb.extentSet)   // zone-wide margins need the whole zone's blended profiles: computed once per zone, stored for good
                {
                    var ekey = (ox, oz, cw4, s);
                    var eowner = (_biomeParams, wg);
                    if (!Equals(_zoneExtentFor, eowner)) { _zoneExtentStore.Clear(); _zoneExtentFor = eowner; }
                    if (!_zoneExtentStore.TryGetValue(ekey, out var ext))
                    {
                        long _yt0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        ApplyZoneBlend(zb);
                        var (yLo, yHi) = ComputeYBounds(ox, oz, ZoneWidthVox, s, wg);
                        ZoneExtent(yLo, yHi, cw4, s, false, out ext.Item1, out ext.Item2);
                        _zoneExtentStore[ekey] = ext;
                        _csYb++; _csYbT += System.Diagnostics.Stopwatch.GetTimestamp() - _yt0;
                    }
                    zb.extLo = ext.Item1; zb.extHi = ext.Item2;
                    zb.extentSet = true;
                }
                extLo = zb.extLo; extHi = zb.extHi;
            }
            EnsureBlendBuffers(1);
            BlendCell(zb, cx4 * cw4 + cz4, 0, 1);
        }

        // The carve's blend at a world point, copied out (diagnostics: pt_probe, pt_isoprobe).
        internal sealed class PointBlend
        {
            public List<(Heightmap.Biome biome, float w)> biomes = new();
            public float coastW, totW; public CaveProfile prof; public float[][] modeParams = null!;
        }
        internal static PointBlend BlendAt(float wx, float wz, WorldGenerator wg)
        {
            float s = ActiveScale();
            int savedOverride = _coarseOverrideXZ;
            var saved = BlendCtx.Capture();
            _composedCtx.Install();
            _coarseOverrideXZ = Math.Max(_bakeCoarseXZ, 1);
            try
            {
                BlendPointIntoCell0(wx, wz, s, _overlap, wg, out _, out _);
                var r = new PointBlend { totW = _biomeTotW![0], prof = _blendedProfs![0] };
                float sum = 0f;
                if (_blendMode == 1)
                    for (int k = 0; k < _sdfBiomeN![0]; k++) { r.biomes.Add(((Heightmap.Biome)_sdfBiomeInt![k], _sdfBiomeW![k])); sum += _sdfBiomeW[k]; }
                r.coastW = r.totW - sum;
                var pipe = _pipeline;
                r.modeParams = new float[pipe.Length][];
                for (int mi = 0; mi < pipe.Length; mi++)
                {
                    int nP = pipe[mi].ParamCount; r.modeParams[mi] = new float[nP];
                    for (int pi = 0; pi < nP; pi++) r.modeParams[mi][pi] = _cb.bkModeParams![mi][pi][0];
                }
                return r;
            }
            finally { _composedCtx = BlendCtx.Capture(); saved.Install(); _coarseOverrideXZ = savedOverride; }
        }

        static int _composedNoNoiseLogs;
        // Per-thread cost split of ComposedSurfaceHeight (diagnostics; read + reset by CsProfReport).
        [ThreadStatic] static long _csCalls, _csVanilla, _csBlendT, _csTailT, _csTotT, _csZbMiss, _csZbT, _csYb, _csYbT;
        [ThreadStatic] internal static long _zbMisses;
        [ThreadStatic] static long[]? _csModeT;
        [ThreadStatic] static int[]? _csModeN;
        internal static void CsProfReset() { _csCalls = _csVanilla = _csBlendT = _csTailT = _csTotT = _csZbMiss = _csZbT = _csYb = _csYbT = 0; _csModeT = null; _csModeN = null; }
        internal static string CsProfReport()
        {
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var sb = new System.Text.StringBuilder();
            sb.Append($"calls={_csCalls} knownVanilla={_csVanilla} total={_csTotT * f:F0}ms blend(point+zone weights)={_csBlendT * f:F0}ms [zoneWeights computed={_csZbMiss} {_csZbT * f:F0}ms, zoneExtent computed={_csYb} {_csYbT * f:F0}ms] surface={_csTailT * f:F0}ms modes=[");
            if (_csModeT != null)
                for (int i = 0; i < _csModeT.Length; i++)
                    if (_csModeN![i] > 0) sb.Append($" {i}:{(_pipeline.Length > i ? _pipeline[i].GetType().Name : "?")} n={_csModeN[i]} {_csModeT[i] * f:F0}ms");
            sb.Append(" ]");
            return sb.ToString();
        }

        internal static float ComposedSurfaceHeight(float wx, float wz, WorldGenerator? wg, int upTo = int.MaxValue)
        {
            long _csT0 = System.Diagnostics.Stopwatch.GetTimestamp();
            OceanIslandBiomePatch.EnterTerrain();
            try { return ComposedSurfaceHeightCore(wx, wz, wg, upTo); }
            finally { OceanIslandBiomePatch.ExitTerrain(); _csCalls++; _csTotT += System.Diagnostics.Stopwatch.GetTimestamp() - _csT0; }
        }
        static float ComposedSurfaceHeightCore(float wx, float wz, WorldGenerator? wg, int upTo)
        {
            if (wg == null) return 0f;
            float h0 = GroundHeight(wx, wz, wg);
            // Placement can ask before any carve has run (a login served entirely from the bake): set the noise up here,
            // the same way the carve does, rather than answering with vanilla height.
            if (_noisePool == null && wg.m_world != null && wg.m_world.m_seed != 0) InitNoise();
            if (_noisePool == null || _noisePool.Length < 8)
            {
                if (_composedNoNoiseLogs++ < 5) Log.LogWarning($"[PT-composed] no terrain noise yet at ({wx:F0},{wz:F0}) (world seed not known) — answering VANILLA height {h0:F2}");
                return h0;
            }
            float s = ActiveScale();
            int overlap = _overlap;
            int savedOverride = _coarseOverrideXZ;
            var saved = BlendCtx.Capture();
            _composedCtx.Install();
            int savedOverrideY = _coarseOverrideY;
            _coarseOverrideXZ = Math.Max(_bakeCoarseXZ, 1);   // the bake's resolution, whatever carve this thread is in
            _coarseOverrideY  = Math.Max(_bakeCoarseY, 1);
            try
            {
                long _tb0 = System.Diagnostics.Stopwatch.GetTimestamp();
                BlendPointIntoCell0(wx, wz, s, overlap, wg, out float cellX, out float cellZ, out bool knownVanilla, out int extLo, out int extHi);
                _csBlendT += System.Diagnostics.Stopwatch.GetTimestamp() - _tb0;
                float effH = EffectiveH(h0, wx, wz, wg);
                if (knownVanilla) { _csVanilla++; return effH; }   // the carve skips all mode machinery here (VanillaFill)

                int bh = extHi - extLo + 1;   // the zone's canonical extent, as the carve builds it
                float extLoS = extLo * s;
                var run = _composedRun; if (run == null || run.Length < bh) _composedRun = run = new float[bh];
                var buf = _composedBuf; if (buf == null || buf.Length < bh) _composedBuf = buf = new float[bh];
                float hCell = GroundHeight(cellX, cellZ, wg);
                InitRunColumn(run, 0, bh, extLoS, s, hCell);
                if (_composeInH == null) _composeInH = new float[1];
                if (_composeModeFloorY == null) _composeModeFloorY = new float[1];
                _composeModeFloorY[0] = NoModeFloor; _composeInHValid = true;

                var pipe = _pipeline; int pLen = pipe.Length;
                if (_cb.bkModeAux == null || _cb.bkModeAux.Length < pLen) _cb.bkModeAux = new float[pLen][][];
                if (_cb.bkModeBaseline == null || _cb.bkModeBaseline.Length < pLen) _cb.bkModeBaseline = new float[pLen][];
                float scale2 = _scale ?? 1f;
                var args = new BakeCellArgs { worldX = cellX, worldZ = cellZ, cx4 = 0, cz4 = 0, cellIdx = 0, cw4 = 1, bh = bh,
                                              s = s, extLoS = extLoS, wg = wg };
                bool any = false;
                if (_csModeT == null || _csModeT.Length < pLen) { _csModeT = new long[pLen]; _csModeN = new int[pLen]; }
                foreach (var mode in pipe)
                {
                    long _tm0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (mode is SurfaceBlobs) continue;   // zone-field brush (reads neighbouring cells): not evaluable per column
                    int mi = mode.PipelineIndex;
                    if (mi >= upTo) break;                // the surface as the mode at upTo sees it (its incoming field)
                    if (mi < 0 || _cb.bkModeParams![mi][0][0] <= 0f) continue;   // amplitude gate, as the compose
                    _composeInH![0] = SurfaceElevation(run, 0, bh, extLoS, s);   // this mode's incoming surface, as the carve gives it
                    if (_cb.bkModeAux[mi] == null || _cb.bkModeAux[mi].Length == 0) _cb.bkModeAux[mi] = new float[1][];
                    if (_cb.bkModeAux[mi][0] == null || _cb.bkModeAux[mi][0].Length < bh) _cb.bkModeAux[mi][0] = new float[bh];
                    if (_cb.bkModeBaseline[mi] == null) _cb.bkModeBaseline[mi] = new float[1];
                    if (_blendMode == 1) BakeColumnSdfBlend(mode, ref _cb, in args, 1);
                    else                 mode.BakeColumn(ref _cb, in args);
                    int halfWin = Mathf.RoundToInt(_blendedProfs![0].composeSmoothY);
                    float avoidFade = mode.AvoidLocationsIdx >= 0 ? _cb.bkModeParams![mi][mode.AvoidLocationsIdx][0] : 0f;
                    if (avoidFade > 0f) { var snap = _composedAvoidSnap; if (snap == null || snap.Length < bh) _composedAvoidSnap = snap = new float[bh]; Array.Copy(run, snap, bh); }
                    ComposeCellColumn(mode.Blend, mode.BlendK * scale2, _cb.bkModeAux[mi][0], 0, run, 0, bh, 1, bh, extLoS, s, hCell, halfWin, scale2);
                    if (avoidFade > 0f)
                        AvoidBlend(run, 0, _composedAvoidSnap!, 0, bh, AvoidFactor(NearbyLocs(Mathf.FloorToInt(cellX / s), Mathf.FloorToInt(cellZ / s), 1, s), cellX, cellZ, avoidFade));
                    any = true;
                    _csModeN![mi]++; _csModeT![mi] += System.Diagnostics.Stopwatch.GetTimestamp() - _tm0;
                }
                if (!any) return effH;

                long _tt0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try { return ColumnSurface(run, 0, buf, bh, extLoS, s, wx, wz, wg, hCell, effH, _blendedProfs![0], _composeModeFloorY[0]); }
                finally { _csTailT += System.Diagnostics.Stopwatch.GetTimestamp() - _tt0; }
            }
            finally
            {
                _composedCtx = BlendCtx.Capture();
                saved.Install();
                _coarseOverrideXZ = savedOverride; _coarseOverrideY = savedOverrideY;
            }
        }


        // Fast path for zones with NO active modes (vanilla / Ocean / any unmodified biome): fill buf with the
        // base-ground SDF per column directly from Voxheim's heights (groundwork already baked into heightGrid) —
        // no coarse running field, no trilinear upsample, no mode compose. The surface is a heightfield, so there's
        // nothing to compose and (with island/pocket also skipped) no flood. ~56ms FillPhase1 → a few ms here.
        static void VanillaFill(float[] buf, int bw, int bh, int extLo, float s,
            int ox, int oz, int overlap, WorldGenerator? wg, Voxheim.Core.HeightGrid? heightGrid)
        {
            int owned = bw - 2 * overlap;
            for (int cx = 0; cx < bw; cx++)
            for (int cz = 0; cz < bw; cz++)
            {
                int ix = cx - overlap, iz = cz - overlap;
                float h;
                if (heightGrid != null && ix >= 0 && ix < owned && iz >= 0 && iz < owned)
                    h = heightGrid[ix, iz] * s;                                   // owned: Voxheim heights (groundwork baked in)
                else
                    h = wg != null ? GroundHeight((ox - overlap + cx) * s, (oz - overlap + cz) * s, wg) : 0f;  // skirt: vanilla
                if (Plugin._dbgSurfH != null && cx * bw + cz < Plugin._dbgSurfH.Length) Plugin._dbgSurfH[cx * bw + cz] = h;
                for (int cy = 0; cy < bh; cy++)
                    buf[(cx * bh + cy) * bw + cz] = (extLo + cy) * s - h;         // SDF: >0 air above the surface, <0 solid below
            }
        }

        // River protection as a direct per-column crossfade toward vanilla (not a biome-weight injection, which
        // seamed at zone boundaries). Returns 1 away from rivers, →0 inside the corridor, so the column write
        // `baseSDF + (combined-baseSDF)*riverFac` collapses our deviation back to the vanilla river bed
        // (GetHeight already carries vanilla's own AddRivers bed). riverCore = knee plateau; riverProtect =
        // shoulder sharpness/width (saturates the suppression). Both hashed (change the baked SDF → rebake).
        const float RiverWaterLevel = 30f;   // Valheim sea level (matches coastFade's SeaLevel)

        // Per-COLUMN river protection: suppress strength in [0,1] AND a DOME TOP (absolute Y). The river field is
        // 2D (GetRiverWeight), so we fake a 3D vault: the protection shell rises highest over the channel centre
        // (weight≈1) and tapers to the waterline at the banks → an arch/dome cross-section instead of a flat slab
        // with shelves. The per-voxel band factor then fades protection out above that per-column dome top.
        // Top crossing of base + (formation - base) * riverFac(y), scanning down from above both surfaces.
        // DEBUG (pt_surfcmp): base height, the carve's blend weights at this point, and the biome 32m out in 8 directions.
        internal static string ComposedColumnDiag(float wx, float wz, WorldGenerator wg)
        {
            var sb = new System.Text.StringBuilder();
            float h0 = GroundHeight(wx, wz, wg);
            sb.Append($"h0={h0:F1}");
            var pb = BlendAt(wx, wz, wg);
            sb.Append(" blend=");
            foreach (var (biome, w) in pb.biomes) sb.Append($"{biome}:{w / pb.totW:F2} ");
            if (pb.coastW > 1e-6f) sb.Append($"coast:{pb.coastW / pb.totW:F2} ");
            sb.Append(" nb=");
            for (int k = 0; k < 8; k++) { float a = k * Mathf.PI / 4f; sb.Append(wg.GetBiome(wx + 32f * Mathf.Cos(a), wz + 32f * Mathf.Sin(a))).Append(','); }
            return sb.ToString();
        }
        internal static void RiverColumnPublic(float x, float z, WorldGenerator? wg, out float suppress, out float domeTop) => RiverColumn(x, z, wg, out suppress, out domeTop);
        static void RiverColumn(float worldX, float worldZ, WorldGenerator? wg, out float suppress, out float domeTop)
        {
            suppress = 0f; domeTop = RiverWaterLevel;
            if (Plugin._riverProtect <= 0f || wg == null) return;
            var rf = RiverWeightFn(wg);
            if (rf == null) return;
            rf(worldX, worldZ, out float rw, out float _);
            float edge = Plugin._riverEdge, core = Mathf.Max(Plugin._riverCore, edge + 0.001f);
            if (rw <= edge) return;                                           // outside the outer radius → untouched
            float shaped = Mathf.Clamp01((rw - edge) / (core - edge));       // remap [edge..core] → [0..1]
            suppress = Mathf.Clamp01(shaped * Plugin._riverProtect);         // gain sharpens the shoulder (1 = full protect)
            // Rounded dome profile: height ∝ sqrt(shaped·(2−shaped)) ≈ a semicircle → full domeHeight at centre,
            // bulging smoothly, tapering to 0 at the bank. domeHeight = 0 → flat at water; huge → ~full column.
            float domeShape = Mathf.Sqrt(Mathf.Clamp01(shaped * (2f - shaped)));
            domeTop = RiverWaterLevel + Plugin._riverDomeHeight * domeShape;
        }

        // Per-voxel dome band factor: 1 at/below the (per-column) dome top, fading to 0 over `fade` above it.
        // Above the dome → 0 → no protection → terrain/overhangs free to arch over. Shared by rivers + locations.
        static float DomeBandFactor(float worldY, float domeTop, float fade)
            => 1f - Mathf.Clamp01((worldY - domeTop) / Mathf.Max(fade, 0.001f));

        static int _canalDiag;   // one-shot diag: log the first N coast-seeded canal mouths
        // Deterministic nearest-Ocean scan: a PURE function of (wx,wz) — rings of GetBiome samples (globally
        // deterministic, seed-based) out to maxR. Returns true if Ocean is within maxR, with awayDir = the
        // horizontal direction AWAY from the nearest ocean point (= inland). Same answer in every zone → no seams.
        static bool NearestOcean(WorldGenerator wg, float wx, float wz, float maxR, out Vector3 awayDir, out float oceanDist)
        {
            awayDir = Vector3.zero; oceanDist = maxR;
            for (float r = 8f; r <= maxR; r += 8f)
            {
                int n = Mathf.Max(8, Mathf.RoundToInt(r / 4f));   // more angular samples at larger radius
                float bestD2 = float.MaxValue; Vector3 toOcean = Vector3.zero; bool hit = false;
                for (int a = 0; a < n; a++)
                {
                    float ang = a * 6.2831853f / n;
                    float sx = wx + r * Mathf.Cos(ang), sz = wz + r * Mathf.Sin(ang);
                    if (wg.GetBiome(sx, sz) == Heightmap.Biome.Ocean)
                    {
                        float d2 = (sx - wx) * (sx - wx) + (sz - wz) * (sz - wz);
                        if (d2 < bestD2) { bestD2 = d2; toOcean = new Vector3(sx - wx, 0f, sz - wz); hit = true; }
                    }
                }
                if (hit) { awayDir = (-toOcean).normalized; oceanDist = Mathf.Sqrt(bestD2); return true; }   // nearest ring with ocean wins
            }
            return false;
        }

        // Per-seed canal route cache. Keyed by the seed's quantized position; the route is a pure function of
        // (seed pos, inland dir, global location set), so every zone that touches a canal recomputes/reuses the
        // IDENTICAL polyline → seam-free. Built lazily once the deterministic location set is available.
        static readonly Dictionary<long, List<Vector3>?> _canalRouteCache = new();
        static readonly object _canalRouteLock = new();

        // Snapshot of every routed+smoothed canal polyline generated so far (populated where zones carved). The viz
        // draws these to show the ACTUAL corridors in-world, vs the full graph of candidate edges.
        internal static List<List<Vector3>> SnapshotCanalRoutes()
        {
            var o = new List<List<Vector3>>();
            lock (_canalRouteLock) foreach (var v in _canalRouteCache.Values) if (v != null && v.Count >= 2) o.Add(v);
            return o;
        }

        // World positions of atrium domes the carve ACTUALLY emitted (after all gates). pt_gotoatrium teleports to
        // one of these, so the destination always has a real dome. Deduped by quantized XZ across overlapping zones.
        // pocket-removal usefulness telemetry: how often / how much it actually fills across all zones+biomes
        internal static int _pocketZonesTotal, _pocketFillZones; internal static long _pocketVoxels;
        internal static int _fixpointHitCapCalls, _fixpointNeighborsComputed;   // bake-stats: EnsureFixpoint hop-cap hits + total neighbor zones recomputed
        static readonly Dictionary<long, Vector3> _carvedAtriums = new();
        static readonly object _carvedAtriumLock = new();
        static void RecordCarvedAtrium(Vector3 c)
        {
            long key = ((long)Mathf.RoundToInt(c.x / 8f) * 73856093L) ^ ((long)Mathf.RoundToInt(c.z / 8f) * 19349663L);
            lock (_carvedAtriumLock) _carvedAtriums[key] = c;
        }
        internal static List<Vector3> SnapshotCarvedAtriums()
        {
            lock (_carvedAtriumLock) return new List<Vector3>(_carvedAtriums.Values);
        }
        internal static void ClearCanalRouteCache() { lock (_canalRouteLock) _canalRouteCache.Clear(); }

        static List<Vector3>? GetCanalRoute(Vector3 ctr, Vector3 inland, float inlandGoal)
        {
            long key = ((long)Mathf.RoundToInt(ctr.x / 4f) * 73856093L) ^ ((long)Mathf.RoundToInt(ctr.z / 4f) * 19349663L);
            lock (_canalRouteLock) { if (_canalRouteCache.TryGetValue(key, out var cached)) return cached; }

            // NEW PATH (opt-in via corridorGraph=1): route against the shared global annotated graph instead of a
            // windowed per-seed Delaunay. Same seeded-path policy (deepest-inland, clearance-weighted, Chaikin).
            if (Plugin._corridorGraph)
            {
                var gg = LocationVoronoi.Get(Plugin._corridorSteiner, Plugin._corridorClearance);
                List<Vector3>? gres = null;
                if (gg != null)
                {
                    var gstart = new Vector2(ctr.x, ctr.z);
                    var gdir = new Vector2(inland.x - ctr.x, inland.z - ctr.z);
                    if (gdir.sqrMagnitude > 1e-6f) gdir.Normalize();
                    var gpr = new CanalRouter.Params { InlandGoal = inlandGoal };
                    gres = LocationVoronoi.RoutePath(gg, gstart, gdir, gpr, RiverWaterLevel);
                }
                lock (_canalRouteLock) { _canalRouteCache[key] = gres; }
                return gres;
            }

            List<Vector3>? result = null;
            var locs = Plugin._locationPositions;      // deterministic, complete once ZoneSystem.LocationsGenerated
            if (locs.Count >= 3)
            {
                float gather = inlandGoal + 300f, g2 = gather * gather;
                var sites = new List<CanalRouter.Site>();
                for (int i = 0; i < locs.Count; i++)
                {
                    float dx = locs[i].pos.x - ctr.x, dz = locs[i].pos.y - ctr.z;
                    if (dx * dx + dz * dz > g2) continue;
                    float rad = Mathf.Max(locs[i].extR, Plugin.LocProtectR);   // deterministic radius (NOT the transient GetAllInstances inflation)
                    sites.Add(new CanalRouter.Site(locs[i].pos.x, locs[i].pos.y, rad));
                }
                var seeds = new List<(Vector2, Vector2)> { (new Vector2(ctr.x, ctr.z), new Vector2(inland.x, inland.z)) };
                var pr = new CanalRouter.Params { InlandGoal = inlandGoal };
                var polys = CanalRouter.Route(sites, seeds, pr, out _, out _);
                if (polys.Count > 0 && polys[0] != null && polys[0].Count >= 2)
                {
                    result = new List<Vector3>(polys[0].Count);
                    foreach (var v in polys[0]) result.Add(new Vector3(v.x, RiverWaterLevel, v.y));
                }
            }
            lock (_canalRouteLock) { _canalRouteCache[key] = result; }
            return result;
        }

        [ThreadStatic] static float[]? _avoidSnap;
        [ThreadStatic] static float[]? _composedAvoidSnap;
        static void FillPhase1(float[] buf, int bw, int bh, int extLo, float s,
            int ox, int oz, int overlap, WorldGenerator? wg, int cw4,
            List<(Vector2 pos, float extR)> nearbyLocs, Voxheim.Core.HeightGrid? heightGrid = null)
        {
            var pipeline = _pipeline;
            int pLen2 = pipeline.Length;
            int cv = CellVox;               // voxels per coarse cell (coarseMult knob)
            float invCv = 1f / cv;
            if (Plugin._bakeCheckRemaining > 0) { Plugin._dbgCellXZ = cv; Plugin._dbgCellY = CellVoxY; }   // pt_bakecheck: record reconstruction res
            if (Plugin._modeColCtx == null || Plugin._modeColCtx.Length < pLen2)
                Plugin._modeColCtx = new ModeColCtx[pLen2];
            for (int cx = 0; cx < bw; cx++)
            for (int cz = 0; cz < bw; cz++)
            {
                int   gx     = ox - overlap + cx, gz = oz - overlap + cz;
                float worldX = gx * s,            worldZ = gz * s;

                int cx4  = cx / cv, cz4  = cz / cv;
                int cx4b = Math.Min(cx4 + 1, cw4 - 1);
                int cz4b = Math.Min(cz4 + 1, cw4 - 1);
                float bfx = (cx % cv) * invCv;
                float bfz = (cz % cv) * invCv;
                int b200 = cx4  * cw4 + cz4,  b210 = cx4b * cw4 + cz4;
                int b201 = cx4  * cw4 + cz4b, b211 = cx4b * cw4 + cz4b;

                float profFlD    = BL(_cb.bk2dFlD!,    b200, b210, b201, b211, bfx, bfz);
                float profFlFade = BL(_cb.bk2dFlFade!, b200, b210, b201, b211, bfx, bfz);
                float profFlLvl  = BL(_cb.bk2dFlLevel!, b200, b210, b201, b211, bfx, bfz);
                float h;
                if (heightGrid != null)
                {
                    int hgx = cx - overlap, hgz = cz - overlap;
                    h = heightGrid[hgx, hgz] * s;
                }
                else if (wg == null) { h = 0f; }
                else
                {
                    long hKey = (long)gx << 32 | (uint)gz;
                    if (!_heightCache.TryGetValue(hKey, out h))
                    {
                        h = GroundHeight(worldX, worldZ, wg);
                        if (!_parallelBakeActive && _heightCache.TryAdd(hKey, h)) NoteHeightCacheAdd();
                    }
                }
                if (_captureField) { _capHHash ^= (uint)BitConverter.SingleToInt32Bits(h); _capHHash *= 1099511628211UL; }   // pt_nbrcheck: ground heights the fill used
                // (heightmap modes are already in h: composed into GetBiomeHeight — CanvasInjection)
                float locFac     = 1f;
                float locSuppress = 0f, locDomeTop = 1e9f;   // dome over the location (1e9 = full column / off)
                RiverColumn(worldX, worldZ, wg, out float riverSuppress, out float riverDomeTop);   // per-column strength + dome top; band applied per-voxel below
                float effectiveH = h;
                if (Plugin._dbgSurfH != null && cx * bw + cz < Plugin._dbgSurfH.Length) Plugin._dbgSurfH[cx * bw + cz] = effectiveH;   // pt_bakecheck: compose-path surface height
                // STATUS QUO protection = fade PT terrain back toward the vanilla location pad (the bubble). RIDE-COMPOSED
                // (conformLocations) deliberately SKIPS this fade so the composed PT surface stays at the location and the
                // groundwork pad (re-based to composed) rides on top. Gated → conform OFF is byte-for-byte the old path.
                if (!Plugin._conformLocations && (_protectLocations || _flatPlaneLocations) && nearbyLocs.Count > 0)
                {
                    float minFac = 1f, flatH = h;
                    for (int li = 0; li < nearbyLocs.Count; li++)
                    {
                        float lf = LocFactor(nearbyLocs[li], worldX, worldZ);
                        if (lf < minFac)
                        {
                            minFac = lf;
                            flatH  = wg == null ? h : wg.GetHeight(nearbyLocs[li].pos.x, nearbyLocs[li].pos.y);   // vanilla pad height
                        }
                    }
                    if (_protectLocations)
                    {
                        locFac = minFac;
                        // Dome recipe (same as rivers): protection strength (1−minFac) is tallest over the location
                        // centre, tapering to its edge → a hemispherical bubble above the pad (ground = flatH). The
                        // per-voxel band then frees terrain above the dome. _locDomeHeight=0 → full column (off).
                        locSuppress = 1f - minFac;
                        if (Plugin._locDomeHeight > 0f)
                        {
                            float domeShape = Mathf.Sqrt(Mathf.Clamp01(locSuppress * (2f - locSuppress)));
                            locDomeTop = flatH + Plugin._locDomeHeight * domeShape;
                        }
                    }
                    if (_flatPlaneLocations) effectiveH = Mathf.Lerp(flatH, h, minFac);
                }

                // mode D uses a (cw4+1)×(cw4+1) coarse grid
                int mdCw  = cw4 + 1;
                int mdCx4 = cx / cv, mdCz4 = cz / cv;
                int md200 = mdCx4 * mdCw + mdCz4,       md210 = (mdCx4 + 1) * mdCw + mdCz4;
                int md201 = mdCx4 * mdCw + (mdCz4 + 1), md211 = (mdCx4 + 1) * mdCw + (mdCz4 + 1);
                float nmX = BL(_cb.bk2dTgX!, md200, md210, md201, md211, bfx, bfz);
                float nmZ = BL(_cb.bk2dTgZ!, md200, md210, md201, md211, bfx, bfz);
                float nmLen = Mathf.Sqrt(nmX * nmX + nmZ * nmZ);
                if (nmLen > 0.001f) { nmX /= nmLen; nmZ /= nmLen; } else { nmX = 1f; nmZ = 0f; }
                float mdBlurH  = BL(_cb.bk2dBlurH!,   md200, md210, md201, md211, bfx, bfz);
                float mdGradMg = BL(_cb.bk2dGradMag!, md200, md210, md201, md211, bfx, bfz);

                var col = new ColumnCtx {
                    worldX=worldX, worldZ=worldZ, effectiveH=effectiveH, locFac=locFac,
                    blurH=mdBlurH, gradMag=mdGradMg, gradDirX=nmX, gradDirZ=nmZ,
                    bfx=bfx, bfz=bfz,
                    b200=b200, b210=b210, b201=b201, b211=b211,
                    b3_00=b200*bh, b3_10=b210*bh, b3_01=b201*bh, b3_11=b211*bh,
                    md200=md200, md210=md210, md201=md201, md211=md211,
                    cw4=cw4, bh=bh,
                    cx=cx, cz=cz, bw=bw
                };
                bool compose = _composeMode == 1;
                if (!compose) foreach (var mode in pipeline) mode.PrepareColumn(ref _cb, in col);

                // Voxel loop
                // floorY = where carving re-solidifies. Take the HIGHER of the surface-relative floor and the
                // ABSOLUTE floorLevel (e.g. sea level), so carving can't go below floorLevel. floorFade softens
                // the band above it. Per-voxel (the fade below), so it clamps only the bottom — not the whole column.
                float floorY = ProfileFloorY(effectiveH, profFlD, profFlLvl);
                bool dumpCol = Plugin._composeDumpSb != null && gx == Plugin._composeDumpVX && gz == Plugin._composeDumpVZ;
                if (dumpCol) Plugin._composeDumpSb!.AppendLine($"# col gx={gx} gz={gz} effectiveH={effectiveH:F3} floorY={floorY:F2} profFlFade={profFlFade:F2}\nworldY,baseSDF,pathB,surfCorr,modeFloor,buf");
                for (int cy = 0; cy < bh; cy++)
                {
                    float worldY  = (extLo + cy) * s;
                    float baseSDF = worldY - effectiveH;
                    float combined;
                    float dPathB = 0f, dSurf = 0f, dFloor = 0f;
                    if (compose)
                    {
                        // Path B: trilinearly upsample the iso-coarse running field ([cell*ch + cyc],
                        // world units) to this voxel — XZ bilinear + linear in Y between two coarse levels.
                        int cvY = CellVoxY;
                        int ch = (bh + cvY - 1) / cvY + 1;
                        int cyc0 = cy / cvY; if (cyc0 > ch - 2) cyc0 = ch - 2;
                        float fyc = (cy - cyc0 * cvY) / (float)cvY;
                        int aa = col.b200 * ch, bb = col.b210 * ch, cc = col.b201 * ch, dd = col.b211 * ch;
                        float lo = Bilerp(_runSDF![aa + cyc0],     _runSDF![bb + cyc0],     _runSDF![cc + cyc0],     _runSDF![dd + cyc0],     col.bfx, col.bfz);
                        float hi = Bilerp(_runSDF![aa + cyc0 + 1], _runSDF![bb + cyc0 + 1], _runSDF![cc + cyc0 + 1], _runSDF![dd + cyc0 + 1], col.bfx, col.bfz);
                        // Smoothstep the Y blend like XZ (bfx/bfz) → C1-continuous across coarse-Y levels, killing the
                        // slope-discontinuity creases that read as horizontal terraces on steep surfaces at coarseY>1.
                        combined = lo + (hi - lo) * Mathf.SmoothStep(0f, 1f, fyc);
                        dPathB = combined;
                        // FULL-RES SURFACE: the coarse running field rebuilt the base surface from per-CELL heights
                        // (_composeHCell), bilinearly upsampled → XZ facets/terraces on smooth surfaces (calderas).
                        // Shift the whole column so its base surface lands at the EXACT per-column composed height
                        // (effectiveH), while the 3D SDF deltas (blobs/tunnels) ride along at correct relative depth.
                        // This is the general version of the surface-anchored baselineCorr — kills surface terracing
                        // even when 3D modes share the zone (so heightmap features stay smooth under blobs/tunnels).
                        combined += SurfaceCorr(BL(_composeHCell!, col.b200, col.b210, col.b201, col.b211, col.bfx, col.bfz), effectiveH);
                        dSurf = combined;
                        // PER-MODE floor, applied PER COLUMN: bilinear the per-cell floor Y and intersect the carve with
                        // the half-space above it. Smooth (no coarse-cell terraces) because the floor height is BL'd per
                        // column, matching how the surface is evaluated. Inactive cells carry NoModeFloor → no clamp.
                        combined = ModeFloorClamp(combined, worldY, BL(_composeModeFloorY!, col.b200, col.b210, col.b201, col.b211, col.bfx, col.bfz));
                        dFloor = combined;
                    }
                    else
                    {
                        combined = baseSDF;
                        var vox = new VoxelCtx {
                            worldX=worldX, worldY=worldY, worldZ=worldZ, effectiveH=effectiveH,
                            cy=cy, locFac=locFac, floorY=floorY, floorFade=profFlFade
                        };
                        foreach (var mode in pipeline) mode.ComputeVoxel(ref combined, in vox);
                    }
                    float locFacV  = Plugin._locDomeHeight > 0f                                   // per-voxel location dome (else full-column locFac)
                                   ? 1f - locSuppress * DomeBandFactor(worldY, locDomeTop, Plugin._locBandFade)
                                   : locFac;
                    float bufVal = FinalVoxel(baseSDF, combined, worldY, floorY, profFlFade, riverSuppress, riverDomeTop, locFacV);
                    buf[(cx * bh + cy) * bw + cz] = bufVal;
                    if (dumpCol) Plugin._composeDumpSb!.AppendLine($"{worldY:F0},{baseSDF:F3},{dPathB:F3},{dSurf:F3},{dFloor:F3},{bufVal:F3}");
                }
            }
        }
    }

    // Optional cfg-forced world seed (testing aid). Hooks the NEW-WORLD ctor `World(string name, string seed)`
    // ONLY — the load path is `World(SaveWithBackups ...)`, which we never touch, so an existing world always
    // keeps its saved seed regardless of the current cfg. Forcing it here matches the UI's seed-string path
    // (m_seed = GetStableHashCode(name)); WorldGenerator + our WorldSeed() both read m_seed, so everything aligns.
    // Not in the bake hash and not hot-reloadable into a live world by design — the seed is baked into the world.
    [HarmonyPatch(typeof(World), MethodType.Constructor, new System.Type[] { typeof(string), typeof(string) })]
    static class ForceSeedPatch
    {
        static void Postfix(World __instance)
        {
            string? forced = Plugin._forcedSeed;
            // Skip empty-seed worlds: GetMenuWorld/GetEditorWorld use new World("menu"/"editor", "") — forcing a
            // seed there hijacks (and breaks) the menu-background preview. Real new worlds always arrive with a
            // non-empty seed (GetCreateWorld → GenerateSeed()), so this still forces every genuine new world.
            if (string.IsNullOrEmpty(forced) || __instance == null ||
                string.IsNullOrEmpty(__instance.m_seedName) || __instance.m_seedName == forced) return;
            int newSeed = StringExtensionMethods.GetStableHashCode(forced);
            Plugin.Log.LogWarning(
                $"════════ PT SEED OVERRIDE ════════ new world forced to seed \"{forced}\" (hash {newSeed:X8}) " +
                $"from pt cfg [Debug] seed= — typed seed \"{__instance.m_seedName}\" ({__instance.m_seed:X8}) ignored. " +
                $"Only affects NEW worlds; existing saves keep their seed. Remove the cfg line to restore normal. ═════════");
            __instance.m_seedName = forced;
            __instance.m_seed     = newSeed;
        }
    }

    // Demand-gate: make ZoneSystem.SpawnZone wait for our SDF the same way it already waits for the async
    // heightmap (IsTerrainReady → return false → retry next tick). First time a Full/Ghost zone is generated,
    // if our carve isn't cached we kick it off (background) and skip — ZoneSystem retries until it's ready, then
    // SpawnZone runs with surfH present so PlaceVegetation (and location snapping) conform to the voxel surface.
    // No racing ring, no worker-count balancing: worker count is pure throughput (ghost-ring fill speed).
    [HarmonyPatch]
    static class SpawnZonePrefetchGate
    {
        static MethodBase? TargetMethod() =>
            typeof(ZoneSystem).GetMethod("SpawnZone", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo? _isGen =
            typeof(ZoneSystem).GetMethod("IsZoneGenerated", BindingFlags.NonPublic | BindingFlags.Instance);
        // Per zone: when we first held it back (any state) and when the prefetcher could first actually carve it.
        // Measured in real time, not retries: during world load the game retries spawn-area zones much faster than
        // the prefetcher can work (locations not cached yet), so a retry cap ran out at load → ~600-800 zones a
        // session fell back to vanilla veg/location placement on vanilla heights.
        static readonly Dictionary<(int, int), (float first, float ready, bool warned)> _waits = new();
        // Stall-WARNING thresholds only (the gate never releases a zone early):
        const float GiveUpSec  = 20f;    // coarse prefetch (no bake workers): since the prefetcher became able to carve
        // With the bake workers running, a queued zone is just waiting its (nearest-first) turn — a flat deadline gave
        // up on the whole outer ring of a new world (measured: every give-up 6-9 zones out). Only a carve that is
        // actually IN a worker's hands this long counts as stuck (worst measured carve: 142s).
        const float StallSec    = 300f;
        const float QueueBackstopSec = 1200f;   // never wedge a queued zone forever (e.g. workers all stuck)
        const float BackstopSec = 180f;  // from the first hold, only while the prefetcher still can't work: never wedge a zone forever

        static bool Prefix(ZoneSystem __instance, Vector2s zoneID, ZoneSystem.SpawnMode mode,
                           out GameObject root, ref bool __result)
        {
            root = null;
            // Corridor data being built/loaded/awaited: hold EVERY zone spawn (any mode, generated or not — its heightmap
            // would be skinned by Voxheim and carved synchronously on this thread, waiting on the network). Valheim
            // retries next tick, so the main thread never waits. Applies on dedicated servers too (the prefetch gate below
            // doesn't run there). Ends when the build/load/transfer finishes.
            // Server: only zones it hasn't generated yet (those run its vegetation carve). Client: every zone (Voxheim
            // carves any zone it skins on the main thread).
            bool srvGenerated = ZNet.instance != null && ZNet.instance.IsDedicated() && _isGen != null && (bool)_isGen.Invoke(__instance, new object[] { zoneID })!;
            if (Plugin.CorridorHold && !srvGenerated) { Plugin.NoteHold($"zone {zoneID.x},{zoneID.y}"); __result = false; return false; }
            {   // login hold: the zones around where the player will appear wait for their full-res bake, generated or not
                var (lox, loz) = ZonePrefetcher.ZoneOrigin(zoneID.x, zoneID.y);
                if (LoginBakeHold.Holds(lox, loz)) { __result = false; return false; }
            }
            if (!ZonePrefetcher.Active) return true;                        // feature off (or dedicated server) → vanilla, no gating
            if (mode != ZoneSystem.SpawnMode.Full && mode != ZoneSystem.SpawnMode.Ghost) return true;
            if (_isGen != null && (bool)_isGen.Invoke(__instance, new object[] { zoneID })!) return true;  // already generated → don't block revisits

            // Voxheim sets its scale when the first zone activates, and Carve does nothing until the scale is
            // known, so on a new world nothing could be carved before the gate let a zone through (deadlock until
            // the backstop). Voxheim's scale is the zone Heightmap's m_scale: read it from the zone prefab here.
            if (Plugin._scale == null || Plugin._scale.Value <= 0f)
            {
                var hm = __instance.m_zonePrefab != null ? __instance.m_zonePrefab.GetComponentInChildren<Heightmap>() : null;
                if (hm != null && hm.m_scale > 0f)
                {
                    Plugin._scale = hm.m_scale;
                    Plugin.Log.LogInfo($"[ProceduralTerrain] scale resolved to {hm.m_scale} from the zone prefab (before any zone activated)");
                }
            }
            var (ox, oz) = ZonePrefetcher.ZoneOrigin(zoneID.x, zoneID.y);
            // Dungeon interiors / out-of-world zones (world-coord ~1e6) are NOT PT surface terrain. Don't gate or
            // prefetch them — otherwise they flood the FIFO queue with slow live-carves and starve real near-play
            // zones until they time out to vanilla (the dedi "no terrain/veg/locations" bug). Pass straight through.
            if (ZonePrefetcher.IsFarZone(ox, oz))
            {
                if ((++ZonePrefetcher.FarZonesSkipped) % 500 == 1)
                    Plugin.Log.LogInfo($"[PT-prefetch] skipping far/dungeon zone ({ox},{oz}) — not gated/prefetched (total skipped={ZonePrefetcher.FarZonesSkipped}).");
                return true;
            }
            var key = (zoneID.x, zoneID.y);
            if (ZonePrefetcher.IsReady(ox, oz) || Plugin.HasBakedZone(ox, oz)) { _waits.Remove(key); return true; }   // carved or baked → proceed (Generate serves the bake)

            float now = Time.realtimeSinceStartup;
            // Ready = locations cached, player present, and the corridor warm-up finished (on a new world it builds
            // for ~60s and carves wait on it). World generation itself can hold zones for 100s+ before any of this.
            bool canWork = Plugin._locationsCached && !Plugin._corridorWarmBusy;
            if (!_waits.TryGetValue(key, out var w)) w = (now, float.NaN, false);
            if (canWork && float.IsNaN(w.ready)) w.ready = now;
            float waited = float.IsNaN(w.ready) ? 0f : now - w.ready;
            bool rolling = canWork && RollingBake.Urgent(ox, oz);              // bake workers carve it full-res, nearest first
            double inHand = rolling ? RollingBake.ActiveSecFor(ox, oz) : -1;
            // NEVER give up: a zone let through before its carve exists gets vanilla placement, and its vegetation then
            // carves on this thread (measured 33s → every client's RPC timed out). A slow/stuck carve shows as a held
            // zone + this warning, never as wrong terrain or a frozen server.
            bool stalled = rolling ? (inHand >= StallSec || waited >= QueueBackstopSec)
                                   : (waited >= GiveUpSec || (float.IsNaN(w.ready) && now - w.first >= BackstopSec));
            if (stalled && !w.warned)
            {
                w.warned = true;
                Plugin.Log.LogWarning($"[PT-prefetch] gate still holding zone ({ox},{oz}) after {now - w.first:F0}s ({waited:F0}s since carving was possible{(rolling ? $", {(inHand < 0 ? "still queued" : $"in a worker {inHand:F0}s")}" : ", coarse prefetch")}) — not releasing.");
            }
            _waits[key] = w;
            ZonePrefetcher.Request(ox, oz);   // coarse carve too, so Voxheim never live-carves it on the main thread; the bake's full-res version follows
            __result = false;                                               // not spawned → ZoneSystem retries next tick
            return false;
        }
    }

    [HarmonyPatch]
    static class PlaceVegetationPatch
    {
        static MethodBase? TargetMethod() =>
            typeof(ZoneSystem).GetMethod("PlaceVegetation",
                BindingFlags.NonPublic | BindingFlags.Instance);

        static int _vegLog, _vegDiag;
        // Per-biome tree-density multiplier: temporarily scale the shared ZoneVegetation m_min/m_max for the
        // zone's biome during this PlaceVegetation call, then restore. Non-destructive (map unchanged, just more
        // instances placed). Trees only (TreeBase). Main-thread only.
        struct VegStash { public ZoneSystem.ZoneVegetation v; public float min, max, fMax, gRad, tilt, rtilt, mtilt; public bool inForest; public int gMin, gMax; }
        static readonly List<VegStash> _vegDensityStash = new();
        static void RestoreVegDensity()
        {
            if (_vegDensityStash.Count == 0) return;
            foreach (var s in _vegDensityStash)
            {
                s.v.m_min = s.min; s.v.m_max = s.max; s.v.m_forestTresholdMax = s.fMax;
                s.v.m_inForest = s.inForest; s.v.m_groupSizeMin = s.gMin; s.v.m_groupSizeMax = s.gMax; s.v.m_groupRadius = s.gRad; s.v.m_chanceToUseGroundTilt = s.tilt; s.v.m_randTilt = s.rtilt; s.v.m_maxTilt = s.mtilt;
            }
            _vegDensityStash.Clear();
        }
        static bool Prefix(Vector3 zoneCenterPos)
        {
            PtPerf.VegT0 = System.Diagnostics.Stopwatch.GetTimestamp();   // span start → closed in Postfix
            if (_vegLog < 20) { _vegLog++; Plugin.Log.LogInfo($"[PT-veg] PlaceVegetation zone({zoneCenterPos.x:F0},{zoneCenterPos.z:F0}) disableVeg={Plugin._disableVegetation} conform={Plugin._vegetationConform} maxTilt={Plugin._vegMaxTilt:F0} surfHcache={Plugin._surfHCache.Count}zones"); }
            if (Plugin._disableVegetation) return false;   // skip entirely
            Plugin._inVegPlacement = true;                 // scope the GetGroundData postfix to this call
            RestoreVegDensity();                           // guard: undo any leftover from a missed postfix
            Plugin._vegMaxTiltEff = Plugin._vegMaxTilt;            // default conform params to the globals; per-biome override below
            Plugin._vegSupportRadiusEff = Plugin._vegSupportRadius;
            var wg = WorldGenerator.instance; var zs = ZoneSystem.instance;
            // ON-DEMAND CARVE: conform reads _surfHCache, populated by the carve. The prefetch gate normally
            // guarantees that ordering, but with prefetch off (or not yet reached) PlaceVegetation runs before the
            // carve → surfH MISS → no conform. So carve THIS zone now (grid-less, like the prefetcher; bake-HIT is
            // fast) if it isn't cached — making conform independent of prefetch. (Carve doesn't re-enter SpawnZone.)
            if (wg != null && Plugin._vegetationConform)
            {
                float vs = Plugin.ActiveScale();
                var (vox, voz) = Plugin.ZoneOriginFromWorld(zoneCenterPos.x, zoneCenterPos.z, vs);
                bool haveSurf; lock (Plugin._surfHCache) haveSurf = Plugin._surfHCache.ContainsKey((vox, voz));
                if (!haveSurf && ZonePrefetcher.IsFarZone(vox, voz)) { }   // dungeon interiors: not PT terrain, nothing to conform to
                else if (!haveSurf && ZonePrefetcher.Active)
                {
                    // the gate only lets a zone through once it's carved/baked, so this is a bug, not a slow path:
                    // never carve on the main thread (a cold carve here froze the server 33s). Vanilla ground for this zone.
                    Plugin.Log.LogError($"[PT-veg] zone ({vox},{voz}) reached vegetation placement with no carved surface — not carving on the main thread; vanilla ground.");
                }
                else if (!haveSurf)   // prefetch off by config: the on-demand carve is the only way to conform
                {
                    Plugin.EnsureBakeLoaded();
                    var (vyLo, vyHi) = Plugin.ComputeYBoundsPublic(vox, voz, 64, vs, wg);
                    // Pass the scale EXPLICITLY: on a headless server Voxheim may never have set s_scale (Generate
                    // is skipped), so Carve's internal scale resolve would early-return and never carve.
                    try { Plugin.Carve(null, vox, voz, 64, vyLo, vyHi, vs); }
                    catch (Exception e) { Plugin.Log.LogWarning($"[PT-veg] on-demand carve ({vox},{voz}) failed: {e.Message}"); }
                    if (_vegLog <= 20)
                    {
                        bool nowHave; lock (Plugin._surfHCache) nowHave = Plugin._surfHCache.ContainsKey((vox, voz));
                        Plugin.Log.LogInfo($"[PT-veg] on-demand carve ({vox},{voz}) scale={vs:F2} → surfHCached={nowHave} cacheN={Plugin._surfHCache.Count}");
                    }
                }
            }
            if (wg != null && zs != null && zs.m_vegetation != null && Plugin._vegByBiome.Count > 0)
            {
                var biome = wg.GetBiome(zoneCenterPos.x, zoneCenterPos.z);
                if (Plugin._vegByBiome.TryGetValue(biome, out var ov))
                {
                    if (ov.conformMaxTilt >= 0f) Plugin._vegMaxTiltEff = ov.conformMaxTilt;        // per-biome conform slope-reject
                    if (ov.supportRadius  >= 0f) Plugin._vegSupportRadiusEff = ov.supportRadius;   // per-biome footprint support radius
                    float mult = ov.density <= 0f ? 1f : ov.density;
                    foreach (var veg in zs.m_vegetation)
                    {
                        if (veg == null || !veg.m_enable || (veg.m_biome & biome) == 0) continue;
                        if (veg.m_prefab == null || veg.m_prefab.GetComponentInChildren<TreeBase>() == null) continue;  // trees only
                        if (_vegDiag < 40) { _vegDiag++; Plugin.Log.LogInfo($"[PT-veg] biome={biome} tree='{veg.m_name}' inForest={veg.m_inForest} forestThr=[{veg.m_forestTresholdMin:F2},{veg.m_forestTresholdMax:F2}] min/max={veg.m_min:F0}/{veg.m_max:F0} grp={veg.m_groupSizeMin}-{veg.m_groupSizeMax}"); }
                        _vegDensityStash.Add(new VegStash { v = veg, min = veg.m_min, max = veg.m_max, fMax = veg.m_forestTresholdMax,
                                                            inForest = veg.m_inForest, gMin = veg.m_groupSizeMin, gMax = veg.m_groupSizeMax, gRad = veg.m_groupRadius, tilt = veg.m_chanceToUseGroundTilt, rtilt = veg.m_randTilt, mtilt = veg.m_maxTilt });
                        veg.m_min *= mult; veg.m_max *= mult;
                        if (ov.inForest)         veg.m_inForest = true;                        // force forest-gated → clusters by GetForestFactor
                        if (ov.forestMax >= 0f)  veg.m_forestTresholdMax = ov.forestMax;        // tight band → dense cores only
                        else if (ov.widen != 0f && veg.m_inForest) veg.m_forestTresholdMax += ov.widen;
                        if (ov.groupSize > 0)    { veg.m_groupSizeMin = ov.groupSize; veg.m_groupSizeMax = ov.groupSize; }  // fat clumps
                        if (ov.groupRadius >= 0f) veg.m_groupRadius = ov.groupRadius;
                        if (ov.tiltInherit >= 0f) veg.m_chanceToUseGroundTilt = ov.tiltInherit;   // trees lean to the conform normal
                        if (ov.randTilt >= 0f)    veg.m_randTilt = ov.randTilt;                   // random extra lean (deg) regardless of ground
                        if (ov.maxTilt  >= 0f)    veg.m_maxTilt  = ov.maxTilt;                    // raise so ground-tilt isn't clamped short
                    }
                }
            }
            return true;
        }
        // runs once per zone at generation, SDF ready (gate) → place additional cave content (rung 2 POC)
        static void Postfix(Vector3 zoneCenterPos, ZoneSystem.SpawnMode mode, List<GameObject> spawnedObjects)
        {
            PtPerf.VegMs += PtPerf.MsSince(PtPerf.VegT0);   // prefix→here = veg placement (vanilla instantiate + our conform)
            Plugin._inVegPlacement = false;
            RestoreVegDensity();                           // restore the scaled m_min/m_max
            long _tcave = System.Diagnostics.Stopwatch.GetTimestamp();
            try { Plugin.PlaceCaveContent(zoneCenterPos, mode, spawnedObjects); }
            catch (Exception e) { Plugin.Log.LogWarning($"[PT-cave] PlaceCaveContent threw: {e.Message}"); }
            PtPerf.CaveMs += PtPerf.MsSince(_tcave);
            if (Plugin._vegViz && spawnedObjects != null)
                try { VegVizRealTrees(spawnedObjects); } catch { }
        }

        // Draw one line per ACTUALLY-placed object, coloured by how far its trunk sits from the SDF surface —
        // this IS the clip metric. green=on-surface, blue=floating, red=buried(overhang clip), grey=surfH miss.
        static void VegVizRealTrees(List<GameObject> objs)
        {
            float s = Plugin.ActiveScale();
            var cleared = new HashSet<(int, int)>();
            foreach (var go in objs)
            {
                if (go == null) continue;
                // Only trees — skip rocks/bushes/pickables so lines correspond to the big visible items.
                if (go.GetComponentInChildren<TreeBase>() == null) continue;
                Vector3 p = go.transform.position;
                var (ox, oz) = Plugin.ZoneOriginFromWorld(p.x, p.z, s);
                if (cleared.Add((ox, oz))) DebugViz.BeginZone(ox, oz);   // replace stale lines when a zone re-places veg
                // Same probe the real gate uses → viz and placement can never disagree.
                Color col; Vector3 nrm = Vector3.up;
                if (!Plugin.TrySurfaceConform(p.x, p.z, Plugin._vegMaxTiltEff, out float sh, out Vector3 n, out bool reject))
                    col = Color.grey;                                        // surfH miss (zone not carved)
                else
                {
                    nrm = n;
                    float dy = p.y - sh;
                    col = reject ? Color.red                                 // tilt/support fail → gate drops it
                        : (Mathf.Abs(dy) <= 0.5f ? Color.green               // on surface
                        : (dy > 0f ? Color.cyan : Color.yellow));            // cyan=floating, yellow=buried
                }
                DebugViz.AddToZone(ox, oz, new[] { p, p + nrm * 1.3f }, col, 0.15f);
            }
        }
    }

    // Vanilla vegetation placement samples the 2.5D heightmap via GetGroundData (it raycasts a collider with a
    // Heightmap component — our voxel mesh has none). So trees land at heightmap height/normal, blind to our 3D
    // terrain: under overhangs (trunk into earth above) and on voxel walls (gentle heightmap normal passes the
    // tilt gate). Scoped to PlaceVegetation, we rewrite the sampled point to the voxel surface + voxel normal so
    // vanilla's own altitude/tilt gates do the right thing, and hard-reject anything steeper than vegMaxTilt.
    [HarmonyPatch]
    static class GetGroundDataConformPatch
    {
        static MethodBase? TargetMethod() =>
            typeof(ZoneSystem).GetMethod("GetGroundData",
                BindingFlags.Public | BindingFlags.Instance);

        static int _diag;
        static void Postfix(ref Vector3 p, ref Vector3 normal)
        {
            if (Plugin.CampGround(ref p, ref normal)) return;               // fuling camp buildings: the location surface
            if (!Plugin._inVegPlacement) return;                             // only instrument/act during veg placement
            bool diag = _diag < 60;
            // Vanilla-height biomes (e.g. Mistlands, light-touch): leave vanilla's heightmap point untouched so base
            // veg places on the vanilla ground and ignores PT-added geometry (arches). The snap patch below handles
            // snap-to-solid veg. Cheap biome lookup, scoped to veg placement.
            if (Plugin._vegByBiome.Count > 0 && WorldGenerator.instance != null
                && Plugin._vegByBiome.TryGetValue(WorldGenerator.instance.GetBiome(p.x, p.z), out var vov0) && vov0.vanillaHeight)
                return;
            if (!Plugin._vegetationConform)
            {
                if (diag) { _diag++; Plugin.Log.LogInfo($"[PT-veg] CONFORM-DISABLED (vegetationConform=false) at ({p.x:F0},{p.z:F0}) — vanilla placement"); }
                return;
            }
            if (!Plugin.TrySurfaceConform(p.x, p.z, Plugin._vegMaxTiltEff, out float sh, out Vector3 n, out bool reject))
            {
                if (diag) { _diag++; Plugin.Log.LogInfo($"[PT-veg] surfH MISS ({p.x:F0},{p.z:F0}) → vanilla (no conform)  [cache={Plugin._surfHCache.Count} zones, want key={Plugin.SurfKeyFor(p.x, p.z)}]"); }
                return;   // zone not carved yet → leave vanilla
            }
            float oldY = p.y;
            p.y = sh;                                                        // snap to the voxel surface (highest solid)
            // Reject = either averaged tilt too steep OR footprint drops away under the base (cliff-edge dangle).
            // Force a horizontal normal so vanilla's own tilt gate drops the tree; otherwise orient to the slope.
            normal = reject ? new Vector3(1f, 0f, 0f) : n;

            // DUNE TREE-CULL: dunes are wind-scoured sand → thin the trees. Cull probability scales with dune height
            // (DeltaAt is ~0 off dunes / on calderas, so this only touches actual dunes). Deterministic by position.
            if (!reject && Plugin._duneTreeCull > 0f)
            {
                float dune = DunesHeightmap.DeltaAt(p.x, p.z, WorldGenerator.instance);
                if (dune > 2f)
                {
                    float cullP = Plugin._duneTreeCull * Mathf.Clamp01((dune - 2f) / 14f);   // 0 at 2m dune → full by ~16m
                    uint hh = (uint)(Mathf.RoundToInt(p.x) * 73856093) ^ (uint)(Mathf.RoundToInt(p.z) * 19349663) ^ 0x9E3779B9u;
                    hh ^= hh >> 13; hh *= 2246822519u; hh ^= hh >> 16;
                    if ((hh & 0xFFFFFF) / 16777215f < cullP) { normal = new Vector3(1f, 0f, 0f);
                        if (diag) { _diag++; Plugin.Log.LogInfo($"[PT-veg] DUNE-CULL ({p.x:F0},{p.z:F0}) dune={dune:F1} p={cullP:F2}"); } }
                }
            }
            if (diag) { _diag++; Plugin.Log.LogInfo($"[PT-veg] CONFORM ({p.x:F0},{p.z:F0}) snapY {oldY:F1}→{sh:F1} n.y={n.y:F2} {(reject ? "REJECT" : "keep")}"); }
        }
    }

    // Step 2 of veg placement: m_snapToStaticSolid veg (e.g. Mistlands rocks) re-snaps onto a physical collider AFTER
    // GetGroundData. PT's carved mesh IS a collider, so rocks would snap up onto arches even when the conform above
    // deferred to the heightmap. In vanilla-height biomes, if the collider hit is above the vanilla ground (= it's our
    // PT geometry, not real ground), decline the snap → the rock falls back to the heightmap point. No arch awareness
    // needed: "above the vanilla heightmap" is exactly "on something PT added."
    [HarmonyPatch]
    static class StaticSolidVanillaHeightPatch
    {
        static MethodBase? TargetMethod() =>
            typeof(ZoneSystem).GetMethod("GetStaticSolidHeight",
                BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(Vector3), typeof(float).MakeByRefType(), typeof(Vector3).MakeByRefType() }, null);

        static void Postfix(Vector3 p, ref bool __result, ref float height)
        {
            if (!__result || !Plugin._inVegPlacement || Plugin._vegByBiome.Count == 0) return;
            var wg = WorldGenerator.instance; if (wg == null) return;
            if (!Plugin._vegByBiome.TryGetValue(wg.GetBiome(p.x, p.z), out var vov) || !vov.vanillaHeight) return;
            if (height - Plugin.GroundHeight(p.x, p.z, wg) > 1.5f) __result = false;   // hit is PT geometry (above vanilla ground) → don't snap to it
        }
    }

    [HarmonyPatch]
    static class SpawnLocationPatch
    {
        static MethodBase? TargetMethod() =>
            typeof(ZoneSystem).GetMethod("SpawnLocation",
                BindingFlags.NonPublic | BindingFlags.Instance);

        // The ONE placement height (spawn patch + pt_surfcmp report): composed top surface minus bury depth.
        internal static float PlacementY(string? prefab, Vector3 pos, WorldGenerator wg, out float bury)
        {
            bury = prefab != null && Plugin._buryByHash.Count > 0
                ? Plugin.BuryDepth(StringExtensionMethods.GetStableHashCode(prefab), pos) : 0f;
            return Plugin.LocationSurfaceY(pos.x, pos.z, wg) - bury;
        }

        static void Prefix(ZoneSystem.ZoneLocation location, ref Vector3 pos, ZoneSystem.SpawnMode mode)
        {
            ScriptProf.LocBegin(location?.m_prefabName);
            // Client mode = spawning from a LocationProxy whose position the placing peer already conformed (vanilla's
            // CreateLocationProxy saves the pos this prefix set). That saved Y is the decision; recomputing it here
            // duplicated it (measured: ~74% of client location-spawn time) and could disagree with the placer.
            if (mode == ZoneSystem.SpawnMode.Client) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { PrefixBody(location, ref pos); } finally { ScriptProf.LocAdd(3, PtPerf.MsSince(t0)); }
        }
        static void PrefixBody(ZoneSystem.ZoneLocation? location, ref Vector3 pos)
        {
            var wg = WorldGenerator.instance;
            if (wg == null) return;
            if (!Plugin._conformLocations) return;                   // off → pure vanilla Y (XZ never changes either way)
            // Conform the prefab onto the composed top surface (UP and DOWN — so a ruin drops INTO a caldera bowl), minus
            // its bury depth ([Location] bury; 0 for unlisted types). COMPOSED ONLY: the piece heights are saved by
            // whichever peer generates the zone, and every peer must agree on them — the bake / live carve differ per
            // peer (a dedicated server has no bake loaded and its live carve is coarse), composed is the same everywhere.
            pos.y = PlacementY(location?.m_prefabName, pos, wg, out float bury);
            const string src = "composed";
            if (Plugin.Verbose) Plugin.Log.LogInfo($"[PT-locplace] {location?.m_prefabName} ({pos.x:F0},{pos.z:F0}) y={pos.y:F1} src={src}{(bury > 0f ? $" bury={bury:F1}" : "")}");
        }

        static void Postfix(ZoneSystem.ZoneLocation location, Vector3 pos, ZoneSystem.SpawnMode mode, List<GameObject> spawnedGhostObjects)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { LocWatch.AfterSpawn(location, pos, mode, spawnedGhostObjects); } catch (Exception e) { Plugin.Log.LogWarning($"[PT-locwatch] {e.Message}"); }
            ScriptProf.LocAdd(4, PtPerf.MsSince(t0));
        }
    }

} // namespace ProceduralTerrain
