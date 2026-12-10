using System.Collections.Generic;
using UnityEngine;

namespace ProceduralTerrain
{
    // One PARAMETERIZATION of HeightmapMode: a CALDERA — a large AshLands macro-landform.
    //
    //   SILHOUETTE (per-column, fully analytic → crisp at heightmap resolution): domain-warped organic outline,
    //   flat basin floor → concave-up steep inner wall → varied rounded rim lip → long concave-up apron that lands
    //   tangent into terrain; scalloped + wobbled + lopsided rim. Per-caldera params (radius/rim height/bowl depth/
    //   lip width/lopsided/base rise) are ROLLED from the centre hash within [min,max] ranges.
    //
    //   DRAINAGE (gridded, cached, bilinear-sampled → soft texture, no facets on the hard silhouette): the radial
    //   flank is run through the generic FlowErosion operator ONCE per caldera on a local patch (profile+roughness →
    //   priority-flood → MFD accumulation → apron-masked stream-power incision). We cache only the OVERLAY
    //   (eroded − smooth profile) and add it to the analytic profile, so the rim/wall stay crisp and only the
    //   drainage rides the 3 m grid. The bowl interior is masked out of erosion → smooth closed basin, no breach.
    //
    // Seeded + contained on a jittered AshLands lattice (CalderaPathSource.SitesNear).
    internal sealed class CalderaHeightmap : HeightmapMode
    {
        const float SeaLevel = 30f;

        static readonly (string, float)[] _spec = {
            ("amplitude",      1f),     // 0  on/off gate
            ("weight",         1f),     // 1  impose strength
            ("calderaspacing", 1000f),  // 2  lattice spacing (one caldera per cell)
            ("calderaradmin",  200f),   // 3  radius roll min
            ("calderaradmax",  350f),   // 4  radius roll max
            ("rimheightmin",   26f),    // 5  rim crest height roll min
            ("rimheightmax",   40f),    // 6  rim crest height roll max
            ("bowldepthmin",   14f),    // 7  bowl depth roll min
            ("bowldepthmax",   24f),    // 8  bowl depth roll max
            ("lipwidthmin",    5f),     // 9  lip half-width roll min
            ("lipwidthmax",    11f),    // 10 lip half-width roll max
            ("lopsidedmin",    0.15f),  // 11 lopsided lean roll min
            ("lopsidedmax",    0.45f),  // 12 lopsided lean roll max
            ("baserisemin",    20f),    // 13 massif base-rise roll min
            ("baserisemax",    40f),    // 14 massif base-rise roll max
            // --- structural (define "caldera-ness"; single value) ---
            ("rimfrac",        0.6f),   // 15 crest radius / caldera radius
            ("wallpow",        1.8f),   // 16 inner-wall exponent (concave-up)
            ("floorfrac",      0.14f),  // 17 flat floor radius / caldera radius
            ("outerreach",     2.2f),   // 18 apron extends to R*this
            ("outerpow",       2.2f),   // 19 apron falloff power (tangent landing)
            ("lipvary",        0.6f),   // 20 angular wander of lip width & height
            ("lipround",       1.5f),   // 21 lip shoulder dome (m)
            // --- rim/organic shaping ---
            ("scallopamp",     0.22f),  // 22 rim scallop depth (fraction of radius)
            ("scallopfreq",    0.12f),  // 23 rim scallop angular frequency
            ("ringwobamp",     0.14f),  // 24 broad non-local crest-ring wobble
            ("warpamp",        40f),    // 25 domain-warp amplitude (m)
            ("warpfreq",       0.004f), // 26 domain-warp frequency
            ("surfamp",        2f),     // 27 local crest-height jitter (m)
            ("surffreq",       0.03f),  // 28 local jitter frequency
            // --- erosion (fed to the generic FlowErosion operator) ---
            ("radialbias",     0.26f),  // 29 outward routing slope → radial spokes
            ("roughamp",       6f),     // 30 roughness the drainage organizes around (m)
            ("roughfreq",      0.03f),  // 31 roughness frequency (lower → fewer/bolder channels)
            ("incisionk",      1.1f),   // 32 stream-power incision strength
            ("incisionm",      0.5f),   // 33 stream-power area exponent
            ("accumpow",       1.3f),   // 34 MFD slope exponent (flow spreading)
            ("blurpasses",     2f),     // 35 incision blur passes (de-grid)
            ("bakeres",        6f),     // 36 erosion patch cell size (m) — 6 keeps builds fast (~4x fewer cells than 3)
            // --- placement / flood ---
            ("containmargin",  100f),   // 37 AshLands required beyond rim+apron before a caldera is allowed
            ("floodchance",    0.4f),   // 38 probability the floor drops below sea/lava → pool
            ("flooddepth",     20f),    // 39 how far below sea/lava a flooded floor sits
            ("rimtilt",        0.18f),  // 40 planar lean: tips the whole landform along the lopsided axis (rim not level)
            ("toothheight",    10f),    // 41 rim-tooth crag height (m, 0 = off)
            ("toothcount",     48f),    // 42 teeth around the ring (density)
            ("toothsharp",     4f),     // 43 tooth narrowness (higher = sharper spikes)
            ("toothcover",     0.5f),   // 44 fraction of the rim that has teeth (clustered croppings)
            ("toothradwidth",  10f),    // 45 radial extent of a tooth (m) — radial crag
            ("lavachance",     0.4f),   // 46 fraction of RAISED (above-sea) calderas whose basin floor is molten
            ("crustdepth",     3f),     // 47 cooled-lava crust: crack depth on the basin floor (m, 0 = off)
            ("crustcell",      24f),    // 48 crust plate size (m)
            ("crustbuckle",    1.3f),   // 49 per-plate height variation (m) — buckled crust
            ("crustwarp",      6f),     // 50 crust domain-warp (m) — organic non-grid plates
            ("lavafill",       6f),     // 51 lava-lake depth above the basin floor (m)
            ("erosionweight",  1f),     // 52 scales the FlowErosion drainage overlay (1 = full, 0 = OFF and skips the patch
                                        //    build entirely → no per-caldera cost). Per-mode: e.g. ocean off, ashlands on.
        };
        protected override (string name, float def)[] ParamSpec => _spec;

        // per-caldera resolved parameters (rolled once per centre), shared by the per-column Profile and the grid build
        internal struct CP
        {
            public float cx, cz; public int hx, hz, nseed;
            public float R, rimH, bowlD, lipWidth, lopsided, baseRise, datum, lopDir, Reff, rimTilt; public bool floods;
            public float toothH, toothCount, toothSharp, toothCover, toothRadW;
            public float crustDepth, crustCell, crustBuckle, crustWarp;
            public float rimFrac, wallPow, floorFrac, outerReach, outerPow, lipVary, lipRound;
            public float scallopAmp, scallopFreq, ringWobAmp, warpAmp, warpFreq, surfAmp, surfFreq;
        }
        struct ERO
        {
            public float radialBias, roughAmp, roughFreq, K, mExp, accumPow, bakeRes;
            public int blur;
        }

        // COARSE-CELL site cache: calderas are km-scale, so the nearby-site set is identical across a 32m cell. SitesNear
        // (its per-candidate GetBiome gate) was the invade hot-path — running per terrain sample, worldwide. Cache the
        // result per coarse cell (single-entry, thread-static) → consecutive samples in a zone hit instead of re-scanning.
        const int CoarseShift = 6;   // 64 m cells (fewer site-cache misses; calderas are km-scale so lossless)
        // MULTI-CELL cache: HeightmapBuilder scans a zone row-major, re-entering the same coarse cells every row.
        // A single-entry cache (last cell only) missed on every cell boundary → a SitesNear lattice scan per miss →
        // thousands of scans + log spam + a main-thread stall on teleport. Keep a bounded dict of cells so revisits hit.
        sealed class SiteCache { public readonly Dictionary<long, List<(Vector2 pos, float rad)>> cells = new(); }
        const int SiteCacheCap = 1024;   // bounded; the loaded area around a teleport is a few hundred 64 m cells
        // PER-MODE cache (keyed by PipelineIndex) — the two caldera instances (AshLands + ocean) must NOT share, or
        // whichever runs second reuses the other's cell list and its own calderas vanish. Thread-static → per worker.
        [System.ThreadStatic] static Dictionary<int, SiteCache>? _siteCaches;
        internal static long _sitesHit, _sitesMiss;   // perf counters (approx; diagnostics)

        public override float Compose(float baseH, float wx, float wz, WorldGenerator wg, float[] P)
        {
            float weight = P[1], spacing = P[2], radMin = P[3], radMax = P[4];
            float outerReach = Mathf.Max(1.05f, P[18]);
            float warpAmp = P[25], containMargin = P[37], floodChance = P[38], floodDepth = P[39];

            int ccx = Mathf.FloorToInt(wx) >> CoarseShift, ccz = Mathf.FloorToInt(wz) >> CoarseShift;
            var caches = _siteCaches ??= new Dictionary<int, SiteCache>();
            if (!caches.TryGetValue(PipelineIndex, out var sc)) { sc = new SiteCache(); caches[PipelineIndex] = sc; }
            long ckey = ((long)ccx << 32) ^ (uint)ccz;
            if (!sc.cells.TryGetValue(ckey, out var sites))   // miss: scan the lattice once for this cell, then cache it
            {
                _sitesMiss++;
                if (sc.cells.Count >= SiteCacheCap) sc.cells.Clear();   // bounded (rare); teleport active area fits
                sites = new List<(Vector2 pos, float rad)>();
                float cellCx = (ccx << CoarseShift) + (1 << (CoarseShift - 1)), cellCz = (ccz << CoarseShift) + (1 << (CoarseShift - 1));
                float scanR = radMax * outerReach + warpAmp + (1 << CoarseShift);   // +cell so cell-edge points are covered
                CalderaPathSource.SitesNear(new Vector2(cellCx, cellCz), scanR, spacing, radMin, radMax, wg, EnabledBiomeMask(),
                                            sites, null, containMargin, outerReach, warpAmp);
                sc.cells[ckey] = sites;
            }
            else _sitesHit++;
            if (sites.Count == 0) return baseH;
            float bestD2 = float.MaxValue, bestR = 0f; Vector2 bestC = default;
            for (int i = 0; i < sites.Count; i++)
            {
                float dx0 = sites[i].pos.x - wx, dz0 = sites[i].pos.y - wz, d2 = dx0 * dx0 + dz0 * dz0;
                if (d2 < bestD2) { bestD2 = d2; bestR = sites[i].rad; bestC = sites[i].pos; }
            }
            float maxExt = bestR * outerReach * (1f + 0.5f * P[22]) + warpAmp + 0.1f * bestR;
            if (bestD2 >= maxExt * maxExt) return baseH;

            CP cp = Roll(bestC, bestR, P, wg, floodChance, floodDepth);
            ERO ero = new ERO {
                radialBias = P[29], roughAmp = P[30], roughFreq = P[31], K = P[32], mExp = P[33],
                accumPow = P[34], blur = Mathf.RoundToInt(P[35]), bakeRes = Mathf.Max(1f, P[36])
            };

            float h = Profile(wx, wz, in cp, baseH, out _, true);
            // Mode-level erosion gate: 0 → no overlay AND no patch build (the ~250ms/caldera cost vanishes).
            float erosionWeight = P[52];
            float ov = erosionWeight > 0f ? SampleOverlay(in cp, in ero, wg, wx, wz) * erosionWeight : 0f;
            float surf = h + ov;
            if (HeightmapMode._anomalyN < 40 && (float.IsNaN(surf) || float.IsInfinity(surf) || Mathf.Abs(surf - baseH) > 400f))   // break it down: profile vs overlay vs datum
            {
                HeightmapMode._anomalyN++;
                Plugin.Log.LogWarning($"[PT-caldera-anom] @({wx:F0},{wz:F0}) profile={h} overlay={ov} datum={cp.datum:F1} baseRise={cp.baseRise:F1} R={cp.R:F0} bestD2={bestD2:F0} baseH={baseH:F1} floods={cp.floods}");
            }

            // LAVA MASK. Within the footprint we OWN the paint (else vanilla smears lava on what we raised, since it
            // computed alpha from the un-injected low terrain). Default = SUPPRESS (0 = dry rock) across the footprint.
            // Positive lava ONLY on SOME calderas' RAISED (above-sea) basin floors — a molten crater lake perched up in
            // the massif. NEVER in below-sea / flooded basins (those read as natural water, not our paint).
            float lavaChance = P[46], lavaFill = P[51];
            if (bestD2 < cp.Reff * cp.Reff)
            {
                _lavaA = 0f;
                float floorH = cp.datum - cp.bowlD;
                bool isLava = !cp.floods && floorH > SeaLevel && Hash01(cp.hx, cp.hz, 31) < lavaChance;
                if (isLava)
                {
                    float bowlR = cp.rimFrac * cp.R;
                    if (bestD2 <= bowlR * bowlR && surf <= floorH + lavaFill) _lavaA = 1f;   // lava lake on the raised floor
                }
            }

            return Mathf.Lerp(baseH, surf, Mathf.Clamp01(weight));
        }

        public override bool Invades => true;   // calderas are giant landmarks — cross into adjacent biomes

        // lava mask signal: -1 = leave vanilla, else write this alpha. Reset per canvas call, set during Compose.
        [System.ThreadStatic] static float _lavaA;
        internal static void ResetLava() { _lavaA = -1f; }
        internal static float ConsumeLava() { return _lavaA; }

        static CP Roll(Vector2 c, float R, float[] P, WorldGenerator wg, float floodChance, float floodDepth)
        {
            int hx = Mathf.RoundToInt(c.x), hz = Mathf.RoundToInt(c.y);
            float bowlD = Lerp01(hx, hz, 102, P[7], P[8]);
            bool floods = Hash01(hx, hz, 23) < floodChance;
            float baseRise = Lerp01(hx, hz, 105, P[13], P[14]);
            float datum = floods ? (SeaLevel + bowlD - floodDepth) : (wg.GetHeight(c.x, c.y) + baseRise);
            return new CP {
                cx = c.x, cz = c.y, hx = hx, hz = hz, nseed = (int)(Hash01(hx, hz, 7) * 1000003f),
                R = R, rimH = Lerp01(hx, hz, 101, P[5], P[6]), bowlD = bowlD,
                lipWidth = Lerp01(hx, hz, 103, P[9], P[10]), lopsided = Lerp01(hx, hz, 104, P[11], P[12]),
                baseRise = baseRise, datum = datum, lopDir = Hash01(hx, hz, 29) * 6.2831853f,
                Reff = R * Mathf.Max(1.05f, P[18]), rimTilt = P[40], floods = floods,
                toothH = P[41], toothCount = Mathf.Max(1f, P[42]), toothSharp = Mathf.Max(0.5f, P[43]),
                toothCover = Mathf.Clamp01(P[44]), toothRadW = Mathf.Max(2f, P[45]),
                crustDepth = P[47], crustCell = Mathf.Max(4f, P[48]), crustBuckle = P[49], crustWarp = P[50],
                rimFrac = P[15], wallPow = Mathf.Max(0.2f, P[16]), floorFrac = P[17],
                outerReach = Mathf.Max(1.05f, P[18]), outerPow = Mathf.Max(1.05f, P[19]),
                lipVary = P[20], lipRound = P[21], scallopAmp = P[22], scallopFreq = P[23],
                ringWobAmp = P[24], warpAmp = P[25], warpFreq = P[26], surfAmp = P[27], surfFreq = P[28]
            };
        }

        // ANALYTIC silhouette (absolute height). baseH is the surface the apron blends to at its toe (= vanilla in
        // Compose, = datum in the grid build so the overlay cancels cleanly). erodeMask: 0 over the whole interior
        // (smooth bowl + crisp wall), lip band 0.5, apron pow(u,0.6) → drainage lives on the apron only.
        internal static float Profile(float wx, float wz, in CP p, float baseH, out float erodeMask, bool addTeeth = false)
        {
            erodeMask = 0f;
            float ox = p.warpAmp * FBM(wx * p.warpFreq, wz * p.warpFreq, p.nseed + 1, 4);
            float oz = p.warpAmp * FBM(wx * p.warpFreq + 5.3f, wz * p.warpFreq - 2.1f, p.nseed + 2, 4);
            float px = (wx - p.cx) + ox, pz = (wz - p.cz) + oz;
            float r = Mathf.Sqrt(px * px + pz * pz), ang = Mathf.Atan2(pz, px);

            float scal = Ridged(Mathf.Cos(ang) * p.scallopFreq * 40f, Mathf.Sin(ang) * p.scallopFreq * 40f, p.nseed + 7, 2);
            float lobe = p.scallopAmp * (scal - 0.5f) * 2f;
            float ringWob = p.ringWobAmp * FBM(Mathf.Cos(ang) * 1.3f, Mathf.Sin(ang) * 1.3f, p.nseed + 41, 3);
            float lop = Mathf.Cos(ang - p.lopDir);
            float floorR = p.floorFrac * p.R;
            float crestR = Mathf.Clamp(p.rimFrac * p.R * (1f + lobe + ringWob + 0.5f * p.lopsided * lop), floorR + 1f, p.R - 1f);
            float Reff = p.R * p.outerReach * (1f + 0.3f * lobe);
            if (r >= Reff) return baseH;

            float lipN  = FBM(Mathf.Cos(ang) * 2.5f, Mathf.Sin(ang) * 2.5f, p.nseed + 31, 3);
            float lipN2 = FBM(Mathf.Cos(ang) * 1.7f, Mathf.Sin(ang) * 1.7f, p.nseed + 37, 3);
            float floorH = p.datum - p.bowlD;
            float peakH = p.datum + p.rimH * (1f + 0.3f * p.lipVary * lipN + p.lopsided * lop);
            float lipW = Mathf.Max(0.5f, p.lipWidth * (1f + p.lipVary * lipN2));
            float innerEnd = Mathf.Max(floorR + 1f, crestR - lipW), outerStart = crestR + lipW;

            float prof, slope;
            if (r <= floorR)         { prof = floorH; slope = 0f; }
            else if (r <= innerEnd)  { float t = (r - floorR) / Mathf.Max(0.001f, innerEnd - floorR);
                                       prof = floorH + (peakH - floorH) * Mathf.Pow(t, p.wallPow);
                                       slope = 0.6f * Mathf.Pow(t, 1.5f); }                                   // UPPER inner wall erodes → gullies notch the rim
            else if (r < outerStart) { float dc = (r - crestR) / lipW; prof = peakH - p.lipRound * dc * dc; slope = 0.6f; }
            else                     { float u = Mathf.Clamp01((Reff - r) / Mathf.Max(0.001f, Reff - outerStart));
                                       prof = baseH + (peakH - baseH) * Mathf.Pow(u, p.outerPow); slope = Mathf.Pow(u, 0.6f); }

            // PLANAR TILT: tip the whole landform along the lean axis (r*lop is a linear ramp through the centre), so
            // the rim plane isn't level in XZ. Fades to 0 over the apron so the toe still lands tangent on terrain.
            float tiltFade = r <= crestR ? 1f : Mathf.Clamp01((Reff - r) / Mathf.Max(0.001f, Reff - crestR));
            prof += p.lopsided * p.rimTilt * r * lop * tiltFade;

            // local crest-height jitter, masked to wall/lip/apron (slope>0) so the rim isn't a clean curve
            prof += p.surfAmp * FBM(px * p.surfFreq, pz * p.surfFreq, p.nseed + 51, 4) * slope;
            erodeMask = slope;

            // COOLED-LAVA CRUST on the basin floor: Worley (Voronoi) plates with a fissure network between them,
            // each plate buckled a little. Masked to the floor (fades out onto the wall). Not erosion-masked, so it
            // survives as floor texture. Breaks up the otherwise glassy-flat basin.
            if (p.crustDepth != 0f || p.crustBuckle != 0f)
            {
                float floorMask = r <= floorR ? 1f : Smooth01((floorR + 15f - r) / 15f);
                if (floorMask > 0.01f)
                {
                    float cwx = px + p.crustWarp * FBM(px * 0.02f, pz * 0.02f, p.nseed + 81, 3);
                    float cwz = pz + p.crustWarp * FBM(px * 0.02f + 7f, pz * 0.02f - 3f, p.nseed + 82, 3);
                    Worley(cwx / p.crustCell, cwz / p.crustCell, p.nseed + 83, out float f1, out float f2, out int cid);
                    float crack = 1f - Smooth01((f2 - f1) / 0.14f);                     // 1 on the plate border, 0 inside
                    float plate = p.crustBuckle * (Hash01(cid, cid * 7 + 1, 83) - 0.5f) * 2f;
                    prof += (plate - p.crustDepth * crack) * floorMask;
                }
            }

            // RIM TEETH: narrow radial crags lining the crest, clustered into "croppings" by angular noise, wobbled
            // in angle and height, up to toothH. Added only on the final per-column pass (addTeeth) so they stay
            // crisp and the drainage grid doesn't chew them. Cheap — only evaluated within the crest band.
            if (addTeeth && p.toothH > 0f)
            {
                float db = (r - crestR) / p.toothRadW, band = Mathf.Exp(-0.5f * db * db);   // radial crag, centred on crest
                if (band > 0.02f)
                {
                    float cluster = 0.5f + 0.5f * FBM(Mathf.Cos(ang) * 6f, Mathf.Sin(ang) * 6f, p.nseed + 61, 4);
                    float t0 = 1f - p.toothCover;
                    float gate = Smooth01((cluster - (t0 - 0.12f)) / 0.24f);                  // croppings, not a uniform ring (true 0..1 gate)
                    if (gate > 0.001f)
                    {
                        float wob = FBM(Mathf.Cos(ang) * 11f, Mathf.Sin(ang) * 11f, p.nseed + 63, 3);
                        float spike = Mathf.Pow(0.5f + 0.5f * Mathf.Cos(p.toothCount * ang + 2.5f * wob), p.toothSharp);
                        float hvar = 0.4f + 0.6f * (0.5f + 0.5f * FBM(Mathf.Cos(ang) * 17f, Mathf.Sin(ang) * 17f, p.nseed + 67, 2));
                        prof += p.toothH * band * gate * spike * hvar;
                    }
                }
            }
            return prof;
        }

        // ---------------- per-caldera erosion patch: build once, cache, bilinear-sample ----------------
        sealed class Patch { public float[] ov = System.Array.Empty<float>(); public int N; public float cell, ox, oz; }
        static readonly Dictionary<long, Patch> _cache = new Dictionary<long, Patch>();
        static readonly object _lock = new object();
        static long Key(int hx, int hz) => ((long)hx << 32) ^ (uint)hz;

        static float SampleOverlay(in CP cp, in ERO ero, WorldGenerator wg, float wx, float wz)
        {
            long k = Key(cp.hx, cp.hz); Patch p; bool have;
            lock (_lock) have = _cache.TryGetValue(k, out p);
            if (!have)
            {
                // Build OUTSIDE the lock. Holding the global lock across a 100-260ms build serialized every build and
                // blocked any other thread's GetHeight on it → the multi-second main-thread freeze. Worst case two
                // threads build the same patch once (wasteful, not incorrect); the insert below keeps the first.
                var built = BuildPatch(in cp, in ero, wg);
                lock (_lock) { if (!_cache.TryGetValue(k, out p)) { _cache[k] = built; p = built; } }
            }
            float gx = (wx - p.ox) / p.cell - 0.5f, gz = (wz - p.oz) / p.cell - 0.5f;
            int x0 = Mathf.FloorToInt(gx), z0 = Mathf.FloorToInt(gz);
            if (x0 < 0 || z0 < 0 || x0 >= p.N - 1 || z0 >= p.N - 1) return 0f;
            float fx = gx - x0, fz = gz - z0; int N = p.N;
            float a = p.ov[z0 * N + x0], b = p.ov[z0 * N + x0 + 1], c = p.ov[(z0 + 1) * N + x0], d = p.ov[(z0 + 1) * N + x0 + 1];
            return (a * (1 - fx) + b * fx) * (1 - fz) + (c * (1 - fx) + d * fx) * fz;
        }

        internal static long _erosionBuilds, _erosionMs;   // perf counters (diagnostics)
        static int _erosionLog;
        static Patch BuildPatch(in CP cp, in ERO ero, WorldGenerator wg)
        {
            var _sw = System.Diagnostics.Stopwatch.StartNew();
            const float warpR = 34f, warpF = 0.011f, farFall = 0.02f;
            float ext = cp.R * cp.outerReach * 1.12f + cp.warpAmp + 4f;
            int N = Mathf.Clamp(Mathf.RoundToInt(2f * ext / ero.bakeRes), 64, 900);
            float cell = 2f * ext / N, ox = cp.cx - ext, oz = cp.cz - ext;
            int n = N * N;
            var vis = new float[n]; var route = new float[n]; var mask = new float[n]; var prof = new float[n];
            for (int iy = 0; iy < N; iy++)
                for (int ix = 0; ix < N; ix++)
                {
                    int i = iy * N + ix; float wx = ox + (ix + 0.5f) * cell, wz = oz + (iy + 0.5f) * cell;
                    float h = Profile(wx, wz, in cp, cp.datum, out float m);   // baseH = datum so overlay cancels
                    prof[i] = h; mask[i] = m;
                    float dxw = wx - cp.cx, dzw = wz - cp.cz, rr = Mathf.Sqrt(dxw * dxw + dzw * dzw);
                    float wux = wx + warpR * FBM(wx * warpF, wz * warpF, cp.nseed + 3, 4);
                    float wuz = wz + warpR * FBM(wx * warpF + 9f, wz * warpF - 4f, cp.nseed + 4, 4);
                    float rough = ero.roughAmp * FBM(wux * ero.roughFreq, wuz * ero.roughFreq, cp.nseed + 71, 5) * Mathf.Sqrt(Mathf.Max(0f, m));
                    vis[i] = h + rough;
                    route[i] = h - ero.radialBias * rr + rough - 3f * farFall * Mathf.Max(0f, rr - cp.Reff);
                }
            var delta = FlowErosion.Erode(vis, route, mask, N, ero.K, ero.mExp, ero.accumPow, ero.blur);
            var ovg = new float[n];
            for (int i = 0; i < n; i++) ovg[i] = vis[i] + delta[i] - prof[i];   // = roughness + incision (datum-relative)
            _sw.Stop(); _erosionBuilds++; _erosionMs += _sw.ElapsedMilliseconds;
            if (_erosionLog < 30) { _erosionLog++; Plugin.Log.LogWarning($"[PT-perf] erosion build #{_erosionBuilds} N={N} ({N * N} cells) = {_sw.ElapsedMilliseconds}ms @({cp.cx:F0},{cp.cz:F0})"); }
            return new Patch { ov = ovg, N = N, cell = cell, ox = ox, oz = oz };
        }

        internal static void ClearCache() { lock (_lock) _cache.Clear(); }

        // ---- deterministic value-noise + fBM / ridged ----
        static float VHash(int ix, int iz, int seed)
        {
            uint n = (uint)(ix * 374761393) + (uint)(iz * 668265263) + (uint)(seed * 1442695041);
            n = (n ^ (n >> 13)) * 1274126177u; n ^= n >> 16;
            return (n & 0xFFFFFF) / 16777215f;
        }
        static float VNoise(float x, float z, int seed)
        {
            int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z); float fx = x - ix, fz = z - iz;
            float a = VHash(ix, iz, seed), b = VHash(ix + 1, iz, seed), c = VHash(ix, iz + 1, seed), d = VHash(ix + 1, iz + 1, seed);
            float u = Smooth01(fx), v = Smooth01(fz);
            return (a * (1 - u) + b * u) * (1 - v) + (c * (1 - u) + d * u) * v;
        }
        static float FBM(float x, float z, int seed, int oct)
        {
            float s = 0f, amp = 0.5f, f = 1f, norm = 0f;
            for (int i = 0; i < oct; i++) { s += amp * (VNoise(x * f, z * f, seed + i * 17) * 2f - 1f); norm += amp; amp *= 0.5f; f *= 2f; }
            return s / norm;
        }
        static float Ridged(float x, float z, int seed, int oct)
        {
            float s = 0f, amp = 0.5f, f = 1f, norm = 0f;
            for (int i = 0; i < oct; i++) { float n = VNoise(x * f, z * f, seed + i * 31) * 2f - 1f; s += amp * (1f - Mathf.Abs(n)); norm += amp; amp *= 0.5f; f *= 2f; }
            return s / norm;
        }
        // Worley / cellular noise over the 3x3 neighbour cells: F1 = nearest feature-point distance, F2 = 2nd nearest,
        // cid = owning cell id. Coords are in CELL units. (f2-f1) small → on a cell border (crack ridge).
        static void Worley(float x, float z, int seed, out float f1, out float f2, out int cid)
        {
            int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z);
            f1 = 1e9f; f2 = 1e9f; cid = 0;
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = ix + dx, cz = iz + dz;
                    float fx = cx + VHash(cx, cz, seed), fz = cz + VHash(cx, cz, seed + 101);
                    float ddx = fx - x, ddz = fz - z, d = Mathf.Sqrt(ddx * ddx + ddz * ddz);
                    if (d < f1) { f2 = f1; f1 = d; cid = (cx * 73856093) ^ (cz * 19349663); }
                    else if (d < f2) f2 = d;
                }
        }

        static float Smooth01(float t) { t = Mathf.Clamp01(t); return t * t * (3f - 2f * t); }
        static float Hash01(int a, int b, int c)
        { uint x = (uint)(a * 73856093) ^ (uint)(b * 19349663) ^ (uint)(c * 83492791); x ^= x >> 13; x *= 2246822519u; x ^= x >> 16; return (x & 0xFFFFFF) / 16777215f; }
        static float Lerp01(int hx, int hz, int chan, float lo, float hi) => Mathf.Lerp(lo, hi, Hash01(hx, hz, chan));
    }
}
