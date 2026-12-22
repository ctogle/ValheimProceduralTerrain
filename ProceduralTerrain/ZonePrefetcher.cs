using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace ProceduralTerrain
{
    // Phase 1: carve zones AHEAD of Voxheim's on-demand voxelize, on background threads, into the shared
    // _sdfCache/_surfHCache. When Voxheim later voxelizes a prefetched zone, PTGenerator.Generate finds the
    // cache hit and skips the (expensive) carve — a warm hit. No SpawnZone/vegetation gate yet; this phase just
    // proves zones get carved ahead and the live-carve hitch moves off the main thread.
    //
    // Carve is concurrency-safe (all per-zone scratch is [ThreadStatic]; the bake runs it on 27 threads) and is
    // called the same way the bake does: Carve(null, …) — purely procedural, no Voxheim heightGrid.
    //
    // NOT yet included (later phases): cache eviction (so this will grow _sdfCache unbounded — keep test runs
    // short / radius modest), the vegetation gate, and the in-flight/main-thread takeover (a main-thread carve
    // of a zone mid-prefetch just does redundant work into the same cache — safe via thread-local buffers).
    internal static class ZonePrefetcher
    {
        const int ZoneW = 64;

        internal static bool Enabled   = false;  // cfg [Debug] prefetch
        internal static int  RadiusZones = 4;    // prefetch ring radius in zones around the reference position
        internal static int  ThreadCount = 0;    // 0 = auto: client min(3, cores-2); dedicated server cores/2 (see Start)

        // Dedicated servers too (re-enabled 2026-12-20). 50e4d42 had turned it off there ("the gate deadlocks SpawnZone"),
        // never shown by a log; the failure it describes matches the retry-cap thrash 380cedb fixed (prefetch not loading
        // the bake → slow live carves → 150-retry cap ran out), and the gate is now time-limited (20s/180s/1200s give-ups)
        // with dungeon zones excluded. Without it the server carved every vegetation zone ON ITS MAIN THREAD (PlaceVegetation's
        // on-demand carve) — measured 0.2-11.8s stalls per zone.
        internal static bool Active => Enabled;

        // Valheim's playable world radius is ~10,500m; DUNGEON INTERIORS generate at world-coord ~1,000,000.
        // Those far zones are NOT PT surface terrain — if the gate/prefetcher touches them they flood the FIFO
        // queue with slow live-carves and starve real near-play zones (they time out → vanilla). Exclude them.
        internal const  int WorldZoneLimit = 20000;
        internal static int  FarZonesSkipped;    // diagnostic counter
        internal static bool IsFarZone(int ox, int oz) => Math.Abs(ox) > WorldZoneLimit || Math.Abs(oz) > WorldZoneLimit;

        static readonly object _lock = new();
        static readonly Queue<(int ox, int oz)> _queue = new();
        static readonly HashSet<(int, int)> _queued   = new();
        static readonly HashSet<(int, int)> _inFlight = new();
        static Thread[]? _workers;
        static volatile bool _running;

        // diagnostics
        static long _carved, _failed;
        static int  _lastLogCarved;

        internal static void Start()
        {
            if (_running) return;
            _running = true;
            // Keep this SMALL: live play needs the main thread (render + Voxheim skin/mesh) responsive. Too many
            // workers starve it → the carves that DO miss the prefetch balloon, and Voxheim's regen stutters.
            // A DEDICATED server has no render/mesh main-thread load and no rolling bake (prefetch is its only background
            // carver), so auto uses half the cores there; the small cap is for clients.
            bool dedicated = ZNet.instance != null && ZNet.instance.IsDedicated();
            int n = ThreadCount > 0 ? ThreadCount
                  : dedicated ? Math.Max(1, Environment.ProcessorCount / 2)
                  : Math.Max(1, Math.Min(3, Environment.ProcessorCount - 2));
            _workers = new Thread[n];
            for (int i = 0; i < n; i++)
            {
                var th = new Thread(WorkerLoop) { IsBackground = true, Name = $"PTPrefetch{i}", Priority = System.Threading.ThreadPriority.BelowNormal };
                _workers[i] = th;
                th.Start();
            }
            Plugin.Log.LogInfo($"[PT-prefetch] started {n} worker(s) ({(ThreadCount > 0 ? "cfg prefetchthreads" : dedicated ? "auto, dedicated: cores/2" : "auto, client")}; {Environment.ProcessorCount} logical cpus), radius={RadiusZones} zones.");
        }

        internal static void Stop()
        {
            _running = false;
            lock (_lock) Monitor.PulseAll(_lock);
            lock (_lock) { _queue.Clear(); _queued.Clear(); }
        }

        internal static bool IsReady(int ox, int oz) => Plugin._sdfCache.ContainsKey($"{ox},{oz}");

        internal static void Request(int ox, int oz)
        {
            if (!Active) return;
            if (IsFarZone(ox, oz)) return;   // dungeon interiors / out-of-world — never prefetch (would flood + starve real zones)
            if (Plugin._sdfCache.ContainsKey($"{ox},{oz}")) return;
            var key = (ox, oz);
            lock (_lock)
            {
                if (_queued.Contains(key) || _inFlight.Contains(key)) return;
                _queued.Add(key);
                _queue.Enqueue(key);
                Monitor.Pulse(_lock);
            }
        }

        static void WorkerLoop()
        {
            PtAlloc.Register(PtAlloc.Cat.Prefetch);
            while (_running)
            {
                (int ox, int oz) z;
                lock (_lock)
                {
                    while (_running && _queue.Count == 0) Monitor.Wait(_lock);
                    if (!_running) return;
                    z = _queue.Dequeue();
                    _queued.Remove(z);
                    if (_inFlight.Contains(z) || Plugin._sdfCache.ContainsKey($"{z.ox},{z.oz}")) continue;
                    _inFlight.Add(z);
                }
                try
                {
                    var wg = WorldGenerator.instance;
                    if (wg != null)
                    {
                        Plugin.EnsureBakeLoaded();   // headless server never runs Generate, which is the only other
                                                     // loader — without this the prefetch live-carves and the gate thrashes
                        float s = Plugin.ActiveScale();
                        var (yLo, yHi) = Plugin.ComputeYBoundsPublic(z.ox, z.oz, ZoneW, s, wg);
                        Plugin.Carve(null, z.ox, z.oz, ZoneW, yLo, yHi);   // bake HIT (fast) if loaded, else live carve
                        Interlocked.Increment(ref _carved);
                        PtPerf.PrefetchCarve();                            // per-frame prefetch count for the hitch watchdog
                    }
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref _failed);
                    Plugin.Log.LogWarning($"[PT-prefetch] carve ({z.ox},{z.oz}) failed: {e}");
                }
                finally { lock (_lock) _inFlight.Remove(z); }

                long carved = Interlocked.Read(ref _carved);
                if (carved - _lastLogCarved >= 25)
                {
                    _lastLogCarved = (int)carved;
                    int qd, ifl; lock (_lock) { qd = _queue.Count; ifl = _inFlight.Count; }
                    Plugin.Log.LogDebug($"[PT-prefetch] carved={carved} failed={Interlocked.Read(ref _failed)} queue={qd} inflight={ifl} cache={Plugin._sdfCache.Count}");
                }
            }
        }

        // Zone-grid origin (voxel coords) for a ZoneSystem zone id — matches how _sdfCache/_surfHCache are keyed
        // (the same gridOffset mapping FindCarvedSurfaceY uses, which is proven to align with Voxheim's OriginX/Z).
        internal static (int ox, int oz) ZoneOrigin(int zx, int zz)
            => Plugin.ZoneOriginFromWorld(zx * 64f, zz * 64f, Plugin.ActiveScale());   // zone center world (m_zoneSize=64)
    }
}
