using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using UnityEngine;

namespace ProceduralTerrain
{
    // World-level corridor data (the location graph + per-mode canal networks) treated as WORLD data, not bake data.
    //
    // (1) Persisted in its own small file next to the bake, keyed by seed+cfg (each block carries its own input hash, so a
    //     stale block is rejected by the existing deserializers). Before this it lived ONLY inside the bake, so a server
    //     without a bake rebuilt it (~47s) after every restart and never saved it.
    // (2) Zones are HELD (SpawnZone returns "not yet", Valheim retries next tick) while it is being built or awaited, so no
    //     main thread ever waits on it. The player's spawn waits too, so the loading screen stays up instead of the client
    //     freezing in-world. Voxheim's Generate is synchronous and can't be deferred: holding the zone is the only way.
    // (3) In multiplayer the client takes it FROM THE SERVER (authoritative) when its own copy doesn't validate, instead of
    //     re-deriving it from its own (different: Expand World extR) view of the data.
    public partial class Plugin
    {
        // ---- (1) sidecar store ------------------------------------------------------------------------------------
        static readonly object _corrStoreLock = new object();
        static Dictionary<int, byte[]>? _corrStore;
        static string? _corrStorePath;
        const uint CorrStoreMagic = 0x53435450u;   // "PTCS"

        static string CorridorStorePath() =>
            Path.Combine(PTConfigDir, $"procedural_terrain_corridor_{WorldSeed():X8}_{ComputeCfgHash():X8}.bin");

        // caller holds _corrStoreLock
        static Dictionary<int, byte[]> CorrStoreLocked()
        {
            string path = CorridorStorePath();
            if (_corrStore != null && _corrStorePath == path) return _corrStore;
            _corrStore = new Dictionary<int, byte[]>(); _corrStorePath = path;
            try
            {
                if (File.Exists(path))
                {
                    using var br = new BinaryReader(File.OpenRead(path));
                    if (br.ReadUInt32() == CorrStoreMagic)
                    {
                        int n = br.ReadInt32();
                        for (int i = 0; i < n; i++) { int k = br.ReadInt32(); int len = br.ReadInt32(); _corrStore[k] = br.ReadBytes(len); }
                    }
                    Log.LogInfo($"[PT-corridorstore] loaded {_corrStore.Count} block(s) from {Path.GetFileName(path)}");
                }
            }
            catch (Exception e) { Log.LogWarning($"[PT-corridorstore] read failed ({path}): {e.Message}"); _corrStore.Clear(); }
            return _corrStore;
        }

        internal static byte[]? CorrStoreRead(int key)
        {
            lock (_corrStoreLock) return CorrStoreLocked().TryGetValue(key, out var b) ? b : null;
        }

        internal static void CorrStoreWrite(int key, byte[] blob)
        {
            lock (_corrStoreLock)
            {
                var s = CorrStoreLocked();
                s[key] = blob;
                string path = _corrStorePath!, tmp = path + ".tmp";
                try
                {
                    using (var bw = new BinaryWriter(File.Create(tmp)))
                    {
                        bw.Write(CorrStoreMagic); bw.Write(s.Count);
                        foreach (var kv in s) { bw.Write(kv.Key); bw.Write(kv.Value.Length); bw.Write(kv.Value); }
                    }
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    Log.LogInfo($"[PT-corridorstore] saved block {key:X8} ({blob.Length} bytes) → {Path.GetFileName(path)} ({s.Count} block(s))");
                }
                catch (Exception e) { Log.LogWarning($"[PT-corridorstore] write failed ({path}): {e.Message}"); }
            }
        }

        // Keys of the blocks this session actually accepted or built (graph slot + each network key): what the server sends.
        static readonly HashSet<int> _corrKeysInUse = new HashSet<int>();
        internal static void NoteCorridorKey(int key) { lock (_corrKeysInUse) _corrKeysInUse.Add(key); }

        internal static void ResetCorridorSync()
        {
            lock (_corrStoreLock) { _corrStore = null; _corrStorePath = null; }
            lock (_corrKeysInUse) _corrKeysInUse.Clear();
            lock (_corrPendingPeers) _corrPendingPeers.Clear();
            _corrRx.Clear(); _corrRxExpected = -1;
            _corridorAwaitServer = false;
            _corrStallLogged = false;
        }

        // ---- (2) hold ----------------------------------------------------------------------------------------------
        // Client is waiting for the server's corridor data (its own copy didn't validate).
        internal static volatile bool _corridorAwaitServer;
        static float _corrAwaitSince;
        const float CorrAwaitTimeoutSec = 120f;   // server never answered (older PT build) → build locally (zones stay held meanwhile)
        // Never released: a stall past CorrStallSec is logged as an error, zones stay held.
        static bool _corrStallLogged;
        const float CorrStallSec = 120f;
        internal static bool CorridorHold => (_corridorWarmBusy || _corridorAwaitServer);
        static double _wdLastLog;
        static int _holdLogs;
        internal static void NoteHold(string what)
        {
            if (_holdLogs < 5 || _holdLogs % 500 == 0)
                Log.LogInfo($"[PT-corridorhold] holding {what} (warmBusy={_corridorWarmBusy} awaitServer={_corridorAwaitServer}) #{_holdLogs}");
            _holdLogs++;
        }

        // Main-thread tick (Plugin.Update): server sends to queued peers once ready; client times out its wait.
        internal static void CorridorSyncTick()
        {
            if (ZNet.instance == null) return;
            if (_corridorWarmBusy)
            {
                double still = (System.Diagnostics.Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref _warmStageAt)) / (double)System.Diagnostics.Stopwatch.Frequency;
                double now = Time.realtimeSinceStartupAsDouble;
                if (still > 15 && now - _wdLastLog > 15)
                {
                    _wdLastLog = now;
                    Log.LogWarning($"[PT-corridorwatch] warm-up at \"{_warmStage}\" for {still:F0}s (holding zones)");
                }
                // never release: zones generated before the networks exist come out wrong (and locations get placed on
                // them for good). A real hang shows as a held world + these warnings, never as wrong terrain.
                if (still > CorrStallSec && !_corrStallLogged)
                {
                    _corrStallLogged = true;
                    Log.LogError($"[PT-corridorwatch] warm-up at \"{_warmStage}\" for {still:F0}s — still holding zones (not releasing).");
                }
            }
            if (ZNet.instance.IsServer())
            {
                if (_corridorWarmBusy || !_locationsCached) return;
                long[] peers;
                lock (_corrPendingPeers) { if (_corrPendingPeers.Count == 0) return; peers = _corrPendingPeers.ToArray(); _corrPendingPeers.Clear(); }
                foreach (var p in peers) ZNetScene.instance?.StartCoroutine(SendCorridorCoroutine(p));
            }
            else if (_corridorAwaitServer && Time.realtimeSinceStartup - _corrAwaitSince > CorrAwaitTimeoutSec)
            {
                Log.LogWarning($"[PT-corridorsync] no corridor data from the server after {CorrAwaitTimeoutSec:F0}s (older server build?) — building locally; zones stay held until done.");
                WarmCorridorNetworks();         // sets _corridorWarmBusy first …
                _corridorAwaitServer = false;   // … so the hold never drops in between
            }
        }

        // ---- (3) server → client transfer --------------------------------------------------------------------------
        static readonly List<long> _corrPendingPeers = new List<long>();
        const int CorrChunkSize = 256 * 1024;

        // Client: after the location list, try its own copy (bake/sidecar, hash-validated, never builds). Valid → done.
        // Otherwise ask the server and hold zones until the data arrives.
        internal static void ClientStartCorridor()
        {
            if (!_corridorGraph) return;
            _corridorAwaitServer = true;        // hold from now: nothing may carve against a missing network
            _corrAwaitSince = Time.realtimeSinceStartup;
            int gen = System.Threading.Interlocked.Increment(ref _warmGen);
            System.Threading.Tasks.Task.Run(() =>
            {
                bool ok = false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { ok = WarmCorridorCore(gen, noBuild: true, out _); }
                catch (Exception e) { Log.LogWarning($"[PT-corridorsync] local check failed: {e}"); }
                if (gen != _warmGen) return;
                if (ok)
                {
                    Log.LogInfo($"[PT-corridorsync] local copy valid ({sw.Elapsed.TotalMilliseconds:F0}ms) — not requesting from server.");
                    _corridorAwaitServer = false;
                }
                else
                {
                    Log.LogInfo($"[PT-corridorsync] local copy missing/stale ({sw.Elapsed.TotalMilliseconds:F0}ms) — requesting from server; zones + spawn held.");
                    _rpcMainQueue.Enqueue(() => ZRoutedRpc.instance?.InvokeRoutedRPC(ZNet.instance?.GetServerPeer()?.m_uid ?? ZRoutedRpc.Everybody, "PTCorrRequest", new ZPackage()));
                }
            });
        }

        // Background → main-thread hand-off (RPCs must be sent from the main thread). Drained in CorridorSyncTick's caller.
        internal static readonly System.Collections.Concurrent.ConcurrentQueue<Action> _rpcMainQueue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        internal static void DrainMainQueue() { while (_rpcMainQueue.TryDequeue(out var a)) { try { a(); } catch (Exception e) { Log.LogWarning($"[PT-corridorsync] main-queue action: {e}"); } } }

        // Server: a client asked. Queue it; CorridorSyncTick sends once the build/load is done.
        internal static void RPC_CorrRequest(long sender, ZPackage _)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            lock (_corrPendingPeers) if (!_corrPendingPeers.Contains(sender)) _corrPendingPeers.Add(sender);
            Log.LogInfo($"[PT-corridorsync] peer {sender} requested corridor data (server warmBusy={_corridorWarmBusy}).");
        }

        static System.Collections.IEnumerator SendCorridorCoroutine(long peerId)
        {
            int[] keys; lock (_corrKeysInUse) { keys = new int[_corrKeysInUse.Count]; _corrKeysInUse.CopyTo(keys); }
            var blocks = new List<(int key, byte[] gz)>();
            long raw = 0;
            foreach (int k in keys)
            {
                var b = TryReadNetBlob(k); if (b == null) continue;
                raw += b.Length;
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) gz.Write(b, 0, b.Length);
                blocks.Add((k, ms.ToArray()));
            }
            var begin = new ZPackage(); begin.Write(blocks.Count);
            ZRoutedRpc.instance.InvokeRoutedRPC(peerId, "PTCorrBegin", begin);
            long sent = 0;
            var peer = ZNet.instance?.GetPeer(peerId);
            foreach (var (key, gzb) in blocks)
            {
                int total = Math.Max(1, (gzb.Length + CorrChunkSize - 1) / CorrChunkSize);
                for (int i = 0; i < total; i++)
                {
                    while (peer?.m_socket?.GetSendQueueSize() > BakeSendWindowBytes) yield return null;
                    if (peer == null || !peer.m_socket.IsConnected()) { Log.LogWarning($"[PT-corridorsync] peer {peerId} gone mid-send."); yield break; }
                    int off = i * CorrChunkSize, len = Math.Min(CorrChunkSize, gzb.Length - off);
                    var slice = new byte[len]; Array.Copy(gzb, off, slice, 0, len);
                    var p = new ZPackage(); p.Write(key); p.Write(i); p.Write(total); p.Write(slice);
                    ZRoutedRpc.instance.InvokeRoutedRPC(peerId, "PTCorrChunk", p);
                    sent += len;
                    yield return null;
                }
            }
            Log.LogInfo($"[PT-corridorsync] sent {blocks.Count} block(s) to peer {peerId}: {raw} bytes raw, {sent} gzip.");
        }

        // Client receive
        static readonly Dictionary<int, (int total, int got, MemoryStream buf)> _corrRx = new Dictionary<int, (int, int, MemoryStream)>();
        static int _corrRxExpected = -1, _corrRxDone;

        internal static void RPC_CorrBegin(long sender, ZPackage pkg)
        {
            _corrRxExpected = pkg.ReadInt(); _corrRxDone = 0; _corrRx.Clear();
            Log.LogInfo($"[PT-corridorsync] server is sending {_corrRxExpected} block(s).");
            if (_corrRxExpected == 0) FinishCorridorRx();
        }

        internal static void RPC_CorrChunk(long sender, ZPackage pkg)
        {
            int key = pkg.ReadInt(), i = pkg.ReadInt(), total = pkg.ReadInt();
            byte[] slice = pkg.ReadByteArray();
            if (!_corrRx.TryGetValue(key, out var st)) st = (total, 0, new MemoryStream());
            st.buf.Write(slice, 0, slice.Length); st.got++;
            _corrRx[key] = st;
            if (st.got < st.total) return;
            byte[] blob;
            using (var gz = new GZipStream(new MemoryStream(st.buf.ToArray()), CompressionMode.Decompress))
            using (var outMs = new MemoryStream()) { gz.CopyTo(outMs); blob = outMs.ToArray(); }
            _corrRx.Remove(key);
            SaveNetBlob(key, blob);   // into the client's bake (if open) + the sidecar store
            _corrRxDone++;
            if (_corrRxExpected >= 0 && _corrRxDone >= _corrRxExpected) FinishCorridorRx();
        }

        static void FinishCorridorRx()
        {
            Log.LogInfo($"[PT-corridorsync] received {_corrRxDone} block(s) from server — loading.");
            WarmCorridorNetworks();          // loads what just arrived (hash-validated); builds only if it somehow doesn't validate
            _corridorAwaitServer = false;    // warm set _corridorWarmBusy first, so zones stay held until it finishes
        }
    }

    // The player's spawn waits while corridor data is held, so the loading screen stays up (zones are held anyway, which
    // keeps the area "not ready"; this makes the intent explicit and independent of that).
    [HarmonyPatch(typeof(Game), "FindSpawnPoint")]
    static class CorridorSpawnHoldPatch
    {
        static void Postfix(ref bool __result)
        {
            if (__result && Plugin.CorridorHold) { Plugin.NoteHold("player spawn"); __result = false; }
        }
    }
}
