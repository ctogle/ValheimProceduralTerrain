using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using UnityEngine.LowLevel;

namespace ProceduralTerrain
{
    // pt_loopprof [seconds] — accounts for 100% of main-thread wall time.
    // Unity's frame is the PlayerLoop: ~8 top-level systems (Initialization, EarlyUpdate, FixedUpdate, PreUpdate, Update,
    // PreLateUpdate, PostLateUpdate, ...) each a list of native subsystems (ScriptRunBehaviourUpdate, PhysicsFixedUpdate,
    // FinishFrameRendering, ...). We insert a timestamp marker before every subsystem and after the last one of each
    // top-level system. Each interval between consecutive markers is charged to the subsystem it covers, so the charged
    // intervals tile the timeline with no gaps: the per-frame sum equals frame wall time exactly. The interval from the
    // last marker of a frame to the first of the next (outside the PlayerLoop: present/vsync/OS) is charged to
    // "<between frames>". GC pauses land in whichever subsystem triggered them, and frames that contained a collection
    // are flagged.
    internal static class LoopProf
    {
        static bool _running;
        static PlayerLoopSystem _orig;
        static readonly List<string> _names = new();
        static long[] _acc = Array.Empty<long>();     // ticks per entry, current frame
        static int _last = -1; static long _lastT;
        static int _betweenId;
        struct Marker { }

        static PlayerLoopSystem MakeMarker(int id) => new PlayerLoopSystem
        {
            type = typeof(Marker),
            updateDelegate = () =>
            {
                long now = Stopwatch.GetTimestamp();
                if (_last >= 0) _acc[_last] += now - _lastT;
                _last = id; _lastT = now;
            }
        };

        internal static void Start(float seconds, Terminal? ctx, bool scripts = false)
        {
            if (_running) { ctx?.AddString("[PT] loopprof already running"); return; }
            _running = true;
            _names.Clear();
            _orig = PlayerLoop.GetCurrentPlayerLoop();
            var root = _orig;
            var tops = root.subSystemList.ToArray();
            int firstId = -1;
            for (int i = 0; i < tops.Length; i++)
            {
                var top = tops[i]; string tn = top.type?.Name ?? "?";
                var kids = top.subSystemList ?? Array.Empty<PlayerLoopSystem>();
                var list = new List<PlayerLoopSystem>();
                foreach (var k in kids)
                {
                    int id = _names.Count; _names.Add($"{tn}.{k.type?.Name ?? "?"}");
                    if (firstId < 0) firstId = id;
                    list.Add(MakeMarker(id)); list.Add(k);
                }
                int endId = _names.Count; _names.Add($"{tn}.<after last subsystem>");
                list.Add(MakeMarker(endId));
                top.subSystemList = list.ToArray();
                tops[i] = top;
            }
            _betweenId = _names.Count - 1;   // the very last end marker → next frame's first marker = outside the loop
            _names[_betweenId] = "<between frames: present/vsync/OS> (+ end of " + _names[_betweenId].Split('.')[0] + ")";
            root.subSystemList = tops;
            _acc = new long[_names.Count]; _last = -1;
            PlayerLoop.SetPlayerLoop(root);
            var go = new GameObject("PT_LoopProf"); UnityEngine.Object.DontDestroyOnLoad(go);
            var r = go.AddComponent<Runner>();
            if (scripts) ScriptProf.Patch();
            r.StartCoroutine(r.Run(seconds, ctx, firstId));
        }

        sealed class Runner : MonoBehaviour
        {
            internal IEnumerator Run(float seconds, Terminal? ctx, int firstId)
            {
                int n = _names.Count;
                var total = new long[n]; var spikeTot = new long[n];
                var worst = new List<(double ms, bool gc, long[] e, long[] s, Dictionary<int, (long t, int n)> p)>();
                var pTot = new Dictionary<int, (long t, int n)>();
                var sTot = new Dictionary<int, long>(); bool sc = ScriptProf.Active;
                double freq = Stopwatch.Frequency / 1000.0;
                yield return null; yield return null;
                Array.Clear(_acc, 0, n);
                long wall0 = Stopwatch.GetTimestamp();
                int frames = 0, spikes = 0, spikesGc = 0, gcPrev = GC.CollectionCount(0);
                long spikeTicks = 0, allTicks = 0;
                // Frame boundary = each Update of this component (once per frame). The accumulator holds exactly one
                // frame's worth of intervals between consecutive Updates, shifted by a constant phase — the tiling and the
                // 100% sum hold regardless of where the boundary falls.
                while ((Stopwatch.GetTimestamp() - wall0) / freq < seconds * 1000.0)
                {
                    yield return null;
                    var f = (long[])_acc.Clone(); Array.Clear(_acc, 0, n);
                    var sf = sc ? ScriptProf.TakeFrame() : Array.Empty<long>();
                    var pf = sc ? ScriptProf.TakeSpawn() : null;
                    long sum = 0; for (int i = 0; i < n; i++) { sum += f[i]; total[i] += f[i]; }
                    allTicks += sum; frames++;
                    int g = GC.CollectionCount(0); bool gc = g != gcPrev; gcPrev = g;
                    double ms = sum / freq;
                    if (ms > 25)
                    {
                        spikes++; if (gc) spikesGc++; spikeTicks += sum;
                        for (int i = 0; i < n; i++) spikeTot[i] += f[i];
                        worst.Add((ms, gc, f, sf, pf!));
                        if (pf != null) foreach (var kv in pf) { pTot.TryGetValue(kv.Key, out var v); pTot[kv.Key] = (v.t + kv.Value.t, v.n + kv.Value.n); }
                        for (int i = 0; i < sf.Length; i++) if (sf[i] > 0) { sTot.TryGetValue(i, out long t); sTot[i] = t + sf[i]; }
                        if (worst.Count > 60) { worst.Sort((a, b) => b.ms.CompareTo(a.ms)); worst.RemoveRange(30, worst.Count - 30); }
                    }
                }
                PlayerLoop.SetPlayerLoop(_orig);
                double wallMs = (Stopwatch.GetTimestamp() - wall0) / freq, accMs = allTicks / freq;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[PT-loopprof] {frames} frames, wall {wallMs / 1000:F1}s, charged {accMs / 1000:F1}s ({100 * accMs / wallMs:F1}% of wall), avg {accMs / Math.Max(frames, 1):F1}ms");
                sb.AppendLine($"[PT-loopprof] spike frames >25ms: {spikes}, {spikeTicks / freq / 1000:F1}s = {100 * spikeTicks / Math.Max(allTicks, 1):F0}% of all time; {spikesGc} of them contained a GC");
                sb.AppendLine("[PT-loopprof] ALL frames, top subsystems (ms total, % of time):");
                foreach (var i in Enumerable.Range(0, n).OrderByDescending(i => total[i]).Take(20))
                    sb.AppendLine($"[PT-loopprof]   {total[i] / freq,9:F0} {100.0 * total[i] / Math.Max(allTicks, 1),5:F1}%  {_names[i]}");
                sb.AppendLine("[PT-loopprof] SPIKE frames only (ms in spikes, % of spike time):");
                foreach (var i in Enumerable.Range(0, n).OrderByDescending(i => spikeTot[i]).Take(20))
                    sb.AppendLine($"[PT-loopprof]   {spikeTot[i] / freq,9:F0} {100.0 * spikeTot[i] / Math.Max(spikeTicks, 1),5:F1}%  {_names[i]}");
                if (sc)
                {
                    sb.AppendLine($"[PT-loopprof] SPIKE frames, top scripts by self time (ms in spikes, % of spike time; {ScriptProf.Count} methods patched):");
                    foreach (var kv in sTot.OrderByDescending(kv => kv.Value).Take(20))
                        sb.AppendLine($"[PT-loopprof]   {kv.Value / freq,9:F0} {100.0 * kv.Value / Math.Max(spikeTicks, 1),5:F1}%  {ScriptProf.Name(kv.Key)}");
                }
                if (sc)
                {
                    sb.AppendLine("[PT-loopprof] SPIKE frames, object creation by prefab (ms, count, ms each):");
                    foreach (var kv in pTot.OrderByDescending(kv => kv.Value.t).Take(15))
                        sb.AppendLine($"[PT-loopprof]   {kv.Value.t / freq,9:F0} {kv.Value.n,6} {kv.Value.t / freq / Math.Max(kv.Value.n, 1),7:F2}  {ScriptProf.PrefabName(kv.Key)}");
                }
                if (sc)
                {
                    sb.AppendLine("[PT-loopprof] location spawns, whole run (ms): n " + string.Join(" ", ScriptProf.LocCols) + "  location");
                    foreach (var kv in ScriptProf.Loc.OrderByDescending(kv => kv.Value.ms[0] + kv.Value.ms[1]).Take(15))
                        sb.AppendLine($"[PT-loopprof]   {kv.Value.n,3} " + string.Join(" ", kv.Value.ms.Select(x => x.ToString("F0").PadLeft(6))) + $"  {kv.Key}");
                    ScriptProf.Loc.Clear();
                }
                sb.AppendLine("[PT-loopprof] worst frames: ms gc | top 4 subsystems" + (sc ? " || top 3 scripts || top 2 prefabs" : ""));
                foreach (var w in worst.OrderByDescending(w => w.ms).Take(25))
                    sb.AppendLine($"[PT-loopprof]   {w.ms,6:F0} {(w.gc ? "GC" : "--")} | " + string.Join("  ",
                        Enumerable.Range(0, n).OrderByDescending(i => w.e[i]).Take(4).Select(i => $"{_names[i]}={w.e[i] / freq:F0}"))
                        + (sc ? " || " + string.Join("  ", Enumerable.Range(0, w.s.Length).OrderByDescending(i => w.s[i]).Take(3).Select(i => $"{ScriptProf.Name(i)}={w.s[i] / freq:F0}"))
                          + " || " + string.Join("  ", (w.p ?? new Dictionary<int, (long t, int n)>()).OrderByDescending(kv => kv.Value.t).Take(2).Select(kv => $"{ScriptProf.PrefabName(kv.Key)}={kv.Value.t / freq:F0}x{kv.Value.n}")) : ""));
                Plugin.Log.LogInfo(sb.ToString());
                if (sc) ScriptProf.Unpatch();
                ctx?.AddString($"[PT] loopprof done: {spikes} spikes; results in log [PT-loopprof]");
                _running = false;
                Destroy(gameObject);
            }
        }
    }

    // pt_loopprof <sec> scripts: for the run, Harmony-patch Update/LateUpdate/FixedUpdate (and Valheim's IMonoUpdater
    // Custom* variants, driven from MonoUpdaters) declared on every MonoBehaviour type active in the scene. Charged as
    // SELF time (a nested patched call is subtracted from its caller), so scripts never double count. Main thread only.
    internal static class ScriptProf
    {
        static HarmonyLib.Harmony? _h;
        static readonly List<string> _names = new();
        static readonly Dictionary<System.Reflection.MethodBase, int> _idx = new();
        static long[] _acc = Array.Empty<long>();
        static readonly long[] _childT = new long[64]; static int _depth;
        static int _mainTid;
        internal static bool Active => _h != null;
        internal static int Count => _names.Count;
        internal static string Name(int i) => _names[i];
        static readonly string[] Methods = { "Update", "LateUpdate", "FixedUpdate", "CustomUpdate", "CustomLateUpdate", "CustomFixedUpdate" };

        internal static void Patch()
        {
            _mainTid = System.Threading.Thread.CurrentThread.ManagedThreadId;
            _h = new HarmonyLib.Harmony("com.ctogle.procedural_terrain.scriptprof");
            var pre = new HarmonyLib.HarmonyMethod(typeof(ScriptProf), nameof(Pre));
            var post = new HarmonyLib.HarmonyMethod(typeof(ScriptProf), nameof(Post));
            var types = new HashSet<Type>();
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType) types.Add(t);
            int failed = 0;
            foreach (var t in types)
            {
                var an = t.Assembly.GetName().Name;
                if (t.ContainsGenericParameters || an.StartsWith("UnityEngine") || an.StartsWith("AzuAntiCheat")) continue;   // anti-cheat: its Update failed to re-generate
                foreach (var name in Methods)
                {
                    var m = t.GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                    if (m == null || m.IsAbstract || m.GetMethodBody() == null || _idx.ContainsKey(m)) continue;
                    try { _idx[m] = _names.Count; _names.Add(t.Name == "Plugin" ? $"{an}:{t.Name}.{name}" : $"{t.Name}.{name}"); _h.Patch(m, pre, post); }
                    catch { failed++; }
                }
            }
            var co = HarmonyLib.AccessTools.Method(typeof(ZNetScene), "CreateObject", new[] { typeof(ZDO) });
            if (co != null) _h.Patch(co, new HarmonyLib.HarmonyMethod(typeof(ScriptProf), nameof(SpawnPre)), new HarmonyLib.HarmonyMethod(typeof(ScriptProf), nameof(SpawnPost)));
            foreach (var (m, col) in LocTargets())
            {
                if (m == null) { Plugin.Log.LogWarning($"[PT-loopprof] location split: target {LocCols[col]} missing"); continue; }
                _h.Patch(m, new HarmonyLib.HarmonyMethod(typeof(ScriptProf), nameof(SpawnPre)) { priority = HarmonyLib.Priority.First },
                            new HarmonyLib.HarmonyMethod(typeof(ScriptProf), col == 0 ? nameof(LocProxyPost) : col == 1 ? nameof(LocZsPost) : nameof(LocVoxPost)) { priority = HarmonyLib.Priority.Last });
            }
            _acc = new long[_names.Count]; _depth = 0;
            Plugin.Log.LogInfo($"[PT-loopprof] scripts: patched {_names.Count - failed} methods on {types.Count} types ({failed} failed)");
        }
        // Per method, so one that won't re-generate (AzuAntiCheat's Update threw here) can't abort the rest or the report.
        internal static void Unpatch()
        {
            int failed = 0;
            var co = HarmonyLib.AccessTools.Method(typeof(ZNetScene), "CreateObject", new[] { typeof(ZDO) });
            try { if (co != null) _h!.Unpatch(co, HarmonyLib.HarmonyPatchType.All, _h.Id); } catch { failed++; }
            foreach (var (m, _) in LocTargets()) { try { if (m != null) _h!.Unpatch(m, HarmonyLib.HarmonyPatchType.All, _h.Id); } catch { failed++; } }
            Spawn.Clear();
            foreach (var m in _idx.Keys) { try { _h!.Unpatch(m, HarmonyLib.HarmonyPatchType.All, _h.Id); } catch { failed++; } }
            if (failed > 0) Plugin.Log.LogWarning($"[PT-loopprof] scripts: {failed} methods failed to unpatch (stay timed until restart)");
            _h = null; _idx.Clear();
        }

        static void Pre(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != _mainTid) return;
            if (_depth < _childT.Length) _childT[_depth] = 0;
            _depth++;
        }
        static void Post(System.Reflection.MethodBase __originalMethod, long __state)
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != _mainTid || _depth == 0) return;
            long el = Stopwatch.GetTimestamp() - __state;
            _depth--;
            long self = el - (_depth < _childT.Length ? _childT[_depth] : 0);
            if (_depth > 0 && _depth - 1 < _childT.Length) _childT[_depth - 1] += el;
            if (_idx.TryGetValue(__originalMethod, out int i)) _acc[i] += self;
        }
        // Per-prefab object creation (ZNetScene.CreateObject: Instantiate + the prefab's Awake/Start). Inclusive; it
        // sits inside ZNetScene.Update's self time, so it's a breakdown of that row, not an extra one.
        internal static readonly Dictionary<int, (long t, int n)> Spawn = new();
        static void SpawnPre(out long __state) => __state = Stopwatch.GetTimestamp();
        static void SpawnPost(ZDO zdo, long __state)
        {
            if (zdo == null) return;
            int h = zdo.GetPrefab(); Spawn.TryGetValue(h, out var v);
            Spawn[h] = (v.t + Stopwatch.GetTimestamp() - __state, v.n + 1);
        }
        internal static Dictionary<int, (long t, int n)> TakeSpawn() { var d = new Dictionary<int, (long t, int n)>(Spawn); Spawn.Clear(); return d; }
        internal static string PrefabName(int h) { var go = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab(h) : null; return go != null ? go.name : h.ToString(); }
        // Location spawn split, per location name, whole run. Columns (ms, inclusive):
        //  proxy = LocationProxy.SpawnLocation incl. every patch on it (Voxheim's re-baseline postfix);
        //  zsSpawn = ZoneSystem.SpawnLocation incl. PT's SpawnLocationPatch; ptY / ptWatch = PT's prefix / postfix inside it;
        //  voxRebase = Voxheim VoxelZone.RebaselineForLocationModifiers. Vanilla spawn ≈ zsSpawn - ptY - ptWatch.
        internal static readonly string[] LocCols = { "proxy", "zsSpawn", "voxRebase", "ptY", "ptWatch" };
        internal static readonly Dictionary<string, (double[] ms, int n)> Loc = new();
        static string _curLoc = "?";
        static IEnumerable<(System.Reflection.MethodBase? m, int col)> LocTargets()
        {
            yield return (HarmonyLib.AccessTools.Method(typeof(LocationProxy), "SpawnLocation"), 0);
            yield return (HarmonyLib.AccessTools.Method(typeof(ZoneSystem), "SpawnLocation"), 1);
            yield return (HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("Voxheim.Unity.VoxelZone"), "RebaselineForLocationModifiers"), 2);
        }
        internal static void LocAdd(int col, double ms, bool count = false)
        {
            if (!Active) return;
            if (!Loc.TryGetValue(_curLoc, out var v)) v = (new double[LocCols.Length], 0);
            v.ms[col] += ms; Loc[_curLoc] = (v.ms, v.n + (count ? 1 : 0));
        }
        static void LocProxyPost(LocationProxy __instance, long __state)
        {
            // name was set by the nested ZoneSystem.SpawnLocation; "?" = the proxy didn't spawn (delayed)
            LocAdd(0, PtPerf.MsSince(__state), true); _curLoc = "?";
        }
        static void LocZsPost(ZoneSystem.ZoneLocation location, long __state) { if (location != null) _curLoc = location.m_prefabName; LocAdd(1, PtPerf.MsSince(__state)); }
        static void LocVoxPost(long __state) => LocAdd(2, PtPerf.MsSince(__state));
        internal static void LocBegin(string? name) { if (Active && name != null) _curLoc = name; }
        // An Update that threw skips its postfix: resetting depth at the frame boundary bounds the damage to one frame.
        internal static long[] TakeFrame() { var f = (long[])_acc.Clone(); Array.Clear(_acc, 0, _acc.Length); _depth = 0; return f; }
    }
}
