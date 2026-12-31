using System.Linq;
using System.Threading;
using System.Diagnostics;

namespace ProceduralTerrain
{
    // Frame-level hitch attribution. Plugin.Update() runs every frame = the DOMINATOR node for a main-thread
    // stall, so its span necessarily includes everything on the frame. When a frame exceeds budget it prints a
    // breakdown so we can tell whether the hitch is PT main-thread serve (gen/veg/cave), GC from prefetch churn,
    // or neither of ours (Voxheim mesh / Valheim). A low PTmain on a hitch frame EXONERATES PT.
    internal static class PtPerf
    {
        // Main-thread, frame-local accumulators (ms). Reset each frame by the watchdog.
        // Generate is split: carve = bake-decode/live-carve (prefetch CAN move this off-thread);
        // set = Field.Set blit (ALWAYS on main thread, even on a prefetched cache hit — prefetch can't help it);
        // gw = groundwork overlay.
        internal static double CarveMs, GwMs, SetMs, VegMs, CaveMs;
        // Zones carved by prefetch WORKERS this frame (any thread) — correlate hitches with prefetch bursts.
        internal static int PrefetchCarves;
        // prefix→postfix span handle for PlaceVegetation (main thread only).
        internal static long VegT0;

        internal static void PrefetchCarve() => Interlocked.Increment(ref PrefetchCarves);
        internal static double MsSince(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        internal static void ResetFrame() { CarveMs = 0; GwMs = 0; SetMs = 0; VegMs = 0; CaveMs = 0; PrefetchCarves = 0; }
    }

    // PT thread CPU + process-wide allocation rate, logged every 10s.
    //  CPU: dedicated worker threads (rolling, prefetch) Register() their native handle once; MaybeLog samples ALL of
    //  them with GetThreadTimes from the main thread, so a 20s carve is spread over the windows it actually ran in
    //  (the old book-at-loop-top scheme dumped a whole job into one window → 0/40 alternation). Main + corridor still Book.
    //  Alloc: GC.GetAllocatedBytesForCurrentThread returns 0 under Unity Mono, so instead the main thread samples the
    //  managed heap every frame and sums the GROWTH between frames in which no collection ran = bytes allocated by ALL
    //  threads (process-wide; frames with a GC are skipped, so it slightly undercounts).
    internal static class PtAlloc
    {
        internal static long Rolling, Prefetch, Corridor, Main;   // kept for call-site compatibility (always 0 in Unity)
        internal static long RollingCpu, PrefetchCpu, CorridorCpu, MainCpu;
        internal enum Cat { Rolling, Prefetch }
        [System.ThreadStatic] static long _last, _lastCpu;
        [System.ThreadStatic] static bool _set;
        // Per-thread CPU sampling removed: it was kernel32-only (Windows), and on the Linux dedicated server it threw from
        // Mark()/Book() — killing the corridor warm-up task and the rest of Plugin.Update every frame. No OS-specific code.
        // The cpu-sec fields stay (always 0) so call sites and log lines are unchanged.
        static long ThreadCpu(System.IntPtr h) => 0;
        static long ThreadCpu() => 0;

        sealed class Reg { public System.IntPtr h; public Cat cat; public long last; }
        static readonly System.Collections.Generic.List<Reg> _regs = new();
        internal static void Register(Cat cat) { }
        static void SampleRegs()
        {
            lock (_regs)
                foreach (var r in _regs)
                {
                    long c = ThreadCpu(r.h); if (c <= r.last) continue;   // exited threads stop growing
                    if (r.cat == Cat.Rolling) RollingCpu += c - r.last; else PrefetchCpu += c - r.last;
                    r.last = c;
                }
        }

        internal static void Mark() { _lastCpu = ThreadCpu(); _set = true; }
        internal static void Book(ref long bucket) => Book(ref bucket, ref Dummy);
        static long Dummy;
        internal static void Book(ref long bucket, ref long cpuBucket)
        {
            long cpu = ThreadCpu();
            if (_set && cpu > _lastCpu) Interlocked.Add(ref cpuBucket, cpu - _lastCpu);
            _lastCpu = cpu; _set = true;
        }

        // Main thread, every frame: heap growth between GC-free frames = process-wide allocation.
        static long _hLast, _allocAcc; static int _hGc = -1;
        internal static void SampleHeap()
        {
            long h = System.GC.GetTotalMemory(false); int g = System.GC.CollectionCount(0);
            if (g == _hGc && h > _hLast) _allocAcc += h - _hLast;
            _hLast = h; _hGc = g;
        }

        // Retained per-thread memory: every [ThreadStatic] field of PT on the CALLING thread (its own values), walked
        // into arrays (incl. jagged), lists/dictionaries, MemoryStreams and one level of class fields (CarveBuffers).
        [System.ThreadStatic] static int _jobs;
        static System.Reflection.FieldInfo[]? _tsFields;
        static long SizeOf(object? v, int depth)
        {
            switch (v)
            {
                case null: return 0;
                case string s: return s.Length * 2L;
                case System.IO.MemoryStream ms: return ms.Capacity;
                case System.Array a:
                {
                    var et = a.GetType().GetElementType();
                    if (et != null && !et.IsValueType)
                    {
                        long b = a.LongLength * 8; if (depth < 3) foreach (var e in a) b += SizeOf(e, depth + 1); return b;
                    }
                    int es = et == null ? 8 : et == typeof(bool) || et == typeof(byte) || et == typeof(sbyte) ? 1
                           : et == typeof(short) || et == typeof(ushort) || et == typeof(char) ? 2 : et == typeof(double) || et == typeof(long) || et == typeof(ulong) ? 8
                           : et.IsPrimitive ? 4 : System.Runtime.InteropServices.Marshal.SizeOf(et);
                    return a.LongLength * es;
                }
                case System.Collections.IDictionary d:
                {
                    long b = d.Count * 24L; if (depth < 3) foreach (System.Collections.DictionaryEntry e in d) b += SizeOf(e.Value, depth + 1); return b;
                }
                case System.Collections.ICollection c:
                {
                    long b = c.Count * 16L; if (depth < 3) foreach (var e in c) b += SizeOf(e, depth + 1); return b;
                }
            }
            var t = v.GetType();
            if (t.IsPrimitive || t.IsEnum || depth >= 2 || t.Namespace?.StartsWith("ProceduralTerrain") != true) return 0;
            long sum = 0;
            foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                if (!f.FieldType.IsValueType) sum += SizeOf(f.GetValue(v), depth + 1);
            return sum;
        }
        internal static void MaybeLogThreadStatics()
        {
            int n = ++_jobs;
            if (n != 2 && n != 11 && n % 50 != 1) return;
            try
            {
                _tsFields ??= typeof(Plugin).Assembly.GetTypes()
                    .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                    .Where(f => f.IsDefined(typeof(System.ThreadStaticAttribute), false) && !f.FieldType.IsValueType).ToArray();
                var rows = new System.Collections.Generic.List<(string name, long bytes)>();
                foreach (var f in _tsFields)
                {
                    long b = SizeOf(f.GetValue(null), 0);
                    if (b > 0) rows.Add(($"{f.DeclaringType?.Name}.{f.Name}", b));
                }
                long total = rows.Sum(r => r.bytes);
                const double MB = 1024.0 * 1024.0;
                Plugin.Log.LogInfo($"[PT-tsmem] {Thread.CurrentThread.Name} job#{n - 1}: retained thread-static {total / MB:F0}MB in {rows.Count} fields (of {_tsFields.Length} reference-typed); top: " +
                    string.Join(", ", rows.OrderByDescending(r => r.bytes).Take(12).Select(r => $"{r.name}={r.bytes / MB:F1}MB")));
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"[PT-tsmem] failed: {e.Message}"); }
        }

        static long _t0, _cc0, _mc0, _rc0, _pc0, _proc0, _carved0, _alloc0; static int _g0;
        static long ProcCpu() { try { return System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.Ticks; } catch { return 0; } }
        internal static void MaybeLog()
        {
            long now = Stopwatch.GetTimestamp();
            if (_t0 == 0) { _t0 = now; _g0 = System.GC.CollectionCount(0); _proc0 = ProcCpu(); _carved0 = RollingBake.Carved; SampleRegs(); _rc0 = RollingCpu; _pc0 = PrefetchCpu; return; }
            double sec = (now - _t0) / (double)Stopwatch.Frequency;
            if (sec < 10.0) return;
            SampleRegs();
            long rc = RollingCpu, pc = PrefetchCpu, cc = Interlocked.Read(ref CorridorCpu), mc = Interlocked.Read(ref MainCpu), proc = ProcCpu(), carved = RollingBake.Carved, alloc = _allocAcc;
            int g0 = System.GC.CollectionCount(0);
            const double MB = 1024.0 * 1024.0, S = 1e7;   // ticks per second
            Plugin.Log.LogInfo($"[PT-alloc] {sec:F0}s: allocated(all threads)={(alloc - _alloc0) / MB:F0}MB ({(alloc - _alloc0) / MB / sec:F0}MB/s)  heap={System.GC.GetTotalMemory(false) / MB:F0}MB  gcs+{g0 - _g0}  rolling carves+{carved - _carved0}" +
                $"  | cpu-sec rolling={(rc - _rc0) / S:F1} prefetch={(pc - _pc0) / S:F1} corridor={(cc - _cc0) / S:F1} main={(mc - _mc0) / S:F1} process={(proc - _proc0) / S:F1} (wall {sec:F0}s, {System.Environment.ProcessorCount} logical cpus)");
            _t0 = now; _rc0 = rc; _pc0 = pc; _cc0 = cc; _mc0 = mc; _proc0 = proc; _g0 = g0; _carved0 = carved; _alloc0 = alloc;
        }
    }
}

namespace ProceduralTerrain
{
    // Plugin.Update split into contiguous sections: Begin(i) charges the time since the last Begin to the running
    // section and starts section i; Begin(-1) closes the frame's last one. Spans accumulate from one [PT-hitch]
    // watchdog check to the next = exactly the frame interval that check measures. Main thread only.
    internal static class UpdSpan
    {
        static readonly string[] Names = { "drainMain", "corridorSync", "locWatch", "farlands", "alloc", "watchdog", "hmWrite", "cmds+reload",
                                           "gcMeter", "prefetch", "rolling", "reserve", "hud", "underground", "mist", "cfgPoll" };
        static readonly double[] Ms = new double[Names.Length];
        static int _cur = -1; static long _t;
        internal static void Begin(int i)
        {
            long now = Stopwatch.GetTimestamp();
            if (_cur >= 0) Ms[_cur] += (now - _t) * 1000.0 / Stopwatch.Frequency;
            _cur = i; _t = now;
        }
        internal static void Reset() => System.Array.Clear(Ms, 0, Ms.Length);
        internal static string Format()
        {
            var sb = new System.Text.StringBuilder(); double sum = 0;
            for (int i = 0; i < Ms.Length; i++) { sum += Ms[i]; if (Ms[i] >= 0.5) sb.Append(Names[i]).Append('=').Append(Ms[i].ToString("F1")).Append(' '); }
            return sb.Append("total=").Append(sum.ToString("F1")).ToString();
        }
    }
}
