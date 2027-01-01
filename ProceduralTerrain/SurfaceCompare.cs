using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ProceduralTerrain
{
    // pt_surfcmp — how far is ComposedSurfaceHeight (the deterministic "top surface" locations conform to) from the REAL
    // top surface? Two reports, both to the log:
    //  grid: every `step` m within `radius` m of the player, where the bake has the zone: composed vs bake top crossing
    //        (the surface FarLands uses: floor of the topmost crossing, so ~0-1 voxel low by construction), plus vanilla.
    //        Stats per biome: n, mean signed (composed - bake), p50/p95/max |diff|, and the 5 worst points.
    //  locs: every spawned Location within radius: its actual transform Y vs composed / bake / live (loaded zone) /
    //        vanilla at its centre, so a location that sits too low or high shows which surface it matches.
    internal static class SurfaceCompare
    {
        internal static void Run(Terminal.ConsoleEventArgs args)
        {
            float radius = 64f, step = 8f;   // composed sampling runs on the main thread: 300/8 (~5600 samples) froze the game
            if (args.Length >= 2) float.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out radius);
            if (args.Length >= 3) float.TryParse(args[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out step);
            step = Mathf.Max(1f, step);
            var wg = WorldGenerator.instance;
            var p = Player.m_localPlayer;
            if (wg == null || p == null) { args.Context?.AddString("[PT] pt_surfcmp: no world/player"); return; }
            Vector3 c = p.transform.position;

            var byBiome = new Dictionary<Heightmap.Biome, List<float>>();
            var worst = new List<(float ad, float x, float z, float comp, float bake, float van, Heightmap.Biome b)>();
            int noBake = 0;
            for (float x = c.x - radius; x <= c.x + radius; x += step)
            for (float z = c.z - radius; z <= c.z + radius; z += step)
            {
                if ((x - c.x) * (x - c.x) + (z - c.z) * (z - c.z) > radius * radius) continue;
                if (!Plugin.TryGetBakeSurfaceY(x, z, out float bake)) { noBake++; continue; }
                float comp = Plugin.ComposedSurfaceHeight(x, z, wg);
                float van = wg.GetHeight(x, z);
                var b = wg.GetBiome(x, z);
                if (!byBiome.TryGetValue(b, out var l)) byBiome[b] = l = new List<float>();
                float d = comp - bake;
                l.Add(d);
                worst.Add((Math.Abs(d), x, z, comp, bake, van, b));
            }
            Plugin.Log.LogInfo($"[PT-surfcmp] grid r={radius:F0} step={step:F0} at ({c.x:F0},{c.z:F0}): composed - bake (bake = floor of top crossing; ~0-1 voxel low by construction). no-bake points={noBake}");
            foreach (var kv in byBiome.OrderByDescending(k => k.Value.Count))
            {
                var a = kv.Value.Select(Math.Abs).OrderBy(v => v).ToList();
                Plugin.Log.LogInfo($"[PT-surfcmp]   {kv.Key,-10} n={a.Count,5} meanSigned={kv.Value.Average():+0.00;-0.00} p50={a[a.Count / 2]:F2} p95={a[(int)(a.Count * 0.95)]:F2} max={a[a.Count - 1]:F2}");
            }
            foreach (var w in worst.OrderByDescending(w => w.ad).Take(5))
            {
                Plugin.RiverColumnPublic(w.x, w.z, wg, out float rs, out float rdt);
                Plugin.Log.LogInfo($"[PT-surfcmp]   worst ({w.x:F0},{w.z:F0}) {w.b}: composed={w.comp:F1} bake={w.bake:F1} vanilla={w.van:F1}  riverSuppress={rs:F2} riverDomeTop={(rdt > 1e8f ? "off" : rdt.ToString("F1"))}");
                var bx = Plugin.DecodeColumnCrossings(w.x, w.z);
                Plugin.Log.LogInfo($"[PT-surfcmp]     bakeX=[{string.Join(" ", bx.Select(v => v.ToString("F1")))}] {Plugin.ComposedColumnDiag(w.x, w.z, wg)}");
            }

            int nl = 0;
            foreach (var loc in UnityEngine.Object.FindObjectsOfType<Location>())
            {
                Vector3 lp = loc.transform.position;
                if (Utils.DistanceXZ(lp, c) > radius) continue;
                nl++;
                float comp = Plugin.ComposedSurfaceHeight(lp.x, lp.z, wg);
                string bake = Plugin.TryGetBakeSurfaceY(lp.x, lp.z, out float bk) ? $"{bk:F1}" : "-";
                string live = Plugin.TrySampleSurfaceY(lp.x, lp.z, out float lv) ? $"{lv:F1}" : "-";
                string name = loc.gameObject.name.Replace("(Clone)", "");
                Plugin.Log.LogInfo($"[PT-surfcmp] loc {name,-24} ({lp.x:F0},{lp.z:F0}) {wg.GetBiome(lp.x, lp.z),-10} y={lp.y:F1}  composed={comp:F1} bake={bake} live={live} vanilla={wg.GetHeight(lp.x, lp.z):F1}  y-composed={lp.y - comp:+0.0;-0.0}");
                // RING: 8 directions at 25/50/100% of the exterior radius. ground = downward raycast on the terrain
                // collider (what you stand on, pad included); bake = top crossing (no pad). Both relative to the
                // location's Y: + = terrain above the location (burying it), - = below (floating).
                float extR = Mathf.Max(4f, loc.GetMaxRadius());
                int mask = LayerMask.GetMask("terrain");   // vanilla heightmap + Voxheim bricks; not the location's own stones
                var sb = new System.Text.StringBuilder();
                foreach (float f in new[] { 0.25f, 0.5f, 1f })
                {
                    float r = extR * f;
                    var g = new List<string>(); var bk2 = new List<string>();
                    for (int k = 0; k < 8; k++)
                    {
                        float a = k * Mathf.PI / 4f, x = lp.x + Mathf.Cos(a) * r, z = lp.z + Mathf.Sin(a) * r;
                        g.Add(Physics.Raycast(new Vector3(x, lp.y + 100f, z), Vector3.down, out var hit, 300f, mask) ? $"{hit.point.y - lp.y:+0.0;-0.0}" : "?");
                        bk2.Add(Plugin.TryGetBakeSurfaceY(x, z, out float bz) ? $"{bz - lp.y:+0.0;-0.0}" : "?");
                    }
                    sb.Append($" | r={r:F0} ground[{string.Join(" ", g)}] bake[{string.Join(" ", bk2)}]");
                }
                Plugin.Log.LogInfo($"[PT-surfcmp]   ring {name} (E,NE,N,NW,W,SW,S,SE; m vs y){sb}");
            }
            // PLACED locations with NO Location object in the scene (their non-networked root — which carries the
            // terrain modifiers — isn't loaded): placed y vs bake/ground at the centre and a 4m/8m ring.
            var locObjs = UnityEngine.Object.FindObjectsOfType<Location>().Select(o => o.transform.position).ToList();
            int nu = 0;
            if (ZoneSystem.instance != null)
                foreach (var li in ZoneSystem.instance.m_locationInstances.Values)
                {
                    Vector3 lp = li.m_position;
                    if (Utils.DistanceXZ(lp, c) > radius || locObjs.Any(o => Utils.DistanceXZ(o, lp) < 2f)) continue;
                    float recY = lp.y;                                   // vanilla's instance y (never rewritten by our spawn patch)
                    if (WorldGenerator.instance != null && Plugin._conformLocations)
                        lp.y = SpawnLocationPatch.PlacementY(li.m_location?.m_prefabName, lp, WorldGenerator.instance, out _);
                    nu++;
                    int mask = LayerMask.GetMask("terrain");
                    string Gnd(float x, float z) => Physics.Raycast(new Vector3(x, lp.y + 100f, z), Vector3.down, out var hit, 300f, mask) ? $"{hit.point.y - lp.y:+0.0;-0.0}" : "?";
                    string Bk(float x, float z) => Plugin.TryGetBakeSurfaceY(x, z, out float bz) ? $"{bz - lp.y:+0.0;-0.0}" : "?";
                    var sb = new System.Text.StringBuilder();
                    foreach (float r in new[] { 4f, 8f })
                    {
                        var g = new List<string>(); var b2 = new List<string>();
                        for (int k = 0; k < 8; k++) { float a = k * Mathf.PI / 4f, x = lp.x + Mathf.Cos(a) * r, z = lp.z + Mathf.Sin(a) * r; g.Add(Gnd(x, z)); b2.Add(Bk(x, z)); }
                        sb.Append($" | r={r:F0} ground[{string.Join(" ", g)}] bake[{string.Join(" ", b2)}]");
                    }
                    Plugin.Log.LogInfo($"[PT-surfcmp] unloaded-loc {li.m_location?.m_prefabName,-24} ({lp.x:F0},{lp.z:F0}) spawn y={lp.y:F1} (record y={recY:F1}) placed={li.m_placed} centre ground={Gnd(lp.x, lp.z)} bake={Bk(lp.x, lp.z)} (m vs y){sb}");
                }
            args.Context?.AddString($"[PT] pt_surfcmp: {worst.Count} grid points in {byBiome.Count} biomes, {nl} locations ({nu} placed without a Location object) — see log [PT-surfcmp]");
        }
    }
}
