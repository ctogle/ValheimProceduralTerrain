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

}

namespace ProceduralTerrain
{
    // Plugin.Update split into contiguous sections: Begin(i) charges the time since the last Begin to the running
    // section and starts section i; Begin(-1) closes the frame's last one. Spans accumulate from one [PT-hitch]
    // watchdog check to the next = exactly the frame interval that check measures. Main thread only.
    internal static class UpdSpan
    {
        static readonly string[] Names = { "drainMain", "corridorSync", "locWatch", "farlands", "-", "watchdog", "hmWrite", "cmds+reload",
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
