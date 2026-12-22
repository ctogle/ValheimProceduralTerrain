using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // pt_frameprof [seconds] — where does a frame go?
    //  1. Phase split per frame: fixed (FixedUpdate scripts+physics), update scripts, late, render (LateUpdate end →
    //     end of frame = camera/render CPU incl. blocking on the render thread), and "other" (rest of the frame:
    //     present/vsync/GPU wait + engine work before Update).
    //  2. Per-method cost of EVERY MonoBehaviour Update/LateUpdate/FixedUpdate in every loaded game/mod assembly
    //     (Harmony-patched only while the profile runs), grouped by assembly and by type.
    internal static class FrameProf
    {
        static readonly Dictionary<MethodBase, long> _ticks = new();
        static readonly Dictionary<MethodBase, int> _calls = new();
        static Harmony? _h;
        static bool _running;

        internal static void Start(float seconds, Terminal? ctx)
        {
            if (_running) { ctx?.AddString("[PT] frameprof already running"); return; }
            _running = true;
            var go = new GameObject("PT_FrameProf");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Early>();
            go.AddComponent<Late>();
            var runner = go.AddComponent<Runner>();
            runner.StartCoroutine(runner.Run(seconds, ctx));
        }

        // ── per-method timing ──
        static readonly Stopwatch _sw = Stopwatch.StartNew();
        static void Pre(out long __state) => __state = _sw.ElapsedTicks;
        static void Post(long __state, MethodBase __originalMethod)
        {
            long d = _sw.ElapsedTicks - __state;
            _ticks.TryGetValue(__originalMethod, out var t); _ticks[__originalMethod] = t + d;
            _calls.TryGetValue(__originalMethod, out var c); _calls[__originalMethod] = c + 1;
            if (d > _topTicks) { _topTicks = d; _top = __originalMethod; }
            _frameTicks.TryGetValue(__originalMethod, out var ft); _frameTicks[__originalMethod] = ft + d;
        }
        // Single most expensive patched method call in the current frame (reset each frame) — names the culprit of a spike.
        static long _topTicks; static MethodBase? _top;
        // Per-method time in the CURRENT frame; folded into _spikeTicks when the frame is a spike (>25ms).
        static readonly Dictionary<MethodBase, long> _frameTicks = new();
        static readonly Dictionary<MethodBase, long> _spikeTicks = new();

        static int PatchAll()
        {
            _h = new Harmony("com.ctogle.pt.frameprof");
            var pre = new HarmonyMethod(typeof(FrameProf).GetMethod(nameof(Pre), BindingFlags.NonPublic | BindingFlags.Static));
            var post = new HarmonyMethod(typeof(FrameProf).GetMethod(nameof(Post), BindingFlags.NonPublic | BindingFlags.Static));
            int n = 0;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string an = asm.GetName().Name;
                if (an.StartsWith("Unity") || an.StartsWith("System") || an.StartsWith("mscorlib") || an.StartsWith("Mono")
                    || an.StartsWith("MMHOOK") || an == "0Harmony" || an.StartsWith("BepInEx") || asm.IsDynamic) continue;
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
                foreach (var t in types)
                {
                    if (t == null || t.IsGenericTypeDefinition || t.ContainsGenericParameters || t == typeof(Early) || t == typeof(Late) || t == typeof(Runner)) continue;
                    bool mb; try { mb = typeof(MonoBehaviour).IsAssignableFrom(t); } catch { continue; }
                    if (!mb) continue;
                    foreach (var name in new[] { "Update", "LateUpdate", "FixedUpdate" })
                    {
                        MethodInfo? m;
                        try { m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null); }
                        catch { continue; }
                        if (m == null || m.IsAbstract || m.GetMethodBody() == null) continue;
                        try { _h.Patch(m, pre, post); n++; } catch { }
                    }
                }
            }
            return n;
        }

        // ── phase timestamps (ms) ──
        static double Now => _sw.ElapsedTicks * 1000.0 / Stopwatch.Frequency;
        static double _fixStart = -1, _fixSum, _updStart, _updEnd, _lateStart, _lateEnd;
        static bool _inFixed;

        [DefaultExecutionOrder(-32000)]
        sealed class Early : MonoBehaviour
        {
            void FixedUpdate() { _fixStart = Now; }
            void Update() { if (_fixStart >= 0) { _fixStart = -1; } _updStart = Now; }
            void LateUpdate() { _lateStart = Now; }
        }
        [DefaultExecutionOrder(32000)]
        sealed class Late : MonoBehaviour
        {
            void FixedUpdate() { if (_fixStart >= 0) _fixSum += Now - _fixStart; }
            void Update() { _updEnd = Now; }
            void LateUpdate() { _lateEnd = Now; }
        }

        sealed class Runner : MonoBehaviour
        {
            internal IEnumerator Run(float seconds, Terminal? ctx)
            {
                double t0 = Now;
                int patched = PatchAll();
                double patchMs = Now - t0;
                _ticks.Clear(); _calls.Clear(); _spikeTicks.Clear(); _frameTicks.Clear();
                double spUpd = 0, spLate = 0, spFix = 0;
                var eof = new WaitForEndOfFrame();
                yield return eof;
                double prevEof = Now, start = prevEof;
                int frames = 0, gc0 = GC.CollectionCount(0);
                var spikes = new List<(double frame, bool gc, double fix, double upd, double gap, double late, double render, double other, string top, double topMs)>();
                int over25 = 0, over50 = 0, over100 = 0, gcFrames = 0, gcOver25 = 0, gcPrev = GC.CollectionCount(0);
                double sFrame = 0, sFixed = 0, sUpd = 0, sGap = 0, sLate = 0, sRender = 0, sOther = 0, maxFrame = 0;
                while (Now - start < seconds * 1000.0)
                {
                    _fixSum = 0; _topTicks = 0; _top = null; _frameTicks.Clear();
                    yield return eof;
                    double e = Now, frame = e - prevEof;
                    double upd = _updEnd - _updStart, late = _lateEnd - _lateStart, gap = _lateStart - _updEnd, render = e - _lateEnd;
                    double other = frame - _fixSum - upd - gap - late - render;
                    sFrame += frame; sFixed += _fixSum; sUpd += upd; sGap += gap; sLate += late; sRender += render; sOther += other;
                    if (frame > maxFrame) maxFrame = frame;
                    int gcNow = GC.CollectionCount(0); bool gcHit = gcNow != gcPrev; gcPrev = gcNow;
                    if (gcHit) gcFrames++;
                    if (frame > 25) { over25++; if (gcHit) gcOver25++; }
                    if (frame > 50) over50++;
                    if (frame > 100) over100++;
                    if (frame > 25)
                    {
                        spUpd += upd; spLate += late; spFix += _fixSum;
                        foreach (var kv in _frameTicks) { _spikeTicks.TryGetValue(kv.Key, out var st); _spikeTicks[kv.Key] = st + kv.Value; }
                    }
                    if (frame > 25)
                        spikes.Add((frame, gcHit, _fixSum, upd, gap, late, render, other,
                            _top == null ? "-" : $"{_top.DeclaringType?.Name}.{_top.Name}", _topTicks * 1000.0 / Stopwatch.Frequency));
                    frames++; prevEof = e;
                }
                var sb = new System.Text.StringBuilder();
                double f = Math.Max(frames, 1);
                sb.AppendLine($"[PT-frameprof] {frames} frames over {seconds:F0}s  avg frame {sFrame / f:F1}ms ({1000.0 * f / sFrame:F1} fps) max {maxFrame:F0}ms  gc0 x{GC.CollectionCount(0) - gc0}  patched {patched} methods in {patchMs:F0}ms (profiling overhead included in script times)");
                sb.AppendLine($"[PT-frameprof] phases/frame: fixed+physics {sFixed / f:F1} | Update {sUpd / f:F1} | anim etc (Update→LateUpdate) {sGap / f:F1} | LateUpdate {sLate / f:F1} | render CPU (LateUpdate→end of frame) {sRender / f:F1} | other (present/vsync/GPU wait, engine pre-update) {sOther / f:F1}");
                double perF(long ticks) => ticks * 1000.0 / Stopwatch.Frequency / f;
                foreach (var g in _ticks.GroupBy(kv => kv.Key.DeclaringType?.Assembly.GetName().Name ?? "?").Select(g => (g.Key, ms: perF(g.Sum(kv => kv.Value)))).OrderByDescending(x => x.ms).Take(12))
                    sb.AppendLine($"[PT-frameprof]   asm {g.Key,-28} {g.ms,7:F2} ms/frame");
                foreach (var kv in _ticks.OrderByDescending(kv => kv.Value).Take(25))
                    sb.AppendLine($"[PT-frameprof]   {kv.Key.DeclaringType?.FullName}.{kv.Key.Name,-12} {perF(kv.Value),7:F2} ms/frame  calls/frame {_calls[kv.Key] / f:F0}");
                sb.AppendLine($"[PT-frameprof] spikes: >25ms {over25} (with a GC in-frame: {gcOver25}), >50ms {over50}, >100ms {over100}; frames containing a GC: {gcFrames}");
                sb.AppendLine("[PT-frameprof]   worst frames (ms): frame gc | fixed update anim late render other | biggest single script call");
                foreach (var x in spikes.OrderByDescending(x => x.frame).Take(20))
                    sb.AppendLine($"[PT-frameprof]   {x.frame,6:F1} {(x.gc ? "GC" : "--")} | {x.fix,5:F1} {x.upd,6:F1} {x.gap,5:F1} {x.late,5:F1} {x.render,6:F1} {x.other,6:F1} | {x.top} {x.topMs:F1}");
                // Containment check: patched per-method time inside spike frames vs the phase spans those methods run in.
                double tk(long t) => t * 1000.0 / Stopwatch.Frequency;
                double mUpd = tk(_spikeTicks.Where(kv => kv.Key.Name == "Update").Sum(kv => kv.Value));
                double mLate = tk(_spikeTicks.Where(kv => kv.Key.Name == "LateUpdate").Sum(kv => kv.Value));
                sb.AppendLine($"[PT-frameprof] SPIKE frames: Update phase {spUpd:F0}ms, patched Update methods {mUpd:F0}ms ({100 * mUpd / Math.Max(spUpd, 1e-9):F0}% covered) | LateUpdate phase {spLate:F0}ms, patched LateUpdate methods {mLate:F0}ms ({100 * mLate / Math.Max(spLate, 1e-9):F0}% covered) | fixed {spFix:F0}ms");
                sb.AppendLine("[PT-frameprof]   SPIKE-frame time by method (ms total in spike frames):");
                foreach (var kv in _spikeTicks.OrderByDescending(kv => kv.Value).Take(25))
                    sb.AppendLine($"[PT-frameprof]     {tk(kv.Value),8:F0}  {kv.Key.DeclaringType?.FullName}.{kv.Key.Name}");
                Plugin.Log.LogInfo(sb.ToString());
                // Unpatch AFTER logging: unpatching hundreds of methods can throw (IL compile error on some mod's method),
                // which used to kill the coroutine before any result was written and left _running stuck true.
                // Unpatch one method at a time so one failure doesn't leave the rest instrumented.
                int ok = 0; var bad = new List<string>();
                if (_h != null)
                    foreach (var m in _h.GetPatchedMethods().ToList())
                    {
                        try { _h.Unpatch(m, HarmonyPatchType.All, _h.Id); ok++; }
                        catch (Exception ex) { bad.Add($"{m.DeclaringType?.FullName}.{m.Name} ({ex.GetType().Name})"); }
                    }
                Plugin.Log.LogInfo($"[PT-frameprof] unpatched {ok}; failed {bad.Count}{(bad.Count > 0 ? ": " + string.Join(", ", bad) : "")}");
                ctx?.AddString($"[PT] frameprof: {sFrame / f:F1}ms/frame — Update {sUpd / f:F1}, render {sRender / f:F1}, other {sOther / f:F1}; details in log");
                _running = false;
                Destroy(gameObject);
            }
        }
    }
}

namespace ProceduralTerrain
{
    // Diagnostic: when ZNetScene can't build an object because its prefab hash isn't registered ("Missing prefab hash"),
    // log ONCE per hash where that object is, who owns it, and how many such objects exist, so it can be identified.
    [HarmonyPatch(typeof(ZNetScene), "CreateObject")]
    static class MissingPrefabProbe
    {
        static readonly HashSet<int> _seen = new();
        static void Prefix(ZNetScene __instance, ZDO zdo)
        {
            if (zdo == null) return;
            int h = zdo.GetPrefab();
            if (__instance.GetPrefab(h) != null || !_seen.Add(h)) return;
            var p = zdo.GetPosition();
            int count = 0;
            try
            {
                var all = Traverse.Create(ZDOMan.instance).Field("m_objectsByID").GetValue<Dictionary<ZDOID, ZDO>>();
                if (all != null) foreach (var z in all.Values) if (z.GetPrefab() == h) count++;
            }
            catch { }
            Plugin.Log.LogWarning($"[PT-missingprefab] hash {h}: first at ({p.x:F1}, {p.y:F1}, {p.z:F1}) uid {zdo.m_uid} owner {zdo.GetOwner()} persistent {zdo.Persistent} created {zdo.m_uid.ID}; {count} loaded ZDOs carry this hash");
        }
    }
}
