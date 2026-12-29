using System;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // A teleport whose destination needs slow work first (e.g. the atrium network on a new world). The player goes onto
    // Valheim's own teleport loading screen at once; the destination is worked out on a background thread while the
    // main thread keeps running (so the connection never times out); when it is ready the teleport proceeds to it.
    internal static class TeleportHold
    {
        static Task<(Vector3 pos, string msg)?>? _pending;
        static float _startedAt, _lastNote;
        static readonly AccessTools.FieldRef<Player, float> TeleportTimer = AccessTools.FieldRefAccess<Player, float>("m_teleportTimer");
        static readonly AccessTools.FieldRef<Player, bool> Teleporting = AccessTools.FieldRefAccess<Player, bool>("m_teleporting");
        static readonly AccessTools.FieldRef<Player, Vector3> TargetPos = AccessTools.FieldRefAccess<Player, Vector3>("m_teleportTargetPos");

        // resolve runs off the main thread; it returns the destination (and a message), or null to cancel.
        internal static bool Begin(Player player, Func<(Vector3 pos, string msg)?> resolve, string what)
        {
            if (_pending != null) { Console.instance?.Print("[PT] a teleport is already waiting"); return false; }
            if (!player.TeleportTo(player.transform.position, player.transform.rotation, true)) { Console.instance?.Print("[PT] can't teleport right now"); return false; }
            _startedAt = _lastNote = Time.realtimeSinceStartup;
            _pending = Task.Run(resolve);
            Plugin.Log.LogInfo($"[PT-tphold] teleport started; working out the destination ({what}) in the background");
            return true;
        }

        [HarmonyPatch(typeof(Player), "UpdateTeleport")]
        static class UpdateTeleportPatch
        {
            static bool Prefix(Player __instance)
            {
                if (__instance != Player.m_localPlayer) return true;
                if (!Teleporting(__instance)) { ArrivalBakeHold.End(); return true; }
                if (_pending == null)
                {
                    // destination known: hold on the loading screen (player not yet moved) until it is baked
                    if (ArrivalBakeHold.Holding(TargetPos(__instance))) { TeleportTimer(__instance) = 0f; return false; }
                    // then, once vanilla has moved the player (timer > 2), keep the loading screen up below its 8 s
                    // finish until Voxheim has skinned the same zones
                    if (TeleportTimer(__instance) > 2f && ArrivalBakeHold.SkinHolding()) TeleportTimer(__instance) = Mathf.Min(TeleportTimer(__instance), 7f);
                    return true;
                }
                float held = Time.realtimeSinceStartup - _startedAt;
                if (!_pending.IsCompleted)
                {
                    TeleportTimer(__instance) = 0f;   // stay on the loading screen, at the start, until the destination exists
                    if (Time.realtimeSinceStartup - _lastNote > 15f) { _lastNote = Time.realtimeSinceStartup; Plugin.Log.LogInfo($"[PT-tphold] still working out the destination ({held:F0}s)"); }
                    return false;
                }
                var t = _pending; _pending = null;
                (Vector3 pos, string msg)? r = null;
                if (t.IsFaulted) Plugin.Log.LogError($"[PT-tphold] destination failed: {t.Exception?.GetBaseException()}");
                else r = t.Result;
                if (r == null)
                {
                    Teleporting(__instance) = false; TeleportTimer(__instance) = 0f;   // cancel: player never moved
                    Plugin.Log.LogWarning($"[PT-tphold] cancelled after {held:F0}s (no destination)");
                    Console.instance?.Print("[PT] teleport cancelled: no destination");
                    return false;
                }
                TargetPos(__instance) = r.Value.pos;
                Plugin.Log.LogInfo($"[PT-tphold] destination ready after {held:F0}s: {r.Value.msg}");
                Console.instance?.Print(r.Value.msg);
                return true;
            }
        }
    }
}
