using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // [PT-clutter] — where does a slow ClutterSystem.LateUpdate (vanilla grass) go?
    // pt_frameprof measured ClutterSystem.LateUpdate as the biggest single call in most >100ms frames. This splits ONE
    // LateUpdate call into contiguous parts that sum to it:
    //   veg (GenerateVegPatch, one per patch built) = ground (GetGroundInfo: Voxheim's prefix raycast + vanilla raycast)
    //                                               + forest (WorldGenerator.GetForestFactor)
    //                                               + vegOther (Fbm, Random, Instantiate, AddInstance, ...)
    //   rest (LateUpdate minus veg: TimeoutPatches, patch-dict bookkeeping, Destroy of replaced patches, ready check)
    // Separately, inside veg: every WorldGenerator.GetBiome / GetBiomeHeight call (PT postfixes live on both) is counted
    // and timed, answering "does grass call back into PT?". rebuildAll = m_forceRebuild at entry (set by ResetGrass,
    // which Voxheim calls per zone footprint): it lifts vanilla's one-patch-per-frame limit. resets = ResetGrass calls
    // since the previous logged line.
    // Logs only calls over ThresholdMs. Always on: a few Stopwatch reads per patch sample.
    internal static class ClutterProf
    {
        const double ThresholdMs = 40.0;
        static readonly Stopwatch _sw = Stopwatch.StartNew();
        static double Ms(long t) => t * 1000.0 / Stopwatch.Frequency;

        static bool _inLate, _rebuildAll;
        [System.ThreadStatic] static bool _inVeg;   // thread-static: worker threads' GetBiome/GetForestFactor calls never count
        static long _t0, _vegT, _groundT, _forestT, _wgBiomeT, _wgHeightT;
        static int _vegN, _vegNull, _groundN, _forestN, _wgBiomeN, _wgHeightN, _resets;
        [System.ThreadStatic] static int _depthBiome, _depthHeight;
        static FieldInfo? _forceRebuild;

        internal static void Install(Harmony h)
        {
            var cs = typeof(ClutterSystem);
            _forceRebuild = AccessTools.Field(cs, "m_forceRebuild");
            HarmonyMethod P(string n, int prio) { var m = new HarmonyMethod(typeof(ClutterProf).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Static)); m.priority = prio; return m; }
            void Wrap(MethodBase? target, string pre, string post)
            {
                if (target == null) { Plugin.Log.LogWarning($"[PT-clutter] target for {pre} not found — not timed"); return; }
                h.Patch(target, prefix: P(pre, Priority.First), postfix: P(post, Priority.Last));
            }
            Wrap(AccessTools.Method(cs, "LateUpdate"), nameof(LatePre), nameof(LatePost));
            Wrap(AccessTools.Method(cs, "GenerateVegPatch"), nameof(VegPre), nameof(VegPost));
            Wrap(AccessTools.Method(cs, "GetGroundInfo"), nameof(GroundPre), nameof(GroundPost));
            // TimeoutPatches is NOT wrapped: FarLands' grass optimization ("Grass patches") steps aside when another mod
            // patches it. Its time (~0.1ms measured) is inside `rest`.
            Wrap(AccessTools.Method(typeof(WorldGenerator), nameof(WorldGenerator.GetForestFactor)), nameof(ForestPre), nameof(ForestPost));
            Wrap(AccessTools.Method(typeof(WorldGenerator), nameof(WorldGenerator.GetBiome), new[] { typeof(float), typeof(float), typeof(float), typeof(bool) }), nameof(WgBiomePre), nameof(WgBiomePost));
            Wrap(AccessTools.Method(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeHeight)), nameof(WgHeightPre), nameof(WgHeightPost));
            var reset = AccessTools.Method(cs, "ResetGrass");
            if (reset != null) h.Patch(reset,
                prefix: new HarmonyMethod(typeof(ClutterProf).GetMethod(nameof(ResetPre), BindingFlags.NonPublic | BindingFlags.Static)),
                postfix: new HarmonyMethod(typeof(ClutterProf).GetMethod(nameof(ResetPost), BindingFlags.NonPublic | BindingFlags.Static)));
            Plugin.Log.LogInfo($"[PT-clutter] installed: timer (logs LateUpdate > {ThresholdMs}ms), spread={Spread}, forceRebuild field {(_forceRebuild != null ? "found" : "MISSING")}");
        }

        // GRASS SPREAD (pt_grassspread on|off, default on). ResetGrass marks the patches it covers m_reset AND sets
        // m_forceRebuild, so the next LateUpdate rebuilds every marked patch in ONE frame (measured: 95-413 patches,
        // 40-190ms). Voxheim calls it per zone footprint (skin complete, unskin, worker republish). With spread on, the
        // postfix undoes only the m_forceRebuild that THIS call set (a pending one from ClearAll etc. is kept); the
        // m_reset marks stay, so vanilla's normal path rebuilds them one patch per frame, nearest-first (its spiral).
        // Old grass stays visible on a marked patch until it is rebuilt.
        internal static bool Spread = true;   // with budgeted nearest-first rebuild (RebuildReset). Remove if it proves useless.
        static void ResetPre(ClutterSystem __instance, out bool __state)
        {
            _resets++;
            __state = _forceRebuild != null && (bool)_forceRebuild.GetValue(__instance);
        }
        static void ResetPost(ClutterSystem __instance, bool __state)
        {
            if (Spread && !__state && _forceRebuild != null) _forceRebuild.SetValue(__instance, false);
        }

        static void LatePre(ClutterSystem __instance)
        {
            _inLate = true;
            _rebuildAll = _forceRebuild != null && (bool)_forceRebuild.GetValue(__instance);
            _vegT = _groundT = _forestT = _wgBiomeT = _wgHeightT = 0;
            _vegN = _vegNull = _groundN = _forestN = _wgBiomeN = _wgHeightN = 0;
            _t0 = _sw.ElapsedTicks;
        }
        // BUDGETED RESET REBUILD (Spread on). With m_forceRebuild undone, nothing rebuilds the m_reset patches when
        // FarLands' "Grass patches" runs the update: its tracker only builds patches that are MISSING or ENTER range
        // (decompiled FarLands GrassPatches.Tracker: _missing filled in Follow/Enter; reset marks are never re-read), so
        // a reset patch keeps its old grass until you leave and come back. So after the update we rebuild the marked
        // patches ourselves, nearest first, until RebuildBudgetMs is spent (always at least one). Replacement is in
        // place (same key → same patch count, so FarLands' tracker stays valid).
        const double RebuildBudgetMs = 2.0;
        static FieldInfo? _patchesF, _resetF, _objectsF, _distanceF, _sizeF;
        static MethodInfo? _genVeg, _freePatch, _hmReady;
        static readonly System.Collections.Generic.List<(float d, Vector2Int p)> _dirty = new();
        static int _rebuilt; static long _rebuildT;
        static void RebuildReset(ClutterSystem cs)
        {
            if (_patchesF == null)
            {
                var t = typeof(ClutterSystem);
                _patchesF = AccessTools.Field(t, "m_patches"); _distanceF = AccessTools.Field(t, "m_distance"); _sizeF = AccessTools.Field(t, "m_grassPatchSize");
                _genVeg = AccessTools.Method(t, "GenerateVegPatch"); _freePatch = AccessTools.Method(t, "FreePatch"); _hmReady = AccessTools.Method(t, "IsHeightmapReady");
                var pd = AccessTools.Inner(t, "PatchData");
                _resetF = AccessTools.Field(pd, "m_reset"); _objectsF = AccessTools.Field(pd, "m_objects");
            }
            if (_patchesF == null || _resetF == null || _objectsF == null || _genVeg == null || _freePatch == null) return;
            if (_hmReady != null && !(bool)_hmReady.Invoke(cs, null)) return;   // same gate as vanilla: no build mid heightmap rebuild
            var cam = Utils.GetMainCamera(); if (cam == null) return;
            Vector3 c = (!GameCamera.InFreeFly() && Player.m_localPlayer != null) ? Player.m_localPlayer.transform.position : cam.transform.position;
            float dist = (float)_distanceF!.GetValue(cs), size = (float)_sizeF!.GetValue(cs);
            var dict = (System.Collections.IDictionary)_patchesF.GetValue(cs);
            _dirty.Clear();
            foreach (System.Collections.DictionaryEntry e in dict)
            {
                if (!(bool)_resetF.GetValue(e.Value)) continue;
                var p = (Vector2Int)e.Key;
                float d = Utils.DistanceXZ(cs.GetVegPatchCenter(p), c);
                if (d <= dist) _dirty.Add((d, p));
            }
            if (_dirty.Count == 0) return;
            _dirty.Sort((a, b) => a.d.CompareTo(b.d));
            long t0 = _sw.ElapsedTicks;
            foreach (var (_, p) in _dirty)
            {
                if (_rebuilt > 0 && Ms(_sw.ElapsedTicks - t0) >= RebuildBudgetMs) break;
                var old = dict[p];
                var fresh = _genVeg.Invoke(cs, new object[] { p, size });
                foreach (GameObject go in (System.Collections.Generic.List<GameObject>)_objectsF.GetValue(old)) if (go != null) Object.Destroy(go);
                if (fresh == null) { ((System.Collections.Generic.List<GameObject>)_objectsF.GetValue(old)).Clear(); _resetF.SetValue(old, false); }   // barren now: keep an empty patch
                else { _freePatch.Invoke(cs, new[] { old }); dict[p] = fresh; }
                _rebuilt++;
            }
            _rebuildT += _sw.ElapsedTicks - t0;
            _sumN += _rebuilt; _sumT += _sw.ElapsedTicks - t0; if (_dirty.Count > _sumMaxBacklog) _sumMaxBacklog = _dirty.Count;
            if (_dirty[0].d < _sumNearest) _sumNearest = _dirty[0].d;
        }
        // 10 s summary of the reset rebuild (the per-frame line only logs > 40 ms frames).
        static int _sumN, _sumMaxBacklog; static long _sumT, _sumAt; static float _sumNearest = float.MaxValue;
        static void Summary()
        {
            long now = _sw.ElapsedTicks;
            if (Ms(now - _sumAt) < 10000) return;
            if (_sumN > 0) Plugin.Log.LogInfo($"[PT-clutter] 10s reset rebuild: {_sumN} patches in {Ms(_sumT):F0}ms, max backlog {_sumMaxBacklog}, nearest dirty {_sumNearest:F0}m");
            _sumAt = now; _sumN = 0; _sumT = 0; _sumMaxBacklog = 0; _sumNearest = float.MaxValue;
        }

        static void LatePost(ClutterSystem __instance)
        {
            _rebuilt = 0; _rebuildT = 0;
            if (Spread && !_rebuildAll) { try { RebuildReset(__instance); } catch (System.Exception e) { Spread = false; Plugin.Log.LogWarning($"[PT-clutter] reset rebuild failed, spread off: {e}"); } }
            Summary();
            long total = _sw.ElapsedTicks - _t0;
            _inLate = false;
            if (Ms(total) < ThresholdMs) return;
            long vegOther = _vegT - _groundT - _forestT;
            long rest = total - _vegT;
            Plugin.Log.LogInfo($"[PT-clutter] LateUpdate {Ms(total):F1}ms spread={Spread} rebuildAll={_rebuildAll} resets={_resets} ptRebuilt={_rebuilt} in {Ms(_rebuildT):F1}ms | " +
                $"veg {Ms(_vegT):F1}ms n={_vegN} (null={_vegNull}) = ground {Ms(_groundT):F1} n={_groundN} + forest {Ms(_forestT):F1} n={_forestN} + vegOther {Ms(vegOther):F1} | " +
                $"rest (incl. TimeoutPatches) {Ms(rest):F1} || inside veg: WG.GetBiome n={_wgBiomeN} {Ms(_wgBiomeT):F1}ms, WG.GetBiomeHeight n={_wgHeightN} {Ms(_wgHeightT):F1}ms");
            _resets = 0;
        }

        static void VegPre(out long __state) { __state = _sw.ElapsedTicks; _inVeg = true; }
        static void VegPost(long __state, object __result) { _inVeg = false; if (!_inLate) return; _vegT += _sw.ElapsedTicks - __state; _vegN++; if (__result == null) _vegNull++; }

        static void GroundPre(out long __state) => __state = _sw.ElapsedTicks;
        static void GroundPost(long __state) { if (!_inVeg) return; _groundT += _sw.ElapsedTicks - __state; _groundN++; }


        static void ForestPre(out long __state) => __state = _sw.ElapsedTicks;
        static void ForestPost(long __state) { if (!_inVeg) return; _forestT += _sw.ElapsedTicks - __state; _forestN++; }

        static void WgBiomePre(out long __state) { __state = _sw.ElapsedTicks; if (_inVeg) _depthBiome++; }
        static void WgBiomePost(long __state) { if (!_inVeg) return; if (--_depthBiome == 0) _wgBiomeT += _sw.ElapsedTicks - __state; _wgBiomeN++; }

        static void WgHeightPre(out long __state) { __state = _sw.ElapsedTicks; if (_inVeg) _depthHeight++; }
        static void WgHeightPost(long __state) { if (!_inVeg) return; if (--_depthHeight == 0) _wgHeightT += _sw.ElapsedTicks - __state; _wgHeightN++; }
    }
}
