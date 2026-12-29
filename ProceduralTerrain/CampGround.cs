using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // Fuling camps (DungeonGenerator camp algorithms) place each building where GetGroundData's raycast lands: the PT
    // mesh where it's built, vanilla's heightmap where not, any strata level under a skylight. While a camp generates,
    // GetGroundData answers with the location surface instead (the one location placement, snapping and pads use), so
    // every building lands on the same level surface; its own flatten pads then fill what's under it.
    public partial class Plugin
    {
        [System.ThreadStatic] internal static bool _inCampGen;
        [System.ThreadStatic] static List<Vector3>? _campRooms;

        [HarmonyPatch]
        static class CampGenPatch
        {
            static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(DungeonGenerator), "GenerateCampGrid");
                yield return AccessTools.Method(typeof(DungeonGenerator), "GenerateCampRadial");
            }
            static void Prefix() { _inCampGen = _conformLocations && WorldGenerator.instance != null; (_campRooms ??= new()).Clear(); }
            static void Postfix(DungeonGenerator __instance)
            {
                bool was = _inCampGen; _inCampGen = false;
                if (!was) return;
                var c = __instance.transform.position;
                float maxD = 0f;
                foreach (var r in _campRooms!) { float d = new Vector2(r.x - c.x, r.z - c.z).magnitude; if (d > maxD) maxD = d; }
                // the protection circle this camp gets (nearest cached location to the generator)
                float prot = -1f; float best = float.MaxValue;
                float vs = ActiveScale();
                var (zox, zoz) = ZoneOriginFromWorld(c.x, c.z, vs);
                foreach (var loc in NearbyLocs(zox, zoz, ZoneWidthVox, vs))   // extR here is already the protection radius
                {
                    float d2 = (loc.pos.x - c.x) * (loc.pos.x - c.x) + (loc.pos.y - c.z) * (loc.pos.y - c.z);
                    if (d2 < best) { best = d2; prot = loc.extR; }
                }
                Log.LogInfo($"[PT-camp] {Utils.GetPrefabName(__instance.gameObject)} ({c.x:F0},{c.z:F0}) y={c.y:F1}: {_campRooms.Count} buildings, farthest {maxD:F1}m, protection radius {prot:F1}m{(prot >= 0 && maxD > prot ? "  ← buildings OUTSIDE protection" : "")}");
            }
        }

        [HarmonyPatch(typeof(DungeonGenerator), "PlaceRoom", new[] { typeof(DungeonDB.RoomData), typeof(Vector3), typeof(Quaternion), typeof(RoomConnection), typeof(ZoneSystem.SpawnMode) })]
        static class CampPlaceRoomPatch
        {
            static void Prefix(Vector3 pos) { if (_inCampGen) _campRooms?.Add(pos); }
        }

        // called from the GetGroundData postfix
        internal static bool CampGround(ref Vector3 p, ref Vector3 normal)
        {
            if (!_inCampGen) return false;
            var wg = WorldGenerator.instance; if (wg == null) return false;
            const float h = 1f;
            float y = LocationSurfaceY(p.x, p.z, wg);
            float gx = (LocationSurfaceY(p.x + h, p.z, wg) - LocationSurfaceY(p.x - h, p.z, wg)) / (2f * h);
            float gz = (LocationSurfaceY(p.x, p.z + h, wg) - LocationSurfaceY(p.x, p.z - h, wg)) / (2f * h);
            p.y = y;
            normal = new Vector3(-gx, 1f, -gz).normalized;
            return true;
        }
    }
}
