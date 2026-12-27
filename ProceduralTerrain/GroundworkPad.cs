using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // Location groundwork = vanilla's own TerrainModifier pass (Heightmap.ApplyModifier → LevelTerrain/SmoothTerrain2,
    // decompiled), applied to PT's surface instead of vanilla's base. ONE function, PadSurfaceY, used by:
    //   • the groundwork overlay (every column of a zone with modifiers), and
    //   • SnapToGround (location child pieces vanilla snaps at spawn — previously to an early raycast ≈ vanilla ground).
    // Each modifier levels to its OWN height (position.y + levelOffset), exactly as vanilla does.
    internal struct PadMod
    {
        public float x, z, y;               // y = target = position.y + m_levelOffset
        public bool level, square, smooth;
        public float levelR, smoothR, power;
        public float Reach => Math.Max(level ? (square ? levelR * 1.4143f : levelR) : 0f, smooth ? smoothR : 0f);

        public static bool TryFrom(TerrainModifier m, out PadMod p)
        {
            p = default;
            if (m == null || !m.enabled || m.m_playerModifiction || !(m.m_level || m.m_smooth)) return false;
            var pos = m.transform.position;
            p = new PadMod { x = pos.x, z = pos.z, y = pos.y + m.m_levelOffset, level = m.m_level, square = m.m_square,
                             smooth = m.m_smooth, levelR = m.m_levelRadius, smoothR = m.m_smoothRadius, power = m.m_smoothPower };
            return true;
        }
    }

    public partial class Plugin
    {
        // Vanilla's level + smooth for one point, in modifier order, starting from `h` (the PT surface there).
        // touched = some modifier reached the point (the overlay's pad mask).
        internal static float PadSurfaceY(float wx, float wz, float h, IReadOnlyList<PadMod> mods, out bool touched)
        {
            touched = false;
            for (int i = 0; i < mods.Count; i++)
            {
                var m = mods[i];
                float dx = wx - m.x, dz = wz - m.z;
                if (m.level)
                {
                    bool inside = m.square ? (Math.Abs(dx) <= m.levelR && Math.Abs(dz) <= m.levelR)
                                           : (dx * dx + dz * dz <= m.levelR * m.levelR);
                    if (inside) { h = m.y; touched = true; }
                }
                if (m.smooth)
                {
                    float d = Mathf.Sqrt(dx * dx + dz * dz);
                    if (d <= m.smoothR)
                    {
                        float t = d / m.smoothR;
                        t = m.power == 3f ? t * t * t : Mathf.Pow(t, m.power);
                        h = h + (m.y - h) * (1f - t);
                        touched = true;
                    }
                }
            }
            return h;
        }

        // The modifiers vanilla applied to each heightmap, in its order, captured on the main thread while vanilla runs
        // ApplyModifiers (the same set context.Heights was built from), readable from Voxheim's worker threads.
        internal static class PadModRegistry
        {
            static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), PadMod[]> _map = new();
            static List<PadMod>? _cur;
            static System.Reflection.FieldInfo? _lod;
            static (int, int) Key(float x, float z) => (Mathf.RoundToInt(x), Mathf.RoundToInt(z));

            internal static bool TryGet(float centerX, float centerZ, out PadMod[] mods)
                => _map.TryGetValue(Key(centerX, centerZ), out mods!) && mods.Length > 0;
            internal static void Forget(Vector3 center) => _map.TryRemove(Key(center.x, center.z), out _);

            [HarmonyPatch(typeof(Heightmap), "ApplyModifiers")]
            static class ApplyModifiersPatch
            {
                static void Prefix(Heightmap __instance)
                {
                    _lod ??= AccessTools.Field(typeof(Heightmap), "m_isDistantLod");
                    _cur = (_lod != null && (bool)_lod.GetValue(__instance)) ? null : new List<PadMod>();
                }
                static void Postfix(Heightmap __instance)
                {
                    if (_cur == null) return;
                    var p = __instance.transform.position;
                    _map[Key(p.x, p.z)] = _cur.ToArray();
                    _cur = null;
                }
            }

            [HarmonyPatch(typeof(Heightmap), "ApplyModifier")]
            static class ApplyModifierPatch
            {
                static void Prefix(TerrainModifier modifier)
                {
                    if (_cur != null && PadMod.TryFrom(modifier, out var p)) _cur.Add(p);
                }
            }
        }

        // SnapToGround: land on the groundworked PT surface — PadSurfaceY over composed, with every modifier that isn't
        // itself on a snapped piece (a piece's own modifier levels around wherever it lands, so it can't decide that).
        // Deterministic across peers: composed + modifiers placed from composed.
        [HarmonyPatch(typeof(SnapToGround), nameof(SnapToGround.Snap))]
        static class SnapToGroundPatch
        {
            static readonly List<PadMod> _mods = new();
            static bool Prefix(SnapToGround __instance)
            {
                var wg = WorldGenerator.instance;
                if (!_conformLocations || wg == null || ZoneSystem.instance == null) return true;
                var t = __instance.transform;
                Vector3 pos = t.position;
                _mods.Clear();
                foreach (var m in TerrainModifier.GetAllInstances())
                {
                    if (m == null || m.GetComponentInParent<SnapToGround>() != null) continue;
                    if (!PadMod.TryFrom(m, out var p)) continue;
                    float dx = pos.x - p.x, dz = pos.z - p.z, r = p.Reach;
                    if (dx * dx + dz * dz <= r * r) _mods.Add(p);
                }
                float ground = PadSurfaceY(pos.x, pos.z, LocationSurfaceY(pos.x, pos.z, wg), _mods, out _);
                float was = ZoneSystem.instance.GetGroundHeight(pos);   // what vanilla would have used (logged only)
                pos.y = ground + __instance.m_offset;
                t.position = pos;
                var nv = __instance.GetComponent<ZNetView>();
                if (nv != null && nv.IsOwner()) nv.GetZDO().SetPosition(pos);
                if (System.Threading.Interlocked.Increment(ref _snapLogs) <= 200)
                    Log.LogInfo($"[PT-snap] {__instance.name} ({pos.x:F0},{pos.z:F0}) y={pos.y:F1} vanillaRay={was:F1} mods={_mods.Count}");
                return false;
            }
            static int _snapLogs;
        }
    }

    // pt_padprobe [radius=40]: at the player, for the nearest location and every flatten modifier near it — the location's
    // saved y vs where PT would place it now, each modifier's flatten target, the pad our overlay computes there (with the
    // modifiers recorded for that heightmap), the surface actually shown, and networked objects' saved y. Results in the log.
    internal static class PadProbe
    {
        internal static void Run(string[] args)
        {
            var pl = Player.m_localPlayer; var zs = ZoneSystem.instance; var wg = WorldGenerator.instance;
            if (pl == null || zs == null) { Plugin.Log.LogInfo("[PT-padprobe] no player/zone system"); return; }
            float R = args.Length > 1 && float.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : 40f;
            var pp = pl.transform.position;
            var L = Plugin.Log;
            L.LogInfo($"[PT-padprobe] at ({pp.x:F1},{pp.y:F1},{pp.z:F1}) radius={R}");
            ZoneSystem.LocationInstance best = default; float bd = float.MaxValue; bool have = false;
            foreach (var li in zs.m_locationInstances.Values)
            {
                float d = Vector2.Distance(new Vector2(li.m_position.x, li.m_position.z), new Vector2(pp.x, pp.z));
                if (d < bd) { bd = d; best = li; have = true; }
            }
            if (have && bd < 200f)
            {
                var lp = best.m_position; string name = best.m_location?.m_prefabName ?? "?";
                float now = SpawnLocationPatch.PlacementY(name, lp, wg!, out float bury);
                L.LogInfo($"[PT-padprobe] location {name} ({lp.x:F1},{lp.z:F1}) dist={bd:F0}: savedInstanceY={lp.y:F2} placeNow={now:F2} (composed={Plugin.LocationSurfaceY(lp.x, lp.z, wg):F2} bury={bury:F2}) placed={best.m_placed}");
            }
            int n = 0;
            foreach (var m in TerrainModifier.GetAllInstances())
            {
                if (m == null) continue;
                var mp = m.transform.position;
                if (Vector2.Distance(new Vector2(mp.x, mp.z), new Vector2(pp.x, pp.z)) > R) continue;
                n++;
                var hm = Heightmap.FindHeightmap(mp);
                PadMod[] mods = Array.Empty<PadMod>();
                bool rec = hm != null && Plugin.PadModRegistry.TryGet(hm.transform.position.x, hm.transform.position.z, out mods);
                bool inRec = false; foreach (var q in mods) if (Mathf.Abs(q.x - mp.x) < 0.01f && Mathf.Abs(q.z - mp.z) < 0.01f) inRec = true;
                float real = Plugin.RealSurfaceY(mp.x, mp.z, wg, out string src);
                float pad = rec ? Plugin.PadSurfaceY(mp.x, mp.z, real, mods, out _) : float.NaN;
                var cr = Plugin.DecodeColumnCrossings(mp.x, mp.z);
                float shown = float.NaN; foreach (var c in cr) if (float.IsNaN(shown) || Mathf.Abs(c - pad) < Mathf.Abs(shown - pad)) shown = c;
                L.LogInfo($"[PT-padprobe]  mod {m.transform.parent?.name ?? "-"}/{m.name} ({mp.x:F1},{mp.z:F1}) y={mp.y:F2} target={mp.y + m.m_levelOffset:F2} level={m.m_level}({m.m_levelRadius:F1}{(m.m_square ? " sq" : "")}) smooth={m.m_smooth}({m.m_smoothRadius:F1}) sort={m.m_sortOrder} | recorded: heightmap={rec}({mods.Length}) thisMod={inRec} | real={real:F2}({src}) pad={pad:F2} shownNearest={shown:F2} crossings=[{string.Join(" ", cr.ConvertAll(c => c.ToString("F2")))}]");
            }
            L.LogInfo($"[PT-padprobe] {n} modifier(s) within {R}m");
            int k = 0;
            foreach (var nv in UnityEngine.Object.FindObjectsByType<ZNetView>(FindObjectsSortMode.None))
            {
                if (nv == null || !nv.IsValid()) continue;
                var p = nv.transform.position;
                if (Vector2.Distance(new Vector2(p.x, p.z), new Vector2(pp.x, pp.z)) > R) continue;
                if (k++ >= 40) break;
                var cr = Plugin.DecodeColumnCrossings(p.x, p.z);
                float top = cr.Count > 0 ? cr[cr.Count - 1] : float.NaN; float near = float.NaN;
                foreach (var c in cr) if (float.IsNaN(near) || Mathf.Abs(c - p.y) < Mathf.Abs(near - p.y)) near = c;
                L.LogInfo($"[PT-padprobe]  obj {nv.name} ({p.x:F1},{p.z:F1}) y={p.y:F2} zdoY={nv.GetZDO().GetPosition().y:F2} surfaceNearest={near:F2} (y-surf={p.y - near:F2}) top={top:F2}");
            }
        }
    }
}
