using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // Diagnostic: what moves a location's pieces after SpawnLocation put them around the conformed centre.
    // [PT-locwatch] spawn: every networked piece's y vs the centre, right after spawn (which peer, which mode).
    // [PT-locwatch] moved: rechecked at 5 s / 30 s / 120 s; any piece whose saved (ZDO) y changed > 1 m.
    // [PT-locwatch] fall: a StaticPhysics starting to fall, from where to the ground Valheim gives it.
    static class LocWatch
    {
        class Piece { public ZDOID id; public string name; public float y; }
        class Watch { public string loc; public Vector3 pos; public float t0; public int step; public List<Piece> pieces = new(); }
        static readonly List<Watch> _watches = new();
        static readonly float[] Checks = { 5f, 30f, 120f };
        static string Peer => ZNet.instance != null && ZNet.instance.IsServer() ? (ZNet.instance.IsDedicated() ? "server" : "host") : "client";

        internal static void AfterSpawn(ZoneSystem.ZoneLocation? location, Vector3 pos, ZoneSystem.SpawnMode mode, List<GameObject>? ghosts)
        {
            if (location == null || mode == ZoneSystem.SpawnMode.Client || ZNetScene.instance == null) return;
            float r = Mathf.Max(location.m_exteriorRadius, 20f) + 5f;
            var w = new Watch { loc = location.m_prefabName, pos = pos, t0 = Time.time };
            IEnumerable<GameObject> objs;
            if (mode == ZoneSystem.SpawnMode.Ghost && ghosts != null) objs = ghosts;
            else
            {
                var l = new List<GameObject>();
                foreach (var nv in Object.FindObjectsOfType<ZNetView>())
                {
                    if (nv == null) continue; var p = nv.transform.position;
                    if ((p.x - pos.x) * (p.x - pos.x) + (p.z - pos.z) * (p.z - pos.z) <= r * r) l.Add(nv.gameObject);
                }
                objs = l;
            }
            float lo = float.MaxValue, hi = float.MinValue; var sb = new System.Text.StringBuilder();
            foreach (var go in objs)
            {
                if (go == null) continue; var nv = go.GetComponent<ZNetView>(); var z = nv != null ? nv.GetZDO() : null;
                if (z == null) continue;
                float y = z.GetPosition().y; lo = Mathf.Min(lo, y); hi = Mathf.Max(hi, y);
                string n = Utils.GetPrefabName(go);
                w.pieces.Add(new Piece { id = z.m_uid, name = n, y = y });
                if (w.pieces.Count <= 12) sb.Append($" {n}={y - pos.y:+0.0;-0.0}{(go.GetComponent<StaticPhysics>() != null ? "(sp)" : "")}{(go.GetComponent<SnapToGround>() != null ? "(snap)" : "")}");
            }
            if (Plugin.Verbose) Plugin.Log.LogInfo($"[PT-locwatch] spawn {w.loc} ({pos.x:F0},{pos.z:F0}) y={pos.y:F1} on {Peer} mode={mode}: {w.pieces.Count} pieces, y-centre {(w.pieces.Count > 0 ? $"{lo - pos.y:F1}..{hi - pos.y:F1}" : "-")} |{sb}");
            if (w.pieces.Count > 0) _watches.Add(w);
        }

        internal static void Tick()
        {
            if (_watches.Count == 0 || ZDOMan.instance == null) return;
            float now = Time.time;
            for (int i = _watches.Count - 1; i >= 0; i--)
            {
                var w = _watches[i];
                if (now - w.t0 < Checks[w.step]) continue;
                int moved = 0, gone = 0; var sb = new System.Text.StringBuilder();
                foreach (var p in w.pieces)
                {
                    var z = ZDOMan.instance.GetZDO(p.id);
                    if (z == null) { gone++; continue; }
                    float y = z.GetPosition().y;
                    if (Mathf.Abs(y - p.y) > 1f) { moved++; if (moved <= 12) sb.Append($" {p.name} {p.y - w.pos.y:+0.0;-0.0}→{y - w.pos.y:+0.0;-0.0}"); }
                }
                if (Plugin.Verbose) Plugin.Log.LogInfo($"[PT-locwatch] moved {w.loc} ({w.pos.x:F0},{w.pos.z:F0}) after {Checks[w.step]:F0}s on {Peer}: {moved}/{w.pieces.Count} moved >1m, {gone} not found (unloaded/other peer) |{sb}");
                if (++w.step >= Checks.Length) _watches.RemoveAt(i);
            }
        }

        static int _fallLogs;
        [HarmonyPatch(typeof(StaticPhysics), "Fall")]
        static class FallPatch
        {
            static void Prefix(StaticPhysics __instance)
            {
                if (_fallLogs >= 400 || ZoneSystem.instance == null) return;
                var p = __instance.transform.position;
                float g = ZoneSystem.instance.GetGroundHeight(p);
                if (p.y - g < 1f) return;   // ordinary settle; only drops worth a look
                _fallLogs++;
                var nv = __instance.GetComponent<ZNetView>();
                if (Plugin.Verbose) Plugin.Log.LogInfo($"[PT-locwatch] fall {Utils.GetPrefabName(__instance.gameObject)} ({p.x:F0},{p.z:F0}) y={p.y:F1} → ground {g:F1} (composed {Plugin.LocationSurfaceY(p.x, p.z, WorldGenerator.instance):F1}) on {Peer} owner={(nv != null && nv.IsOwner())}");
            }
        }
    }
}
