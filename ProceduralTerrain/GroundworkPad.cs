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

        // Voxheim's tracked modifier (authority rebuilds hand PT these, already in vanilla order).
        public static bool TryFrom(Voxheim.Core.ModifierDescriptor m, out PadMod p)
        {
            p = default;
            if (m == null || m.PlayerModification || !(m.Level || m.Smooth)) return false;
            p = new PadMod { x = m.X, z = m.Z, y = m.Y + m.LevelOffset, level = m.Level, square = m.Square,
                             smooth = m.Smooth, levelR = m.LevelRadius, smoothR = m.SmoothRadius, power = m.SmoothPower };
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

        // Each zone's location modifiers as Voxheim's own gatherer sees them (AuthorityHeadlessExtractor.TryCapture, the
        // list the server hands PT on authority rebuilds), captured on the main thread when vanilla builds the zone's
        // heightmap, readable from Voxheim's worker threads. One source on every peer.
        internal static class PadModRegistry
        {
            static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), PadMod[]> _map = new();
            static System.Reflection.FieldInfo? _lod;
            static System.Reflection.MethodInfo? _capture; static bool _looked, _warned;
            static int _n; static double _sum, _max;
            [System.ThreadStatic] static bool _inCap;
            static double _tHm, _tFind, _tLoc, _sHm, _sFind, _sLoc; static long _pt;
            static void T0() { if (_inCap) _pt = System.Diagnostics.Stopwatch.GetTimestamp(); }
            static double Dt() => (System.Diagnostics.Stopwatch.GetTimestamp() - _pt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            static void HmPost() { if (_inCap) _tHm += Dt(); }
            static void FindPost() { if (_inCap) _tFind += Dt(); }
            static void LocPost() { if (_inCap) _tLoc += Dt(); }
            static bool _probed;
            // EVALUATION (pt_padskipbuild): TryCapture runs a full vanilla HeightmapBuilder.Build whose only outputs are
            // base heights + corner biomes. PT keeps just the modifier list, which doesn't use them, so during OUR
            // capture skip the build and hand back placeholders nobody reads. Real fix = a modifiers-only Voxheim call (bogey).
            internal static bool SkipBuild = true;
            static bool SkipBuildPre(HeightmapBuilder.HMBuildData data)
            {
                if (!_inCap || !SkipBuild) return true;
                int n = (data.m_width + 1) * (data.m_width + 1);   // Voxheim validates the grid size: (width+1)^2 zeros
                data.m_baseHeights = new List<float>(new float[n]);
                data.m_cornerBiomes = new[] { BiomeSector.Empty, BiomeSector.Empty, BiomeSector.Empty, BiomeSector.Empty };
                return false;
            }
            static void Probe()
            {
                if (_probed) return; _probed = true;
                var h = new Harmony("pt.padcap.probe");
                void P(System.Reflection.MethodBase? m, string post)
                {
                    if (m == null) { Log.LogWarning($"[PT-padcap] probe target missing for {post}"); return; }
                    h.Patch(m, prefix: new HarmonyMethod(typeof(PadModRegistry), nameof(T0)), postfix: new HarmonyMethod(typeof(PadModRegistry), post));
                }
                var build = AccessTools.Method(typeof(HeightmapBuilder), "Build", new[] { typeof(HeightmapBuilder.HMBuildData) });
                P(build, nameof(HmPost));
                if (build != null) h.Patch(build, prefix: new HarmonyMethod(typeof(PadModRegistry), nameof(SkipBuildPre)) { priority = Priority.First });
                P(AccessTools.Method(typeof(ZDOMan), "FindSectorObjects", new[] { typeof(Vector2s), typeof(SimulationDistance), typeof(List<ZDO>), typeof(List<ZDO>) }), nameof(FindPost));
                P(AccessTools.Method(AccessTools.TypeByName("Voxheim.Unity.AuthorityHeadlessExtractor"), "TryInspectLocation"), nameof(LocPost));
            }
            static (int, int) Key(float x, float z) => (Mathf.RoundToInt(x), Mathf.RoundToInt(z));
            internal static bool TryGet(float centerX, float centerZ, out PadMod[] mods)
                => _map.TryGetValue(Key(centerX, centerZ), out mods!) && mods.Length > 0;
            internal static void Forget(Vector3 center) => _map.TryRemove(Key(center.x, center.z), out _);
            internal static bool Has(float centerX, float centerZ) => _map.ContainsKey(Key(centerX, centerZ));

            internal static PadMod[] From(IEnumerable<Voxheim.Core.ModifierDescriptor> ds)
            {
                var l = new List<PadMod>();
                foreach (var d in ds) if (PadMod.TryFrom(d, out var p)) l.Add(p);
                return l.ToArray();
            }

            static bool Capture(Vector3 zonePos, int width, float scale, out PadMod[] mods)
            {
                mods = System.Array.Empty<PadMod>();
                if (!_looked)
                {
                    _looked = true;
                    _capture = AccessTools.Method(AccessTools.TypeByName("Voxheim.Unity.AuthorityHeadlessExtractor"), "TryCapture");
                }
                if (_capture == null)
                {
                    if (!_warned) { _warned = true; Log.LogError("[PT-padreg] Voxheim AuthorityHeadlessExtractor.TryCapture not found: location groundwork will NOT be applied"); }
                    return false;
                }
                var z = ZoneSystem.GetZone(zonePos);
                object?[] args = { new Voxheim.Core.ZoneKey(z.x, z.y), null, width, scale, null, null };
                if (!(bool)_capture.Invoke(null, args))
                {
                    Log.LogWarning($"[PT-padreg] zone ({z.x},{z.y}) capture failed: {args[5]}");
                    return false;
                }
                mods = From(((Voxheim.Core.HeadlessZoneInput)args[4]!).Modifiers);
                return true;
            }

            [HarmonyPatch(typeof(Heightmap), "ApplyModifiers")]
            static class ApplyModifiersPatch
            {
                static void Postfix(Heightmap __instance)
                {
                    _lod ??= AccessTools.Field(typeof(Heightmap), "m_isDistantLod");
                    if (_lod != null && (bool)_lod.GetValue(__instance)) return;
                    var p = __instance.transform.position;
                    var k0 = Key(p.x, p.z);
                    Probe();
                    _tHm = _tFind = _tLoc = 0;
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    _inCap = true;
                    bool ok; PadMod[] mods;
                    try { ok = Capture(p, __instance.m_width, __instance.m_scale, out mods); } finally { _inCap = false; }
                    double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _n++; _sum += ms; if (ms > _max) _max = ms;
                    _sHm += _tHm; _sFind += _tFind; _sLoc += _tLoc;
                    if (Verbose && ms > 20) Log.LogInfo($"[PT-padcap] slow capture ({p.x:F0},{p.z:F0}) {ms:F1}ms heightmap={_tHm:F1} find={_tFind:F1} locations={_tLoc:F1} other={ms - _tHm - _tFind - _tLoc:F1}");
                    if (_n % 50 == 0) Log.LogInfo($"[PT-padcap] {_n} captures avg={_sum / _n:F1}ms max={_max:F1}ms | avg heightmap={_sHm / _n:F1} find={_sFind / _n:F1} locations={_sLoc / _n:F1}");
                    if (!ok) return;
                    var k = k0;
                    int was = _map.TryGetValue(k, out var prev) ? prev.Length : -1;
                    _map[k] = mods;
                    if (Verbose && was != mods.Length) Log.LogInfo($"[PT-padreg] heightmap ({p.x:F0},{p.z:F0}) pad modifiers {(was < 0 ? "new" : was.ToString())} → {mods.Length}");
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
            static bool Prefix(SnapToGround __instance) => !SnapOne(__instance);
            // the one snap: true when it placed the piece (false → leave it to vanilla)
            internal static bool SnapOne(SnapToGround __instance)
            {
                var wg = WorldGenerator.instance;
                if (!_conformLocations || wg == null || ZoneSystem.instance == null) return false;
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
                return true;
            }
            static int _snapLogs;
        }

        // SnappAll (what SpawnLocation calls): Snap() is tiny and the runtime may inline it there, skipping the patch
        // above (measured: a dedicated server logged no [PT-snap] and left camp pieces at vanilla height). Same body
        // as vanilla, each piece through SnapOne.
        [HarmonyPatch(typeof(SnapToGround), nameof(SnapToGround.SnappAll))]
        static class SnappAllPatch
        {
            static readonly AccessTools.FieldRef<List<SnapToGround>> _all = AccessTools.StaticFieldRefAccess<List<SnapToGround>>(AccessTools.Field(typeof(SnapToGround), "m_allSnappers"));
            static readonly AccessTools.FieldRef<SnapToGround, bool> _inList = AccessTools.FieldRefAccess<SnapToGround, bool>("m_inList");
            static bool Prefix()
            {
                var all = _all();
                if (all.Count == 0) return false;
                Heightmap.ForceGenerateAll();
                foreach (var s in all) { if (!SnapToGroundPatch.SnapOne(s)) s.Snap(); _inList(s) = false; }
                all.Clear();
                return false;
            }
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
