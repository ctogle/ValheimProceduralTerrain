using System;
using System.Collections.Generic;

namespace ProceduralTerrain
{
    // ── pt_nbrcheck ──────────────────────────────────────────────────────────────────────────────────────────────
    // Is the neighbour-field reuse exact, and is a fresh carve even repeatable? For each zone, at full bake res, four
    // carves, each capturing the post-blur (pre-island) float field:
    //   F1 fresh;  RF fill-only reuse (the production path: setup runs, raw field taken);  RE early reuse (setup
    //   skipped — disabled in production);  F2 fresh again.  Each is compared with F1.
    // Leaves the live caches alone (only this zone's own entries are touched, and its served SDF is restored).
    public partial class Plugin
    {
        static string Short(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return "n/a";
            long diff = 0; for (int k = 0; k < a.Length; k++) if (a[k] != b[k] && !(float.IsNaN(a[k]) && float.IsNaN(b[k]))) diff++;
            return diff == 0 ? "SAME" : $"diff={diff}";
        }
        static void NbrCheckRun(int cox, int coz, int n)
        {
            const int W = 64;
            try
            {
                _coarseOverrideXZ = _bakeCoarseXZ; _coarseOverrideY = _bakeCoarseY;
                _forceFreshCarve = true; _captureField = true;
                var wg = WorldGenerator.instance; float s = ActiveScale();
                int half = n / 2;
                for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    int ox = cox + (i - half) * W, oz = coz + (j - half) * W;
                    if (ZonePrefetcher.IsFarZone(ox, oz)) continue;
                    var (yLo, yHi) = ComputeYBoundsPublic(ox, oz, W, s, wg);
                    string key = $"{ox},{oz}";
                    _sdfCache.TryGetValue(key, out var savedSdf);

                    List<(string label, ulong hash)>? lastSteps = null; string? lastLocs = null;
                    float[] Run(int kind, out bool reused, out double ms)   // 0 fresh, 1 fill-only reuse, 2 early reuse
                    {
                        NeighborFieldCache.Remove(ox, oz);
                        if (kind != 0) ComputeZoneFaceCache(ox, oz, W, yLo, yHi);   // what EnsureFixpoint does for a neighbour
                        _noNbrReuse = kind == 0; _nbrEarlyReuse = kind == 2; _nbrFillOnly = kind == 1; _capField = null;
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        try { Carve(null, ox, oz, W, yLo, yHi); }
                        finally { _noNbrReuse = false; _nbrEarlyReuse = false; _nbrFillOnly = false; NeighborFieldCache.Remove(ox, oz); }
                        lastSteps = _capStepHashes == null ? null : new List<(string, ulong)>(_capStepHashes);
                        lastLocs = _capLocsStr;
                        ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        reused = _lastCarveNbReused;
                        return _capField;
                    }
                    var F1 = Run(0, out _, out var m1); var stepsF1 = lastSteps; var locsF1 = lastLocs;
                    var RF = Run(1, out var rf, out var m2);
                    var RE = Run(2, out var re, out var m3);
                    var F2 = Run(0, out _, out var m4); var stepsF2 = lastSteps;
                    Log.LogInfo($"[PT-nbrcheck] ({ox},{oz}) location radii F1: {locsF1}");
                    Log.LogInfo($"[PT-nbrcheck] ({ox},{oz}) location radii F2: {lastLocs}");
                    {
                        string sd;
                        if (stepsF1 == null || stepsF2 == null) sd = "n/a";
                        else
                        {
                            int nS = Math.Min(stepsF1.Count, stepsF2.Count), first = -1;
                            for (int q = 0; q < nS; q++) if (stepsF1[q].label != stepsF2[q].label || stepsF1[q].hash != stepsF2[q].hash) { first = q; break; }
                            if (first < 0 && stepsF1.Count == stepsF2.Count) sd = $"all {nS} setup steps SAME";
                            else if (first < 0) sd = $"step count differs ({stepsF1.Count} vs {stepsF2.Count})";
                            else sd = $"FIRST DIVERGENT step #{first}: F1='{stepsF1[first].label}' F2='{stepsF2[first].label}' (previous: '{(first > 0 ? stepsF1[first - 1].label : "-")}'); F1 steps=[{string.Join(" ", stepsF1.ConvertAll(x => x.label))}]";
                        }
                        Log.LogInfo($"[PT-nbrcheck] ({ox},{oz}) setup steps F1 vs F2: {sd}");
                    }

                    // Bisect "first carve differs": (a) a fresh carve on a brand-new thread (all [ThreadStatic] scratch
                    // zeroed, global caches warm); (b) on this thread, clear one global cache group, then carve fresh.
                    float[] OnNewThread()
                    {
                        float[] r = null;
                        var t = new System.Threading.Thread(() =>
                        {
                            try
                            {
                                _coarseOverrideXZ = _bakeCoarseXZ; _coarseOverrideY = _bakeCoarseY;
                                _forceFreshCarve = true; _captureField = true; _noNbrReuse = true;
                                Carve(null, ox, oz, W, yLo, yHi); r = _capField;
                            }
                            catch (Exception e) { Log.LogWarning($"[PT-nbrcheck] new-thread carve failed: {e.Message}"); }
                        }) { IsBackground = true, Name = "PTNbrCheckT" };
                        t.Start(); t.Join();
                        return r;
                    }
                    var NT = OnNewThread();
                    var groups = new (string name, Action clear)[] {
                        ("heightCache",     () => _heightCache.Clear()),
                        ("vanillaHeight",   () => VanillaHeight.Clear()),
                        ("gradCache",       () => ZoneGradCache.Clear()),
                        ("composedSurf",    () => ClearComposedSurfCache()),
                        ("surfH",           () => { lock (_surfHCache) _surfHCache.Clear(); }),
                        ("canalRoutes",     () => ClearCanalRouteCache()),
                        ("calderaPatches",  () => CalderaHeightmap.ClearCache()),
                        ("faceCache",       () => _zoneFaceCache.Clear()),
                    };
                    var sb = new System.Text.StringBuilder();
                    foreach (var g in groups)
                    {
                        try { g.clear(); } catch (Exception e) { sb.Append($" {g.name}=clear-failed({e.Message})"); continue; }
                        var X = Run(0, out _, out _);
                        sb.Append($"  {g.name}: vsF1 {Short(X, F1)} vsF2 {Short(X, F2)}");
                    }
                    if (savedSdf != null) _sdfCache[key] = savedSdf; else _sdfCache.TryRemove(key, out _);
                    Log.LogInfo($"[PT-nbrcheck] ({ox},{oz}) new-thread: vsF1 {Short(NT, F1)} vsF2 {Short(NT, F2)}  | F2 vs fill/early: {Short(RF, F2)} / {Short(RE, F2)}");
                    Log.LogInfo($"[PT-nbrcheck] ({ox},{oz}) cleared one at a time, then fresh carve:{sb}");

                    string Cmp(float[] X)
                    {
                        if (F1 == null || X == null || X.Length != F1.Length) return "n/a";
                        long same = 0, flips = 0; float maxD = 0;
                        for (int k = 0; k < F1.Length; k++)
                        {
                            if (F1[k] == X[k] || (float.IsNaN(F1[k]) && float.IsNaN(X[k]))) { same++; continue; }
                            if ((F1[k] < 0f) != (X[k] < 0f)) flips++;
                            float d = Math.Abs(F1[k] - X[k]); if (d > maxD) maxD = d;
                        }
                        return same == F1.Length ? "IDENTICAL" : $"DIFF equal={same}/{F1.Length} flips={flips} max|d|={maxD:G4}";
                    }
                    Log.LogInfo($"[PT-nbrcheck] ({ox},{oz}) vs fresh#1:  fresh#2 {Cmp(F2)}  |  fill-reuse(used={rf}) {Cmp(RF)}  |  early-reuse(used={re}) {Cmp(RE)}  |  ms fresh/fill/early/fresh={m1:F0}/{m2:F0}/{m3:F0}/{m4:F0}");
                }
                Log.LogInfo($"[PT-nbrcheck] DONE around ({cox},{coz})");
            }
            catch (Exception e) { Log.LogWarning($"[PT-nbrcheck] failed: {e}"); }
            finally { _coarseOverrideXZ = 0; _coarseOverrideY = 0; _forceFreshCarve = false; _captureField = false; _noNbrReuse = false; _nbrEarlyReuse = false; _capField = null; _capSolid = null; }
        }
    }
}
