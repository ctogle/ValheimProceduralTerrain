using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace ProceduralTerrain
{
    public partial class Plugin
    {
        // ── Type lookup ───────────────────────────────────────────────────────────
        internal static Type? FindType(string typeName, string assemblyName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                if (asm.GetName().Name == assemblyName)
                {
                    var t = asm.GetType(typeName);
                    if (t != null) return t;
                }
            return null;
        }

        // ── Delegate compilation ──────────────────────────────────────────────────
        static bool BuildDelegates()
        {
            var zoneT = FindType("Voxheim.Unity.VoxelZone", "Voxheim");

            _scaleField = zoneT?.GetField("s_scale",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (_scaleField == null) Log.LogWarning("[ProceduralTerrain] s_scale not found, will assume 1.");

            // Voxheim 0.1.7: skinning is async (worker pump + CompleteWorkerSkin); FinishSkinNow is gone
            // and Unskin() DestroyImmediate's the VoxelZone. Hot-reload = Unskin then the static Skin(hmap),
            // which re-adds a VoxelZone, Activates, and enqueues it (s_pendingZones) so the worker finishes it.
            _skinMethod          = zoneT?.GetMethod("Skin",
                BindingFlags.NonPublic | BindingFlags.Static);
            _unskinMethod        = zoneT?.GetMethod("Unskin",
                BindingFlags.NonPublic | BindingFlags.Instance);
            _hmapField           = zoneT?.GetField("_hmap",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (_skinMethod          == null) Log.LogWarning("[ProceduralTerrain] Skin(Heightmap) not found — hot-reload will not work.");
            if (_unskinMethod        == null) Log.LogWarning("[ProceduralTerrain] Unskin not found — hot-reload will not work.");
            if (_hmapField           == null) Log.LogWarning("[ProceduralTerrain] _hmap field not found — hot-reload will not work.");

            _zoneOriginX = zoneT?.GetField("_originX", BindingFlags.NonPublic | BindingFlags.Instance);
            _zoneOriginZ = zoneT?.GetField("_originZ", BindingFlags.NonPublic | BindingFlags.Instance);
            if (_zoneOriginX == null || _zoneOriginZ == null)
                Log.LogWarning("[ProceduralTerrain] Zone origin fields missing.");

            _locationInstancesField =
                typeof(ZoneSystem).GetField("m_locationInstances",
                    BindingFlags.NonPublic | BindingFlags.Instance) ??
                typeof(ZoneSystem).GetField("m_locationInstances",
                    BindingFlags.Public    | BindingFlags.Instance);
            if (_locationInstancesField == null)
                Log.LogWarning("[ProceduralTerrain] m_locationInstances not found — location protection off.");

            return true;
        }

        // ── Brick-blit writer ─────────────────────────────────────────────────────
        // Full-res volumetric terrain fills ~85% of a zone's voxels, so Generate was doing ~240k per-voxel
        // VoxelField.Set calls (each a brick dictionary lookup) ≈ 13ms/zone → stutter. Voxheim's field is 16³
        // bricks; a column's Y-run touches the same brick for 16 consecutive voxels. This caches the current
        // brick and writes straight to it via the public Brick.Set, doing the dictionary lookup only on the
        // first voxel of each brick (routed through Field.Set so the brick is created with the correct
        // background + min/maxY bookkeeping). Brick tracking is off during baseline build, so the direct
        // writes are equivalent to Field.Set. Falls back to Field.Set if the _bricks field can't be reflected.
        internal sealed class BrickWriter
        {
            static FieldInfo _bricksFI;
            static bool _resolved;
            readonly Voxheim.Core.VoxelField _field;
            readonly Dictionary<Voxheim.Core.Int3, Voxheim.Core.Brick> _bricks;
            Voxheim.Core.Brick _cur;
            int _kx, _ky, _kz;
            bool _have;
            internal BrickWriter(Voxheim.Core.VoxelField field)
            {
                _field = field;
                if (!_resolved)
                {
                    _bricksFI = typeof(Voxheim.Core.VoxelField).GetField("_bricks", BindingFlags.NonPublic | BindingFlags.Instance);
                    _resolved = true;
                    if (_bricksFI == null) Log.LogWarning("[ProceduralTerrain] VoxelField._bricks not found — brick-blit disabled, using per-voxel Set.");
                }
                _bricks = _bricksFI?.GetValue(field) as Dictionary<Voxheim.Core.Int3, Voxheim.Core.Brick>;
            }
            public void Set(int wx, int wy, int wz, sbyte v)
            {
                if (_bricks == null) { _field.Set(new Voxheim.Core.Int3(wx, wy, wz), v); return; }
                int kx = wx >> 4, ky = wy >> 4, kz = wz >> 4;
                if (!_have || kx != _kx || ky != _ky || kz != _kz)
                {
                    _have = _bricks.TryGetValue(new Voxheim.Core.Int3(kx, ky, kz), out _cur);
                    _kx = kx; _ky = ky; _kz = kz;
                }
                if (_have && _cur != null) { _cur.Set(wx & 0xF, wy & 0xF, wz & 0xF, v); return; }
                // Brick doesn't exist yet: let Field.Set create it (background + bookkeeping), then cache it.
                _field.Set(new Voxheim.Core.Int3(wx, wy, wz), v);
                _have = _bricks.TryGetValue(new Voxheim.Core.Int3(kx, ky, kz), out _cur);
                _kx = kx; _ky = ky; _kz = kz;
            }
        }

        // ── Groundwork overlay ────────────────────────────────────────────────────
        // Patches the pad columns of a procedural (baked or live) zone with the groundworked surface. The
        // footprint is where the groundworked height differs from PURE vanilla (location protection guarantees
        // those columns are vanilla-clean in the bake, so overwriting them loses no procedural detail). Per-column
        // heightfield SDF — cheap (no dense eikonal, no stutter). Cached per zone (built once from the cached gw).
        internal sealed class GroundworkOverlay
        {
            readonly int _w;
            readonly float _scale;
            readonly bool[] _ovr;
            readonly float[] _h;     // groundworked height per owned column
            internal GroundworkOverlay(int w, float scale, bool[] ovr, float[] h)
            { _w = w; _scale = scale; _ovr = ovr; _h = h; }
            public bool IsOverride(int ci, int ri) => _ovr[ci * _w + ri];
            public sbyte Sample(int ci, int ri, int wy)
                => ToSDFByte((wy - _h[ci * _w + ri]) * _scale, _scale);
        }

        internal static GroundworkOverlay BuildGroundworkOverlay(
            Voxheim.Core.HeightGrid gw, Voxheim.Core.HeightGrid van, int width, float scale, int extLo, int bh,
            int ox, int oz, WorldGenerator wg)
        {
            var ovr = new bool[width * width];
            var h   = new float[width * width];
            bool conform = Plugin._conformLocations && wg != null;

            // context.Heights (gw) is PT-polluted & INCONSISTENT between zones: it's vanilla+modifier in some, composed+
            // modifier in others (PT writes its surface into m_heights). Detect the base ONCE PER ZONE (the pollution is
            // per-zone) by majority vote over columns — per-column detection flips at the vanilla↔composed midpoint and
            // makes a discontinuity RING at the location edge. One base per zone → no intra-zone flip.
            bool composedBased = false;
            // The REAL top surface (bake top crossing → this zone's live carve → ComposedSurfaceHeight, which was
            // measured 1-13 m off). Same source order as SpawnLocationPatch, so pad and location agree.
            static float Real(float x, float z, WorldGenerator w)
                => Plugin.TryGetBakeSurfaceY(x, z, out float y) || Plugin.TrySampleSurfaceY(x, z, out y) ? y : Plugin.ComposedSurfaceHeight(x, z, w);
            if (conform)
            {
                int vanVotes = 0, compVotes = 0;
                for (int ci = 0; ci < width; ci++)
                for (int ri = 0; ri < width; ri++)
                {
                    float wx = (ox + ci) * scale, wz = (oz + ri) * scale;
                    float composed = Real(wx, wz, wg), gwv = gw[ci, ri];
                    if (Math.Abs(gwv - van[ci, ri]) <= Math.Abs(gwv - composed)) vanVotes++; else compVotes++;
                }
                composedBased = compVotes > vanVotes;
            }

            for (int ci = 0; ci < width; ci++)
            for (int ri = 0; ri < width; ri++)
            {
                int idx = ci * width + ri;
                float gwv = gw[ci, ri], vanilla = van[ci, ri];
                if (conform)
                {
                    // pure location modifier against the zone's base, applied to composed: composed-based → pad=gw (no
                    // double); vanilla-based → pad=composed+modifier (lifted onto the macro surface).
                    float wx = (ox + ci) * scale, wz = (oz + ri) * scale;
                    float composed = Real(wx, wz, wg);
                    float modifier = gwv - (composedBased ? composed : vanilla);
                    bool isPad = Math.Abs(modifier) > 0.05f;
                    ovr[idx] = isPad;
                    if (!isPad) { h[idx] = gwv; continue; }
                    // Vanilla flattening BLENDS the base toward the location's Y (gw = lerp(base, target, w)), and the
                    // location now sits on the real surface, so target = Real(location centre). Recover w and blend the
                    // REAL surface toward target by the same amount: inside the pad = exactly the location's Y, edges
                    // fade into PT. (Adding the raw modifier to the real surface counted the lift twice: measured
                    // +1-2.6 m around the spawn temple.) No nearby location / degenerate target → old additive rule.
                    float pb = composedBased ? composed : vanilla;
                    float target = float.NaN, bestD = float.MaxValue;
                    foreach (var (lp, extR) in Plugin._locationPositions)
                    {
                        float dx = lp.x - wx, dz = lp.y - wz, d = dx * dx + dz * dz, reach = extR * 2f + Plugin.LocFadeR;
                        if (d < bestD && d <= reach * reach) { bestD = d; target = Real(lp.x, lp.y, wg); }
                    }
                    if (!float.IsNaN(target) && Math.Abs(target - pb) > 0.25f)
                    {
                        float w = Mathf.Clamp01((gwv - pb) / (target - pb));
                        h[idx] = composed + (target - composed) * w;
                    }
                    else h[idx] = composed + modifier;
                }
                else
                {
                    // STATUS QUO (unchanged): pad = the groundworked surface where it differs from the vanilla base.
                    bool isPad = Math.Abs(gwv - vanilla) > 0.05f;
                    ovr[idx] = isPad;
                    h[idx]   = gwv;
                }
            }
            return new GroundworkOverlay(width, scale, ovr, h);
        }
    }

    // ── Harmony patches ───────────────────────────────────────────────────────────

    // DEBUG: hide Valheim's distant TerrainLod heightmap meshes. They render a low-detail terrain surface
    // at the vanilla height out to ~2400m, which cuts through the view when inspecting voxel caves/features
    // from under/inside the terrain. When _hideLodMeshes is set, skip Update (no rebuild) and SetActive(false)
    // the existing lod heightmaps. Toggle off + relaunch to restore.
    [HarmonyPatch(typeof(TerrainLod), "Update")]
    static class TerrainLodHidePatch
    {
        static bool _hidden;   // transition tracking so we re-show when surfacing

        static void SetAll(TerrainLod inst, bool active)
        {
            if (Traverse.Create(inst).Field("m_heightmaps").GetValue() is System.Collections.IList hms)
                foreach (var o in hms)
                {
                    var hm = Traverse.Create(o).Field("m_heightmap").GetValue<Heightmap>();
                    if (hm != null && hm.gameObject.activeSelf != active) hm.gameObject.SetActive(active);
                }
        }

        static bool Prefix(TerrainLod __instance)
        {
            // Hide when manually forced OR when the player is underground (auto). Dynamic: re-show on surfacing.
            bool hide = Plugin._hideLodMeshes || (Plugin._lodUnderground && Plugin._playerUnderground);
            if (hide)
            {
                if (!_hidden) { SetAll(__instance, false); _hidden = true; }
                return false;   // skip the normal update so meshes aren't rebuilt/re-shown
            }
            if (_hidden) { SetAll(__instance, true); _hidden = false; }   // surfaced → restore
            return true;        // normal LOD update
        }
    }

    [HarmonyPatch]
    static class VoxelZoneDestroyPatch
    {
        static MethodBase? TargetMethod()
        {
            var t = Plugin.FindType("Voxheim.Unity.VoxelZone", "Voxheim");
            return t?.GetMethod("OnDestroy", BindingFlags.NonPublic | BindingFlags.Instance);
        }

        static void Postfix(object __instance)
        {
            if (Plugin._zoneOriginX == null || Plugin._zoneOriginZ == null) return;
            int ox = (int)Plugin._zoneOriginX.GetValue(__instance)!;
            int oz = (int)Plugin._zoneOriginZ.GetValue(__instance)!;
            string key = $"{ox},{oz}";
            Plugin._sdfCache.TryRemove(key, out _);
            lock (Plugin._surfHCache) Plugin._surfHCache.Remove((ox, oz));
        }
    }

    // ── Voxheim IVoxelBaselineGenerator ──────────────────────────────────────────
    sealed class PTGenerator : Voxheim.Core.IVoxelBaselineGenerator
    {
        public string Id       => "com.ctogle.procedural_terrain";
        public string Revision => "1";
        static int _floorGapN;

        public void Generate(Voxheim.Core.VoxelBaselineContext context, Voxheim.Core.VoxelBaselineBuilder builder)
        {
            int ox    = context.OriginX;
            int oz    = context.OriginZ;
            int width = context.Width;

            string zoneKey = $"{ox},{oz}";
            Plugin._voxScan[(ox, oz)] = (context.InitialScanLo, context.InitialScanHi);   // pt_rangediff
            Plugin.EnsureBakeLoaded();
            bool haveCache = Plugin._sdfCache.TryGetValue(zoneKey, out var c);
            // GC correlation: did serving this zone trigger a collection? (gen0 = churn, gen2 = big pause)
            int _gc0 = GC.CollectionCount(0), _gc1 = GC.CollectionCount(1), _gc2 = GC.CollectionCount(2);
            bool _genThisZone = !haveCache;
            double carveMs = 0, gwMs = 0;
            double lcMs = 0, ybMs = 0, cvMs = 0;   // carveMs = lcMs + ybMs + cvMs (+ ~0 between them)

            // Carve/read a PURELY PROCEDURAL baseline — identical for baked and live. Carve internally
            // serves a bake HIT (PopulateSparseFromBake) or carves live; either way the result has NO
            // location groundwork. Groundwork is a distinct live overlay applied below.
            if (!haveCache)
            {
                long _tc0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // Assert PT's OWN vertical bounds (ComputeYBounds tracks the COMPOSED surface incl. heightmap modes),
                // unioned with Voxheim's vanilla-based InitialScan so we only ever widen. builder.IncludeY below then
                // meshes the full range PT emits → no caldera rim clipping / per-zone seam steps.
                int scanLo = context.InitialScanLo, scanHi = context.InitialScanHi;
                var wgb = WorldGenerator.instance;
                if (wgb != null)
                {
                    // Build the location cache / corridor graph BEFORE computing bounds — the caldera's site seeding
                    // needs it, and Carve only builds it later (inside Carve), so the FIRST zones would otherwise see
                    // no caldera here, under-size the extent, then clip once the column loop carves the caldera.
                    long _tlc = System.Diagnostics.Stopwatch.GetTimestamp();
                    Plugin.BuildLocationCache();
                    long _tyb = System.Diagnostics.Stopwatch.GetTimestamp();
                    int ptLo, ptHi;
                    if (Plugin.WillServeFromBake(ox, oz, width, out ptLo, out ptHi)) Plugin._ybSplit = "skipped(bake)";
                    else (ptLo, ptHi) = Plugin.ComputeYBoundsPublic(ox, oz, width, context.Heights.Scale, wgb);
                    long _tyb1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    lcMs = (_tyb - _tlc) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    ybMs = (_tyb1 - _tyb) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    // No union with Voxheim's scan any more: Carve builds the field on PT's canonical range (same as
                    // the bake). Outside it the bake/serve continuation applies (solid below, air above).
                    scanLo = ptLo; scanHi = ptHi;
                }
                // heightGrid = null: base ground = GroundHeight (vanilla base, procedural) — the SAME as the bake. Passing
                // context.Heights (= m_heights: base + TerrainModifiers + sometimes PT's own surface write, depending on
                // whether vanilla Regenerate ran since) made live ≠ baked and could stack isoform on PT's own surface.
                // Modifier pads are handled by the groundwork overlay below, on both paths.
                long _tcv = System.Diagnostics.Stopwatch.GetTimestamp();
                try { Plugin.Carve(null, ox, oz, width, scanLo, scanHi, context.Heights.Scale, null, context.Floor.Y); }
                catch (Exception e) { Plugin.Log.LogError($"[PT] Carve ({ox},{oz}): {e.Message}"); return; }
                cvMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tcv) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                carveMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tc0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (carveMs > 3.0) Plugin.Log.LogDebug($"[PT-load] Carve ({ox},{oz}) = {carveMs:F2}ms (live/unbaked)");
                if (!Plugin._sdfCache.TryGetValue(zoneKey, out c)) return;
            }

            // Groundwork overlay (distinct LIVE step): the groundworked surface = context.Heights (vanilla's complete
            // mod-applied heightmap); vanGrid = the pre-modifier base. Patched columns (where they differ = the
            // location pads) emit the groundworked surface instead of PT's procedural terrain.
            Voxheim.Core.HeightGrid gwGrid = null, vanGrid = null;
            if (Plugin._applyGroundwork)
            {
                long _tgw0 = System.Diagnostics.Stopwatch.GetTimestamp();
                gwGrid = BuildGroundworkedHeights(context, out int nmods, out vanGrid);
                if (gwGrid == null || nmods == 0) { gwGrid = null; }
                gwMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tgw0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }

            builder.SetFloor(context.Floor);
            builder.IncludeY(c.extLo, c.extLo + c.bh - 1);
            if (context.Floor.Y < c.extLo && System.Threading.Interlocked.Increment(ref _floorGapN) <= 20)
                Plugin.Log.LogWarning($"[PT-floorgap] zone({ox},{oz}) voxheimFloor={context.Floor.Y} < carveExtLo={c.extLo}: [{context.Floor.Y},{c.extLo}) is outside PT's field (served as Voxheim default = air)");
            if (c.extLo + c.bh - 1 > context.InitialScanHi + 5)
                Plugin.Log.LogDebug($"[PT-bounds] zone({ox},{oz}) voxScan=[{context.InitialScanLo},{context.InitialScanHi}] carveExt=[{c.extLo},{c.extLo + c.bh - 1}] bh={c.bh} — widened above voxScan");

            // Sparse consume: Carve stored only the deviating band per column (the rest is served by the
            // SolidFloorRule default). Replay the runs — EXCEPT columns under location groundwork, which are
            // re-emitted from the groundworked surface, eikonal-redistanced for the pad rim (see ApplyGroundworkOverlay).
            int floorY = context.Floor.Y;
            float scale = context.Heights.Scale;
            Plugin.GroundworkOverlay gw = gwGrid != null
                ? Plugin.BuildGroundworkOverlay(gwGrid, vanGrid, width, scale, c.extLo, c.bh, ox, oz, WorldGenerator.instance)
                : null;
            int ovCols = 0;
            long _tSet0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int setCount = 0;
            // Brick-blit writer: caches the current 16³ brick so a column's contiguous Y-run writes go straight
            // to the brick array, skipping the per-voxel dictionary lookup that dominated Field.Set at full res.
            var bw = new Plugin.BrickWriter(builder.Field);

            for (int ci = 0; ci < width; ci++)
            for (int ri = 0; ri < width; ri++)
            {
                int wx = ox + ci, wz = oz + ri;
                if (gw != null && gw.IsOverride(ci, ri))
                {
                    for (int wy = c.extLo; wy < c.extLo + c.bh; wy++)
                    {
                        sbyte d = gw.Sample(ci, ri, wy);
                        if (d == 127 && wy >= floorY) continue;
                        if (d == -127 && wy < floorY) continue;
                        bw.Set(wx, wy, wz, d);
                        setCount++;
                    }
                    ovCols++;
                    continue;
                }
                int col = ci * c.width + ri;
                int len = c.colLen[col];
                if (len == 0) continue;
                int start = c.colStart[col], off = c.colOff[col];
                for (int k = 0; k < len; k++)
                {
                    int wy = c.extLo + start + k;
                    sbyte d = c.band[off + k];
                    // Skip voxels that already match Voxheim's SolidFloorRule default (solid below floorY, air above) —
                    // the prefetch carve stores them (it ran with no voxelFloorY, so the band keeps solid-below-surface),
                    // and Setting them is redundant. (bogey: "visits all of em.. skip the solid ones there".)
                    if (d == 127 && wy >= floorY) continue;
                    if (d == -127 && wy < floorY) continue;
                    bw.Set(wx, wy, wz, d);
                    setCount++;
                }
            }
            double setMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _tSet0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (gwGrid != null) Plugin.Log.LogDebug($"[PT-conform] zone ({ox},{oz}) groundwork overlay: override columns={ovCols}");
            if (setMs > 2.0) Plugin.Log.LogDebug($"[PT-load] Field.Set zone ({ox},{oz}) = {setMs:F2}ms set={setCount} ({width}x{width}x{c.bh})");
            int d0 = GC.CollectionCount(0) - _gc0, d1 = GC.CollectionCount(1) - _gc1, d2 = GC.CollectionCount(2) - _gc2;
            if (d0 > 0 || d1 > 0 || d2 > 0)
                Plugin.Log.LogDebug($"[PT-gc] zone ({ox},{oz}) load triggered GC: gen0+{d0} gen1+{d1} gen2+{d2}  (gen={_genThisZone})");
            // HITCH quantifier: one LogInfo line only when a zone's main-thread serve cost blows the frame budget,
            // with the breakdown so the cause is unambiguous (carve = bake-decode/live-carve, gw = groundwork,
            // set = Field.Set blit, live = was it unbaked, gen2 = big GC pause). Flat = hitch is outside PT.
            // Feed the frame watchdog, SPLIT so we can tell what prefetch could actually move off-thread:
            // carve (prefetch-addressable) vs set=Field.Set blit (unconditional, prefetch can't help) vs gw.
            PtPerf.CarveMs += carveMs;
            PtPerf.GwMs    += gwMs;
            PtPerf.SetMs   += setMs;

            // ── m_heights write (surface-of-truth): push PT's top surface into the vanilla Heightmap so 2D
            // consumers (FarLands' capture, the minimap, anything reading Heightmap.GetWorldHeight) inherit the
            // REAL surface instead of vanilla — removing the need for bespoke bridges. worldY = m_heights[i] +
            // transform.position.y, so we store (surfaceY - baseY). Uses the live surfH (TrySampleSurfaceY) = the
            // exact surface real content conforms to. The voxel field regenerates from the ABSOLUTE bake, so this
            // write never feeds back into PT's own generation (base-fill decouple pending for the unbaked path).
            //
            // OUTPUT, not input: nothing in PT's generation reads this back, so we QUEUE it for the main-thread pump
            // (Plugin.Update) rather than doing the Unity calls (FindHeightmap/transform/SetHeight — all main-thread-
            // only) here. That lifts the last main-thread dependency out of Generate so it can run on the worker
            // thread; the write itself still happens on the main thread, just no longer inside the worker-bound path.
            // Enqueue carries the zone center (not the context, which may be worker-owned) and is thread-safe either
            // way. _surfHCache is already populated by Carve above, so the deferred write samples the same surface.
            Plugin.EnqueueHeightmapWrite(context.CenterX, context.CenterY, context.CenterZ);

            // [0.0.3 diag] per-ZONE serve cost (not frame-aggregated → immune to the PtPerf/HitchMonitor frame-order
            // skew). This runs inside Voxheim's main-thread Activate phase, so a fat line here IS the `activate` hitch.
            // Logs only zones that blow the budget, with the split so we can see bake-decode vs groundwork vs blit,
            // and whether the zone was live-carved (bake miss) vs served from the bake.
            double serveMs = carveMs + gwMs + setMs;
            if (serveMs > 6.0)
                Plugin.Log.LogInfo($"[PT-serve] zone ({ox},{oz}) = {serveMs:F1}ms  carve={carveMs:F1}[loccache={lcMs:F1} ybounds={ybMs:F1}({Plugin._ybSplit}) carve={cvMs:F1}({Plugin._carvePreSplit ?? "no bake path"})] gw={gwMs:F1} set={setMs:F1}  live={_genThisZone} src={(_genThisZone ? Plugin._lastCarveSrc : "sdfCache(prefetch)")} gc2+{d2}");
        }

        // Write PT's top surface into the zone's vanilla Heightmap.m_heights so 2D consumers inherit it.
        // worldY(vertex) = m_heights[idx] + hmap.transform.position.y  →  m_heights[idx] = surfaceY - baseY.
        // Main-thread only (FindHeightmap/transform/SetHeight). Drained from Plugin.Update via the write queue.
        internal static void WritePtSurfaceToHeightmap(Vector3 center)
        {
            try
            {
                var hm = Heightmap.FindHeightmap(center);
                if (hm == null) return;
                int w = hm.m_width, num = w + 1;         // m_heights is private; write via public SetHeight(x,y,h)
                var tp = hm.transform.position;
                float half = w * hm.m_scale * 0.5f;
                int wrote = 0;
                for (int yy = 0; yy < num; yy++)
                for (int xx = 0; xx < num; xx++)
                {
                    float wx = tp.x - half + xx * hm.m_scale;
                    float wz = tp.z - half + yy * hm.m_scale;
                    if (Plugin.TrySampleSurfaceY(wx, wz, out float sh))
                    { hm.SetHeight(xx, yy, sh - tp.y); wrote++; }   // raw m_heights value; worldY = this + tp.y
                }
                // Record this zone as "PT's lift is now in FarLands' captured base" — the RELIABLE gate the
                // FarLands delta needs (vs FarLands' own PlayerEdited, which lied for captured wilderness).
                int zx = Mathf.FloorToInt((tp.x + 32f) / 64f), zz = Mathf.FloorToInt((tp.z + 32f) / 64f);
                Plugin._ptHeightmapWritten.TryAdd((zx, zz), 1);
                if ((++_mhWriteN) % 25 == 1)
                    Plugin.Log.LogInfo($"[PT-mheights] wrote {wrote}/{num * num} verts into Heightmap at ({tp.x:F0},{tp.z:F0}) (base={tp.y:F1})");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[PT-mheights] write failed: {e.Message}"); }
        }
        static int _mhWriteN;

        // Groundworked surface = context.Heights = hmap.m_heights = vanilla's COMPLETE ApplyModifiers result (every
        // location mod, incl. dungeon-generated, guaranteed present by Voxheim's POI departure barrier). A base
        // reference (the heightmap's pre-modifier heights) tells us which columns a location changed (the pads).
        // No gather, no templates, no rotation, no re-carve, no race — we read vanilla's own answer.
        internal static Voxheim.Core.HeightGrid BuildGroundworkedHeights(Voxheim.Core.VoxelBaselineContext context, out int nmods, out Voxheim.Core.HeightGrid vanillaGrid)
            => BuildGroundworkedFromContext(context, out nmods, out vanillaGrid);

        static System.Reflection.FieldInfo _hmBuildDataField;   // Heightmap.m_buildData (private) → base heights, free
        internal static Voxheim.Core.HeightGrid BuildGroundworkedFromContext(
            Voxheim.Core.VoxelBaselineContext context, out int nmods, out Voxheim.Core.HeightGrid vanillaGrid)
        {
            nmods = 0; vanillaGrid = null;
            int width = context.Width; float scale = context.Scale;
            var center = new Vector3(context.CenterX, context.CenterY, context.CenterZ);
            // Base reference = the SAME Heightmap's pre-modifier heights (m_buildData.m_baseHeights). Voxheim already
            // built it; PT's m_heights surface-write never touches m_buildData, so it stays pure vanilla base. Free —
            // no RequestTerrainSync. Fall back to a sync build only if the heightmap/build-data isn't ready yet.
            // Off-thread-safe source first: BaseHeightsCache is filled by a postfix on vanilla Heightmap.Generate
            // (main thread), so Generate needn't touch Unity here. FindHeightmap is kept ONLY as a main-thread
            // fallback; off the main thread a miss goes straight to RequestTerrainSync.
            IList<float> baseHeights = null;
            if (BaseHeightsCache.TryGet(context.CenterX, context.CenterZ, (width + 1) * (width + 1), out var cachedBase))
            { baseHeights = cachedBase; BaseHeightsCache.Hits++; }
            else if (System.Threading.Thread.CurrentThread.ManagedThreadId == Plugin._mainThreadId)
            {
                BaseHeightsCache.Misses++;
                var hmap = Heightmap.FindHeightmap(center);
                if (hmap != null && hmap.m_width == width)
                {
                    _hmBuildDataField ??= typeof(Heightmap).GetField("m_buildData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (_hmBuildDataField?.GetValue(hmap) is HeightmapBuilder.HMBuildData bdLocal && bdLocal.m_baseHeights != null)
                        baseHeights = bdLocal.m_baseHeights;
                }
            }
            else BaseHeightsCache.Misses++;
            if ((BaseHeightsCache.Hits + BaseHeightsCache.Misses) % 100 == 1)
                Plugin.Log.LogInfo($"[PT-basecache] hits={BaseHeightsCache.Hits} misses={BaseHeightsCache.Misses} size={BaseHeightsCache.Count}");
            if (baseHeights == null)
            {
                var hmb = HeightmapBuilder.instance; var wg = WorldGenerator.instance;
                if (hmb == null || wg == null) return null;
                HeightmapBuilder.HMBuildData bd;
                try { bd = hmb.RequestTerrainSync(center, width, scale, false, wg); }
                catch (Exception e) { Plugin.Log.LogError($"[PT] gwFromCtx base: {e.Message}"); return null; }
                if (bd == null || bd.m_baseHeights == null) return null;
                baseHeights = bd.m_baseHeights;
            }
            var van = new Voxheim.Core.HeightGrid(width, scale, System.Linq.Enumerable.ToArray(baseHeights));   // pure vanilla base
            var gw  = context.Heights;                                                         // mod-applied surface
            int diffs = 0;
            for (int ci = 0; ci < width; ci++)
            for (int ri = 0; ri < width; ri++)
                if (Math.Abs(gw[ci, ri] - van[ci, ri]) > 0.05f) diffs++;
            nmods = diffs;
            vanillaGrid = van;
            if (diffs == 0) return null;   // no location changed this zone
            if ((++Plugin._gwCalls) % 50 == 1)
                Plugin.Log.LogInfo($"[PT-gwctx] zone@({context.CenterX:F0},{context.CenterZ:F0}) padCols={diffs} (groundwork straight from the heightmap)");
            return gw;
        }

    }

    // Vanilla base heights per heightmap, captured on the main thread so Generate can read them from any thread
    // (Voxheim's client VoxelBaselineContext has HeadlessBaseline=null, so the context can't supply them).
    // Base heights are a pure function of WorldGenerator + center → never stale; entries drop on Heightmap.OnDestroy.
    // Key = rounded world center XZ (Voxheim's context CenterX/Z = the same heightmap transform position).
    internal static class BaseHeightsCache
    {
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), float[]> _map = new();
        internal static int Hits, Misses;
        internal static int Count => _map.Count;
        static (int, int) Key(float x, float z) => (Mathf.RoundToInt(x), Mathf.RoundToInt(z));

        internal static bool TryGet(float x, float z, int expectLen, out float[] heights)
            => _map.TryGetValue(Key(x, z), out heights) && heights.Length == expectLen;

        static FieldInfo _bd, _lod;

        [HarmonyPatch(typeof(Heightmap), "Generate")]
        static class GeneratePatch
        {
            static void Postfix(Heightmap __instance, bool __result)
            {
                if (!__result) return;
                _lod ??= AccessTools.Field(typeof(Heightmap), "m_isDistantLod");
                if (_lod != null && (bool)_lod.GetValue(__instance)) return;   // distant-LOD tiles aren't voxel zones
                _bd ??= AccessTools.Field(typeof(Heightmap), "m_buildData");
                if (_bd?.GetValue(__instance) is HeightmapBuilder.HMBuildData bd && bd.m_baseHeights != null)
                {
                    var p = __instance.transform.position;
                    _map[Key(p.x, p.z)] = bd.m_baseHeights.ToArray();
                }
            }
        }

        [HarmonyPatch(typeof(Heightmap), "OnDestroy")]
        static class DestroyPatch
        {
            static void Prefix(Heightmap __instance)
            {
                var p = __instance.transform.position;
                _map.TryRemove(Key(p.x, p.z), out _);
            }
        }
    }

} // namespace ProceduralTerrain
