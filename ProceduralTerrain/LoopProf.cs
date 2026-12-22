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

        internal static void Start(float seconds, Terminal? ctx)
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
            r.StartCoroutine(r.Run(seconds, ctx, firstId));
        }

        sealed class Runner : MonoBehaviour
        {
            internal IEnumerator Run(float seconds, Terminal? ctx, int firstId)
            {
                int n = _names.Count;
                var total = new long[n]; var spikeTot = new long[n];
                var worst = new List<(double ms, bool gc, long[] e)>();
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
                    long sum = 0; for (int i = 0; i < n; i++) { sum += f[i]; total[i] += f[i]; }
                    allTicks += sum; frames++;
                    int g = GC.CollectionCount(0); bool gc = g != gcPrev; gcPrev = g;
                    double ms = sum / freq;
                    if (ms > 25)
                    {
                        spikes++; if (gc) spikesGc++; spikeTicks += sum;
                        for (int i = 0; i < n; i++) spikeTot[i] += f[i];
                        worst.Add((ms, gc, f));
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
                sb.AppendLine("[PT-loopprof] worst frames: ms gc | top 4 subsystems");
                foreach (var w in worst.OrderByDescending(w => w.ms).Take(25))
                    sb.AppendLine($"[PT-loopprof]   {w.ms,6:F0} {(w.gc ? "GC" : "--")} | " + string.Join("  ",
                        Enumerable.Range(0, n).OrderByDescending(i => w.e[i]).Take(4).Select(i => $"{_names[i]}={w.e[i] / freq:F0}")));
                Plugin.Log.LogInfo(sb.ToString());
                ctx?.AddString($"[PT] loopprof done: {spikes} spikes; results in log [PT-loopprof]");
                _running = false;
                Destroy(gameObject);
            }
        }
    }
}
