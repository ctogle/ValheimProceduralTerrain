using UnityEngine;
using UnityEngine.Scripting;

namespace ProceduralTerrain
{
    // GC pacing knob + logging. Valheim ships incremental GC (boot.config gc-max-time-slice=3): the collector marks in
    // ~3ms slices per frame, but when allocation outruns it, it falls back to a stop-the-world full collection whose cost
    // scales with the whole heap. client.cfg gctimeslicems raises the per-frame slice; [PT-gc] every 10s shows whether
    // that keeps up (collections, frames over 100ms, managed heap, allocation rate).
    internal static class GcWatch
    {
        internal static float SliceMs = 0f;   // client.cfg gctimeslicems: 0 = leave Unity's setting alone
        static float _appliedMs = -1f;
        static float _t0 = -1f;
        static int _gc0, _frames, _slow;
        static long _lastUsed, _allocBytes;
        static float _worstMs;

        internal static void Apply()
        {
            if (SliceMs == _appliedMs) return;
            ulong before = GarbageCollector.incrementalTimeSliceNanoseconds;
            if (SliceMs > 0f) GarbageCollector.incrementalTimeSliceNanoseconds = (ulong)(SliceMs * 1_000_000f);
            _appliedMs = SliceMs;
            Plugin.Log.LogInfo($"[PT-gc] incremental={GarbageCollector.isIncremental} mode={GarbageCollector.GCMode} slice {before / 1e6:F1}ms → {GarbageCollector.incrementalTimeSliceNanoseconds / 1e6:F1}ms{(SliceMs > 0f ? "" : " (gctimeslicems=0: unchanged)")}");
        }

        // Main thread, once per frame.
        internal static void Tick()
        {
            Apply();
            long used = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            if (_t0 < 0f) { _t0 = Time.unscaledTime; _gc0 = System.GC.CollectionCount(0); _lastUsed = used; return; }
            if (used > _lastUsed) _allocBytes += used - _lastUsed;   // growth between frames ≈ allocation (misses what a collection freed mid-frame)
            _lastUsed = used;
            float ms = Time.unscaledDeltaTime * 1000f;
            _frames++; if (ms > 100f) _slow++; if (ms > _worstMs) _worstMs = ms;
            float el = Time.unscaledTime - _t0;
            if (el < 10f) return;
            int gc = System.GC.CollectionCount(0) - _gc0;
            Plugin.Log.LogInfo($"[PT-gc] {el:F0}s: collections={gc} frames={_frames} >100ms={_slow} worst={_worstMs:F0}ms heapUsed={used >> 20}MB heapReserved={UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() >> 20}MB alloc≈{_allocBytes / el / (1 << 20):F1}MB/s slice={GarbageCollector.incrementalTimeSliceNanoseconds / 1e6:F1}ms rollingWorkers={RollingBake.Workers} carving={RollingBake.ActiveCount}");
            _t0 = Time.unscaledTime; _gc0 = System.GC.CollectionCount(0); _frames = 0; _slow = 0; _allocBytes = 0; _worstMs = 0f;
        }
    }
}
