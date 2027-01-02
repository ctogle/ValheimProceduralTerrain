using System.Collections.Generic;
using UnityEngine;

namespace ProceduralTerrain
{
    // Arrival hold: before the player appears somewhere — logging in, or at the end of any teleport (portal, command,
    // map) — the zones around the arrival point are baked at full res by the rolling-bake workers, and the arrival
    // waits until then. Without it the arrival zone is carved live on the main thread when Voxheim activates it
    // (measured: 16s login freezes; a 56s login and a 67s teleport carve that timed out the connection). The wait is
    // on Valheim's own loading screen with the main thread running, so the connection stays up however long it takes.
    // One mechanism (BakeHold) serves both arrivals; client.cfg loginbakehold switches it; the radius is Voxheim's VoxelizationRadius.
    internal sealed class BakeHold
    {
        readonly string _tag; readonly float _timeoutSec;
        readonly HashSet<(int ox, int oz)> _set = new();
        Vector2s _center;
        bool _armed, _released;
        float _t0;

        internal BakeHold(string tag, float timeoutSec) { _tag = tag; _timeoutSec = timeoutSec; }
        internal bool Contains(int ox, int oz) => _armed && !_released && _set.Contains((ox, oz));
        internal bool Released => _released;
        internal bool Waiting => _armed && !_released;
        internal int Total => _set.Count;
        internal int BakedCount => _set.Count - Missing();
        internal float HeldSec => Time.realtimeSinceStartup - _t0;
        internal IReadOnlyCollection<Vector2s> Zones => _zones;
        readonly List<Vector2s> _zones = new();
        internal void Reset() { _armed = false; _released = false; _set.Clear(); }

        // (Re)build the set around zone c (first call, or the arrival point moved before release).
        internal void Arm(Vector2s c, int radius)
        {
            if (_armed && c.x == _center.x && c.y == _center.y) return;
            bool re = _armed;
            _armed = true; _center = c; _set.Clear(); _zones.Clear();
            for (int dx = -radius; dx <= radius; dx++)
                for (int dz = -radius; dz <= radius; dz++)
                { _set.Add(ZonePrefetcher.ZoneOrigin(c.x + dx, c.y + dz)); _zones.Add(new Vector2s(c.x + dx, c.y + dz)); }
            if (!re) _t0 = Time.realtimeSinceStartup;
            int missing = Missing();
            Plugin.Log.LogInfo($"[PT-{_tag}] {(re ? "re-armed" : "armed")} at zone ({c.x},{c.y}) radius={radius}: {_set.Count} zones, {_set.Count - missing} already baked, {missing} to bake (rolling {(RollingBake.IsRunning ? "running" : "not yet running")}).");
        }

        // True while the arrival must wait (pushes the missing zones to the front of the bake). Main thread.
        // waitForWorkers: hold even while the bake workers aren't running yet (login: they start as the world loads).
        internal bool Check(bool waitForWorkers)
        {
            if (!_armed || _released) return false;
            float held = Time.realtimeSinceStartup - _t0;
            if (held > _timeoutSec) { Release($"TIMED OUT after {_timeoutSec:F0}s"); return false; }
            if (!RollingBake.IsRunning) { if (waitForWorkers) return true; Release("no bake workers running"); return false; }
            int missing = 0;
            foreach (var z in _set)
            {
                if (Plugin.HasBakedZone(z.ox, z.oz)) continue;
                missing++;
                RollingBake.Urgent(z.ox, z.oz);   // idempotent: queued/in-flight zones are left alone
            }
            if (missing == 0) { Release("all baked"); return false; }
            return true;
        }

        internal void Release(string why)
        {
            if (_released) return;
            _released = true;
            float held = _armed ? Time.realtimeSinceStartup - _t0 : 0f;
            int missing = Missing();
            var msg = $"[PT-{_tag}] released: {why}; held {held:F1}s, {_set.Count - missing}/{_set.Count} zones baked.";
            if (missing > 0) Plugin.Log.LogWarning(msg); else Plugin.Log.LogInfo(msg);
        }

        int Missing() { int m = 0; foreach (var z in _set) if (!Plugin.HasBakedZone(z.ox, z.oz)) m++; return m; }
    }

    // Login arrival. Valheim loads the area around the reference position (the logout point) BEFORE FindSpawnPoint
    // returns true, so the set is keyed off ZNet's reference position while there is no local player, not off the
    // spawn result. One-shot per session.
    internal static class LoginBakeHold
    {
        internal static bool  Enabled    = true;    // client.cfg loginbakehold (also switches the teleport arrival hold)
        // Hold radius = Voxheim's own skin radius (zones, Chebyshev): every zone it will load full-res must be baked,
        // or the unbaked ring gets carved live on the main thread after release (the 59 s teleport disconnect).
        // Read from Voxheim, never configured separately here.
        static System.Reflection.FieldInfo? _vrField;
        internal static int Radius
        {
            get
            {
                _vrField ??= HarmonyLib.AccessTools.Field(HarmonyLib.AccessTools.TypeByName("Voxheim.Plugin"), "VoxelizationRadius");
                try { if (_vrField != null) return UnityEngine.Mathf.Max(0, (int)_vrField.GetValue(null)); } catch { }
                return 2;   // Voxheim's default (5x5) if the field can't be read
            }
        }
        static readonly BakeHold _hold = new("loginhold", 180f);   // never lock the player out

        // F8-panel status while a login/teleport hold keeps the loading screen up; null when nothing is held.
        // (title, detail, progress 0..1 or -1 for indeterminate)
        internal static (string title, string detail, float pct)? Status()
        {
            if (Enabled && _hold.Waiting && Player.m_localPlayer == null)
                return Bake("Baking terrain around you", _hold);
            return ArrivalBakeHold.Status();
        }
        internal static (string, string, float) Bake(string title, BakeHold h)
        {
            int n = h.Total, b = h.BakedCount;
            return (title, $"{b}/{n} zones  ·  {Plugin.FmtMMSS(h.HeldSec)}", n > 0 ? (float)b / n : 0f);
        }

        // True while zone (ox,oz) must not spawn yet. Main thread (SpawnZone prefix). Covers the teleport hold too.
        internal static bool Holds(int ox, int oz) => (Holding() && _hold.Contains(ox, oz)) || ArrivalBakeHold.Holds(ox, oz);

        // True while the player's spawn must wait. Main thread.
        internal static bool Holding()
        {
            if (!Enabled || _hold.Released) return false;
            if (Player.m_localPlayer != null) { _hold.Release("player already in world"); return false; }
            var zn = ZNet.instance;
            if (zn == null || zn.IsDedicated() || ZoneSystem.instance == null) return false;
            _hold.Arm(ZoneSystem.GetZone(zn.GetReferencePosition()), Radius);
            return _hold.Check(waitForWorkers: true);
        }
    }

    // Teleport arrival: armed per teleport on its target, checked from Player.UpdateTeleport (TeleportHold.cs), which
    // keeps the player on the loading screen, not yet moved, while it holds — so the target zones never load early.
    internal static class ArrivalBakeHold
    {
        static readonly BakeHold _hold = new("arrivalhold", 300f);
        static bool _active;
        static Vector3 _target;

        internal static bool Holds(int ox, int oz) => _active && _hold.Contains(ox, oz);

        internal static (string, string, float)? Status()
        {
            if (!_active) return null;
            if (_hold.Waiting) return LoginBakeHold.Bake("Baking terrain at your destination", _hold);
            if (!_skinDone && _skinT0 >= 0f) return ("Preparing terrain", Plugin.FmtMMSS(Time.realtimeSinceStartup - _skinT0), -1f);
            return null;
        }

        // True while the teleport to target must wait. Main thread.
        internal static bool Holding(Vector3 target)
        {
            if (!LoginBakeHold.Enabled) return false;
            if (!_active || (target - _target).sqrMagnitude > 1f) { _hold.Reset(); _active = true; _target = target; _skinDone = false; _skinT0 = -1f; _hold.Arm(ZoneSystem.GetZone(target), LoginBakeHold.Radius); }
            if (_hold.Check(waitForWorkers: false)) return true;
            return false;
        }

        // Stage 2, after the bake: true while Voxheim has not yet skinned/activated every zone of the same arrival set
        // (its own spawn-hold signal, VoxelZone.SimulationStateIn + TerrainSimulationPolicy.ShouldHoldSpawn). Main thread.
        internal static bool SkinHolding()
        {
            if (!_active || !_hold.Released || _skinDone) return false;
            if (!ResolveVoxheim()) { _skinDone = true; return false; }
            if (_skinT0 < 0f) _skinT0 = Time.realtimeSinceStartup;
            float held = Time.realtimeSinceStartup - _skinT0;
            int waiting = 0;
            foreach (var z in _hold.Zones) if ((bool)_shouldHold!.Invoke(null, new[] { _stateIn!.Invoke(null, new object[] { new Vector2i(z.x, z.y) }) })) waiting++;
            if (waiting > 0 && held < SkinTimeoutSec) return true;
            _skinDone = true;
            if (waiting > 0) Plugin.Log.LogWarning($"[PT-tphold] skin wait TIMED OUT after {held:F1}s ({waiting} zones not ready)");
            else Plugin.Log.LogInfo($"[PT-tphold] skin wait {held:F1}s ({_hold.Zones.Count} zones ready)");
            return false;
        }

        const float SkinTimeoutSec = 60f;
        static bool _skinDone; static float _skinT0 = -1f;
        static System.Reflection.MethodInfo? _stateIn, _shouldHold; static bool _resolved;
        static bool ResolveVoxheim()
        {
            if (!_resolved)
            {
                _resolved = true;
                _stateIn = HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("Voxheim.Unity.VoxelZone"), "SimulationStateIn");
                _shouldHold = HarmonyLib.AccessTools.Method(HarmonyLib.AccessTools.TypeByName("Voxheim.Core.TerrainSimulationPolicy"), "ShouldHoldSpawn");
                if (_stateIn == null || _shouldHold == null) Plugin.Log.LogWarning("[PT-tphold] Voxheim readiness API not found; teleports won't wait for skinning");
            }
            return _stateIn != null && _shouldHold != null;
        }

        // Teleport over (arrived or cancelled): the next teleport arms afresh.
        internal static void End() { if (_active) _hold.Release("teleport ended"); _active = false; _skinDone = false; _skinT0 = -1f; }
    }

    [HarmonyLib.HarmonyPatch(typeof(Game), "FindSpawnPoint")]
    static class LoginBakeSpawnHoldPatch
    {
        static int _logs;
        static void Postfix(ref bool __result)
        {
            if (__result && LoginBakeHold.Holding())
            {
                if (_logs++ % 600 == 0) Plugin.Log.LogInfo("[PT-loginhold] holding player spawn");
                __result = false;
            }
        }
    }
}
