using UnityEngine;
using UnityEngine.Scripting;

namespace ProceduralTerrain
{
    // GC pacing knob. Valheim ships incremental GC (boot.config gc-max-time-slice=3): the collector marks in
    // ~3ms slices per frame, but when allocation outruns it, it falls back to a stop-the-world full collection whose cost
    // scales with the whole heap. client.cfg gctimeslicems raises the per-frame slice.
    internal static class GcWatch
    {
        internal static float SliceMs = 0f;   // client.cfg gctimeslicems: 0 = leave Unity's setting alone
        static float _appliedMs = -1f;

        internal static void Apply()
        {
            if (SliceMs == _appliedMs) return;
            ulong before = GarbageCollector.incrementalTimeSliceNanoseconds;
            if (SliceMs > 0f) GarbageCollector.incrementalTimeSliceNanoseconds = (ulong)(SliceMs * 1_000_000f);
            _appliedMs = SliceMs;
            Plugin.Log.LogInfo($"[PT-gc] incremental={GarbageCollector.isIncremental} mode={GarbageCollector.GCMode} slice {before / 1e6:F1}ms → {GarbageCollector.incrementalTimeSliceNanoseconds / 1e6:F1}ms{(SliceMs > 0f ? "" : " (gctimeslicems=0: unchanged)")}");
        }
    }
}
