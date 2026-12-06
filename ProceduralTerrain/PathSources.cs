using System.Collections.Generic;
using UnityEngine;

namespace ProceduralTerrain
{
    // A pluggable source of macro-feature PATHS (polylines) for the SurfaceBlobs follower.
    //
    // Producers compute + register their paths (exactly like LocationVoronoi builds + caches the corridor graph);
    // the blob mode CONSUMES one source by selection and stamps along the returned polylines (tubes for canals,
    // teeth for a caldera rim — the brush shape is applied downstream, so the follower is shared). Being seam-free
    // is the source's own responsibility: PolylinesNear must be a pure function of world position so every zone
    // that queries it regenerates the identical paths.
    internal interface IPathSource
    {
        // Append every path polyline passing within `radius` (XZ) of `center` to `outp`. Each polyline is an
        // array of world-space points; the consumer walks its segments and stamps along them.
        void PolylinesNear(Vector2 center, float radius, List<Vector3[]> outp);
    }

    // Wraps the existing global corridor network (LocationVoronoi) so canals/sewers consume it through IPathSource.
    // This is a pure pass-through — no behaviour change; it just lets the blob mode select its path source.
    internal sealed class CorridorPathSource : IPathSource
    {
        readonly LocationVoronoi.CorridorNetwork _net;
        public CorridorPathSource(LocationVoronoi.CorridorNetwork net) { _net = net; }
        public void PolylinesNear(Vector2 center, float radius, List<Vector3[]> outp) => _net.CanalsNear(center, radius, outp);
    }

    // Caldera path source: a sparse GLOBAL lattice of caldera SITES (one per `spacing` cell, jittered), each an
    // organic closed-loop ring of rolled radius. Graph-free (no corridor graph). Centre-seeding lives HERE (the
    // producer), not in the consuming mode. Pure function of world position → every zone regenerates identical
    // loops → seam-free. Cheap enough to evaluate per zone (a handful of cells, no caching needed).
    internal sealed class CalderaPathSource : IPathSource
    {
        readonly WorldGenerator _wg; readonly float _spacing, _radMin, _radMax, _wiggle; readonly int _biomeMask;
        public CalderaPathSource(WorldGenerator wg, float spacing, float radMin, float radMax, float wiggle, int biomeMask)
        { _wg = wg; _spacing = Mathf.Max(200f, spacing); _radMin = Mathf.Max(0f, radMin); _radMax = Mathf.Max(_radMin, radMax); _wiggle = wiggle; _biomeMask = biomeMask; }

        static float Hash01(int a, int b, int c)
        { uint x = (uint)(a * 73856093) ^ (uint)(b * 19349663) ^ (uint)(c * 83492791); x ^= x >> 13; x *= 2246822519u; x ^= x >> 16; return (x & 0xFFFFFF) / 16777215f; }

        public void PolylinesNear(Vector2 center, float radius, List<Vector3[]> outp)
        {
            if (_wg == null || _radMax <= 1f) return;
            var sites = new List<(Vector2 pos, float rad)>();
            SitesNear(center, radius + _radMax, _spacing, _radMin, _radMax, _wg, _biomeMask, sites);
            var np = Plugin._noisePool;
            foreach (var (sp, rad) in sites)
            {
                float sx = sp.x, sz = sp.y;
                float dC = Mathf.Sqrt((sx - center.x) * (sx - center.x) + (sz - center.y) * (sz - center.y));
                if (dC - rad > radius) continue;                                                   // loop doesn't reach the query disc
                int segs = Mathf.Max(32, Mathf.RoundToInt(2f * Mathf.PI * rad / 4f));
                var poly = new Vector3[segs + 1];
                for (int k = 0; k <= segs; k++)
                {
                    float ang = (k % segs) * (Mathf.PI * 2f / segs);
                    float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
                    float wob = 1f;
                    if (np != null && np.Length > 11 && np[11] != null && _wiggle != 0f)
                        wob = 1f + _wiggle * np[11].GetNoise(sx * 0.01f + ca * 3f, sz * 0.01f + sa * 3f, 0f);
                    float rr = rad * wob;
                    float wx = sx + rr * ca, wz = sz + rr * sa;
                    poly[k] = new Vector3(wx, _wg.GetHeight(wx, wz), wz);
                }
                outp.Add(poly);
            }
        }

        // Caldera SITE centres within scanRadius of `center` — a JITTERED LATTICE gated on the target biome. One
        // candidate per `spacing` cell, hash-jittered, radius rolled [radMin,radMax]. Pure function of (x,z) → seam-free,
        // instantly available (no corridor graph, no graph-timing risk). Locations ride calderas now (canvas), so there
        // is no location-clearance/de-cluster — seeding is simple; density is just `spacing`.
        internal static void SitesNear(Vector2 center, float scanRadius, float spacing, float radMin, float radMax,
                                       WorldGenerator wg, int biomeMask, List<(Vector2 pos, float rad)> outp, int[]? stats = null,
                                       float containMargin = 0f, float outerReach = 1f, float warpPad = 0f)
        {
            if (wg == null) return;
            spacing = Mathf.Max(200f, spacing); radMin = Mathf.Max(0f, radMin); radMax = Mathf.Max(radMin, radMax);
            float reach = scanRadius + radMax;
            int cxlo = Mathf.FloorToInt((center.x - reach) / spacing), cxhi = Mathf.FloorToInt((center.x + reach) / spacing);
            int czlo = Mathf.FloorToInt((center.y - reach) / spacing), czhi = Mathf.FloorToInt((center.y + reach) / spacing);
            for (int cx = cxlo; cx <= cxhi; cx++)
            for (int cz = czlo; cz <= czhi; cz++)
            {
                if (stats != null) stats[0]++;
                float jx = (Hash01(cx * 131 + 5, cz * 197 + 9, 7) - 0.5f) * spacing * 0.7f;
                float jz = (Hash01(cx * 233 + 3, cz * 97 + 11, 13) - 0.5f) * spacing * 0.7f;
                float sx = (cx + 0.5f) * spacing + jx, sz = (cz + 0.5f) * spacing + jz;
                float dx = sx - center.x, dz = sz - center.y;
                if (dx * dx + dz * dz > reach * reach) continue;
                if (biomeMask != 0 && (biomeMask & (int)wg.GetBiome(sx, sz)) == 0) continue;   // target biome at centre
                float rad = radMin < radMax ? radMin + (radMax - radMin) * Hash01(cx * 17 + 1, cz * 29 + 2, 99) : radMax;
                // CONTAINMENT: require the whole feature (rim+apron+warp) plus a margin to sit inside the target biome,
                // so calderas never clip the AshLands boundary / boiling sea. 12-point ring at the full footprint radius.
                if (containMargin > 0f && biomeMask != 0 && !Contained(sx, sz, rad * outerReach + warpPad + containMargin, wg, biomeMask)) continue;
                if (stats != null) { stats[1]++; stats[2]++; stats[3]++; }
                outp.Add((new Vector2(sx, sz), rad));
            }
        }

        // Fully inside the target biome: centre + a 12-point ring at `need` radius must all read the biome.
        static bool Contained(float sx, float sz, float need, WorldGenerator wg, int biomeMask)
        {
            if ((biomeMask & (int)wg.GetBiome(sx, sz)) == 0) return false;
            for (int i = 0; i < 12; i++)
            {
                float a = i * (Mathf.PI * 2f / 12f);
                if ((biomeMask & (int)wg.GetBiome(sx + need * Mathf.Cos(a), sz + need * Mathf.Sin(a))) == 0) return false;
            }
            return true;
        }
    }
}
