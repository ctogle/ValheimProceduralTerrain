using System.Collections.Generic;
using UnityEngine;

namespace ProceduralTerrain
{
    // Aeolian DUNE FIELD heightmap mode (analytic phase-skew + smooth-max, validated offline /tmp/dunes_skew.py).
    // Lays wind-aligned dunes with gentle windward ramps and steep lee slip faces, snaking crests (downwind domain
    // warp), and Y-junction splits/merges (two rotated layers combined by a smooth max). Gated to LARGE patches
    // (coverage noise → sand seas, not everywhere) and faded OUT of caldera footprints so it never fights the craters.
    internal sealed class DunesHeightmap : HeightmapMode
    {
        static readonly (string, float)[] _spec = {
            ("amplitude",     1f),      // 0 on/off gate
            ("weight",        1f),      // 1 impose strength
            ("duneheight",    14f),     // 2 dune crest height (m)
            ("dunefreq",      0.012f),  // 3 crest frequency (lower = wider dunes)
            ("dunewarp",      90f),     // 4 downwind domain-warp amplitude (m) → snaking crests
            ("dunewarpfreq",  0.004f),  // 5 domain-warp frequency
            ("duneskew",      0.85f),   // 6 phase skew k → windward/lee asymmetry
            ("dunepinch",     0.55f),   // 7 crest pinch exponent → knife-edge crests
            ("dunerot",       16f),     // 8 second-layer rotation (deg) → Y-junctions
            ("dunesmax",      11f),     // 9 smooth-max smoothing (ridge split/merge softness)
            ("windangle",     20f),     // 10 wind azimuth (deg)
            ("coveragefreq",  0.0016f), // 11 sand-sea patch frequency (low = big patches)
            ("coveragethresh",0.05f),   // 12 coverage threshold (higher = less dune-covered)
            ("reliefclear",   8f),      // 13 fade dunes where EARLIER modes already displaced the surface > this (m); 0 = ignore
            ("duneshelf",     0f),      // 14 lift the whole sand sea by this (m) under its coverage → shallow sea floor rises, the coast spreads
            ("dunestyle",     0f),      // 15 0 = phase-skew layers (params 3-9), 1 = drifting ridged noise (params 16-20)
            ("ridgedscale",   400f),    // 16 ridged: noise cell size (m); crests land ~1/3 of this apart
            ("ridgedstretch", 3f),      // 17 ridged: stretch across the wind → crests line up into rows
            ("winddrift",     40f),     // 18 ridged: wind azimuth drifts ± this (deg) around windangle
            ("winddriftscale",3000f),   // 19 ridged: drift noise scale (m)
            ("driftstep",     8f),      // 20 ridged: angle-bin spacing (deg); two neighbouring bins are blended
            ("ridgedpow",     2f),      // 21 ridged: ridge exponent; higher = sharper crests, wider/flatter troughs
            ("ridgedcross",   0f),      // 22 ridged: second octave turned this many deg from the first → crossing crest set / junctions
        };
        protected override (string name, float def)[] ModeParams => _spec;

        public override float Compose(float baseH, float wx, float wz, WorldGenerator wg, float[] P)
        {
            float weight = P[1], duneH = P[2], freq = P[3], warpA = P[4], warpF = P[5], k = P[6], pinch = Mathf.Max(0.05f, P[7]),
                  rotDeg = P[8], smaxS = Mathf.Max(0.5f, P[9]), windDeg = P[10], covFreq = P[11], covThresh = P[12], reliefClear = P[13], shelf = P.Length > 14 ? P[14] : 0f;

            // LARGE-PATCH coverage: big sand seas, bare ground between
            float cov = FBM(wx * covFreq, wz * covFreq, 7777, 4);
            float covMask = Smooth01((cov - covThresh) / 0.18f);
            if (covMask <= 0.001f) return baseH;

            // GENERAL suppression: fade dunes wherever an EARLIER heightmap mode already sculpted big relief (measured as
            // displacement of the running surface from vanilla). No feature-specific coupling — any mode that raises/
            // lowers terrain > reliefClear suppresses dunes; the gentle caldera apron (small displacement) keeps its dunes.
            float clear = 1f;
            if (reliefClear > 0.1f) clear = Smooth01((reliefClear - Mathf.Abs(baseH - VanillaBase)) / reliefClear);
            if (clear <= 0.001f) return baseH;

            float hd = P.Length > 20 && P[15] >= 0.5f
                ? DriftRidged(wx, wz, windDeg, P[16], P[17], P[18], P[19], P[20], P.Length > 21 ? P[21] : 2f, P.Length > 22 ? P[22] : 0f)
                : DuneField(wx, wz, windDeg, freq, warpA, warpF, k, pinch, rotDeg, smaxS);
            return baseH + (shelf + duneH * hd) * covMask * clear * Mathf.Clamp01(weight);
        }

        static float DuneField(float wx, float wz, float windDeg, float freq, float warpA, float warpF, float k, float pinch, float rotDeg, float smaxS)
        {
            float a1 = windDeg * Mathf.Deg2Rad, a2 = (windDeg + rotDeg) * Mathf.Deg2Rad;
            float l1 = DuneLayer(wx, wz, Mathf.Cos(a1), Mathf.Sin(a1), freq, warpA, warpF, k, pinch, 11);
            float l2 = DuneLayer(wx, wz, Mathf.Cos(a2), Mathf.Sin(a2), freq * 1.08f, warpA, warpF, k, pinch, 61);
            float m = Mathf.Max(l1, l2);                                             // stable smooth-max (log-sum-exp)
            return m + Mathf.Log(Mathf.Exp(smaxS * (l1 - m)) + Mathf.Exp(smaxS * (l2 - m))) / smaxS;
        }

        // Ridged gradient noise (2 octaves), stretched across a wind direction that drifts slowly over the world.
        // Rotating coordinates point-by-point would shear far from the origin, so the field is built at fixed angle
        // bins (driftstep apart) and the two bins around the local angle are blended. 0..1.
        static float DriftRidged(float wx, float wz, float windDeg, float scale, float stretch, float drift, float driftScale, float step, float pw, float cross)
        {
            step = Mathf.Max(1f, step); scale = Mathf.Max(1f, scale); stretch = Mathf.Max(0.1f, stretch);
            float th = drift * Mathf.Clamp(FBM(wx / driftScale, wz / driftScale, 777, 2) / 0.6f, -1f, 1f);   // offset from windDeg
            float b = Mathf.Floor(th / step), t = th / step - b;
            return Mathf.Lerp(Ridged2(wx, wz, windDeg + b * step, scale, stretch, pw, cross), Ridged2(wx, wz, windDeg + (b + 1f) * step, scale, stretch, pw, cross), t);
        }

        static float Ridged2(float wx, float wz, float angDeg, float scale, float stretch, float pw, float cross)
        {
            float h = 0f, amp = 1f, f = 1f / scale, tot = 0f;
            for (int o = 0; o < 2; o++)
            {
                float a = (angDeg + (o == 1 ? cross : 0f)) * Mathf.Deg2Rad, c = Mathf.Cos(a), s = Mathf.Sin(a);
                float u = wx * c + wz * s, v = (-wx * s + wz * c) / stretch;
                float r = Mathf.Clamp01(1f - Mathf.Abs(GNoise(u * f, v * f, 401 + o * 13) * 1.4f));
                h += amp * Mathf.Pow(r, Mathf.Max(0.5f, pw)); tot += amp; amp *= 0.5f; f *= 2f;
            }
            return h / tot;
        }

        static float DuneLayer(float wx, float wz, float cw, float sw, float freq, float warpA, float warpF, float k, float pinch, int seed)
        {
            float xw = wx * cw + wz * sw;                                            // downwind
            float yw = -wx * sw + wz * cw;                                           // crosswind
            xw += warpA * FBM(wx * warpF, wz * warpF, seed + 1, 3);                  // snake the crests
            float phi = xw * freq + 0.45f * yw * freq;
            float phiSkew = phi + k * Mathf.Sin(phi);                                // gentle windward, steep lee
            float h0 = 0.5f + 0.5f * Mathf.Sin(phiSkew);
            return 1f - Mathf.Pow(Mathf.Abs(2f * h0 - 1f), pinch);                   // knife-edge crest, 0..1
        }

        // The DUNE mode's own height contribution at (wx,wz) — runs the heightmap chain so reliefclear sees the prior
        // caldera displacement (→ ~0 on calderas). Used by the vegetation dune-cull. Gen-time cost (cached calderas).
        internal static float DeltaAt(float wx, float wz, WorldGenerator wg)
        {
            var pipe = Plugin._pipeline; if (pipe == null || wg == null) return 0f;
            if (wx * wx + wz * wz >= 1e8f) return 0f;                            // past world edge → no features
            Plugin._biomeParams.TryGetValue(wg.GetBiome(wx, wz), out var bp);
            float h; bool was = Plugin._inCanvas; Plugin._inCanvas = true;
            try { h = wg.GetHeight(wx, wz); } finally { Plugin._inCanvas = was; }  // raw vanilla start
            VanillaBase = h;
            for (int k = 0; k < pipe.Length; k++)
            {
                if (pipe[k] is not HeightmapMode hm) continue;
                int mi = hm.PipelineIndex; if (mi < 0) continue;
                float[]? P = (bp != null && mi < bp.Length) ? bp[mi] : null;
                if (P == null || P.Length == 0 || P[0] <= 0f) { if (!hm.Invades) continue; P = hm.SeedParams(); if (P == null || P.Length == 0 || P[0] <= 0f) continue; }
                float before = h; h = hm.ComposeFaded(before, wx, wz, wg, P);
                if (hm is DunesHeightmap) return h - before;                     // this mode's own delta (correct reliefclear)
            }
            return 0f;
        }

        public override void BakeColumn(ref CarveBuffers cb, in BakeCellArgs args)
        {
            var outCol = cb.bkModeAux![PipelineIndex][0];
            int baseIdx = args.cellIdx * args.bh;
            for (int cy = 0; cy < args.bh; cy++) outCol[baseIdx + cy] = 0f;
        }

        // ---- deterministic value-noise / fBM ----
    }
}
