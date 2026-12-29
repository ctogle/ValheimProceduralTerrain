using UnityEngine;

namespace ProceduralTerrain
{
    // Generic heightmap mode: blends a 2D height DELTA into the base/vanilla heightmap at the SURFACE level — it is
    // added to the base column height `h` AND to ComposedSurfaceHeight, so the feature is real terrain that
    // groundwork / vegetation / (later) location-Y all conform to. It is NOT an SDF min/max pipeline mode: min/max
    // can only raise OR lower the surface, and features like a caldera need to do BOTH (bowl down + rim up).
    //
    // carve.cs knows ONLY this abstraction, via the single generic entry point ApplyAll(). Each PARAMETERIZATION
    // (caldera, and future ones in parallel) is a subclass in its OWN file that implements HeightDelta() + its
    // ParamSpec — no feature-specific names or logic ever live in carve.cs. Register each as a mode `type=` in the
    // BiomeConfig factory so its params ride the normal per-biome _biomeParams path (already covered by cfgHash).
    internal abstract class HeightmapMode : NativeModeDef
    {
        // COMPOSE: given the running base height at (wx,wz), return the new height. The parameterization fully owns
        // its own blending — add a delta, blend toward an ABSOLUTE target (so walls are even regardless of vanilla
        // undulation), multiply relief, etc. Return baseH unchanged where the feature is absent. P = this mode's
        // resolved param array for the biome at (wx,wz) (never null when called from ApplyAll). Must be a pure
        // function of (wx,wz)+config → seam-free.
        public abstract float Compose(float baseH, float wx, float wz, WorldGenerator wg, float[] P);

        // Each parameterization's own params; the params EVERY heightmap mode shares are appended after them.
        protected abstract (string name, float def)[] ModeParams { get; }
        (string name, float def)[]? _allParams;
        protected sealed override (string name, float def)[] ParamSpec
        {
            get
            {
                if (_allParams != null) return _allParams;
                var own = ModeParams; var all = new (string, float)[own.Length + 1];
                own.CopyTo(all, 0);
                all[own.Length] = ("ashlandsedgefade", 0f);   // fade this mode's whole effect to 0 over this many m inside the Ashlands border (0 = off)
                return _allParams = all;
            }
        }
        int EdgeFadeIdx => ModeParams.Length;

        // THE per-mode step (ApplyAll and DunesHeightmap.DeltaAt both use it): the mode's Compose, then the shared fades.
        internal float ComposeFaded(float before, float wx, float wz, WorldGenerator wg, float[] P)
        {
            float h = Compose(before, wx, wz, wg, P);
            int efi = EdgeFadeIdx;
            if (efi < P.Length && P[efi] > 0f) h = before + (h - before) * AshlandsEdgeFade(wx, wz, P[efi]);
            return h;
        }

        // 0 at/outside vanilla's Ashlands border, 1 once fadeM metres inside it (GetAshlandsOceanGradient = signed metres/300).
        static float AshlandsEdgeFade(float wx, float wz, float fadeM)
        {
            float d = WorldGenerator.GetAshlandsOceanGradient(wx, wz) * 300f;
            float t = Mathf.Clamp01(d / fadeM);
            return t * t * (3f - 2f * t);
        }

        // Heightmap modes act at the surface level, so they contribute NO SDF to the voxel compose.
        public override void BakeColumn(ref CarveBuffers cb, in BakeCellArgs args)
        {
            var outCol = cb.bkModeAux![PipelineIndex][0];
            int baseIdx = args.cellIdx * args.bh;
            for (int cy = 0; cy < args.bh; cy++) outCol[baseIdx + cy] = 0f;
        }

        // THE generic entry point carve.cs calls. Composes every active heightmap mode onto a base height, in order.
        internal static float ApplyAll(float h, float wx, float wz, WorldGenerator? wg)
        {
            if (wg == null) return h;
            var pipe = Plugin._pipeline;
            if (pipe == null || pipe.Length == 0) return h;
            // WORLD-EDGE FADE: past the playable radius vanilla's edge height-falloff goes extreme; a feature out there
            // hangs off the rim and blows up the carve (zone saturates / corks). Drop all heightmap features before the
            // edge and taper the last band so nothing clips the world rim.
            float d2 = wx * wx + wz * wz;
            if (d2 >= WorldEdgeRadius * WorldEdgeRadius) return h;
            Plugin._biomeParams.TryGetValue(wg.GetBiome(wx, wz), out var bp);   // may be null for unmodified biomes
            VanillaBase = h;   // snapshot vanilla so later modes can see how much EARLIER modes already displaced the surface
            for (int k = 0; k < pipe.Length; k++)
            {
                if (pipe[k] is not HeightmapMode hm) continue;
                int mi = hm.PipelineIndex;
                if (mi < 0) continue;
                float[]? P = (bp != null && mi < bp.Length) ? bp[mi] : null;
                if (P == null || P.Length == 0 || P[0] <= 0f)
                {
                    // Not enabled in THIS biome. INVADING modes (big landmark calderas) run anyway using their SEED-biome
                    // params — centres still seed only in the seed biome (SitesNear gate), but the footprint crosses out
                    // into adjacent biomes as a whole landform. Non-invading modes just skip here.
                    if (!hm.Invades) continue;
                    P = hm.SeedParams();
                    if (P == null || P.Length == 0 || P[0] <= 0f) continue;
                }
                float before = h;
                h = hm.ComposeFaded(before, wx, wz, wg, P);
                // measure over/underflow: NaN/Inf OR an implausible DELTA from vanilla (a caldera can't move the surface
                // ~400m+). A −900m datum is finite and small-magnitude but still explodes ComputeYBounds → cork.
                if (_anomalyN < 40 && (float.IsNaN(h) || float.IsInfinity(h) || Mathf.Abs(h - VanillaBase) > 400f) && !IsBad(before))
                {
                    _anomalyN++;
                    Plugin.Log.LogWarning($"[PT-anomaly] {hm.GetType().Name} @({wx:F0},{wz:F0}) biome={wg.GetBiome(wx, wz)} invade={hm.Invades}: {before:F1} -> {h} (Δ{h - before:F1}) | vanilla={VanillaBase:F1}");
                }
            }
            // taper the composed delta to zero across the last band before the world edge
            float ef = (WorldEdgeRadius - Mathf.Sqrt(d2)) / WorldEdgeFade;
            if (ef < 1f) { ef = ef < 0f ? 0f : ef; ef = ef * ef * (3f - 2f * ef); h = VanillaBase + (h - VanillaBase) * ef; }
            return h;
        }

        // Valheim playable radius ≈ 10000 (edge falloff beyond); fade heightmap features out over the last band.
        const float WorldEdgeRadius = 10000f;
        const float WorldEdgeFade   = 500f;

        // numerical-anomaly measurement (over/underflow hunt): rate-limited so a bad zone doesn't spam the log.
        internal static int _anomalyN;
        internal static bool IsBad(float v) => float.IsNaN(v) || float.IsInfinity(v) || v > 1e5f || v < -1e5f;

        // Whether this mode INVADES across biome boundaries (applies wherever its footprint reaches, not just in the
        // biomes it's enabled in). Calderas override this → giant landmarks that cross into adjacent biomes.
        public virtual bool Invades => false;

        // The param block from the (first) biome this mode is enabled in — used by invading modes to compose in a
        // biome where the mode isn't locally enabled.
        internal float[]? SeedParams()
        {
            int mi = PipelineIndex;
            foreach (var kv in Plugin._biomeParams)
            {
                var bp = kv.Value;
                if (bp != null && mi >= 0 && mi < bp.Length && bp[mi] != null && bp[mi].Length > 0 && bp[mi][0] > 0f) return bp[mi];
            }
            return null;
        }

        // Vanilla (un-composed) height at the current column, set by ApplyAll before any mode runs. Lets a later mode
        // (e.g. dunes) see the cumulative displacement from EARLIER modes (e.g. a caldera) WITHOUT referencing them.
        [System.ThreadStatic] internal static float VanillaBase;


        // ---- shared deterministic value-noise / fBM for every heightmap parameterization ----
        protected static float VHash(int ix, int iz, int seed)
        {
            uint n = (uint)(ix * 374761393) + (uint)(iz * 668265263) + (uint)(seed * 1442695041);
            n = (n ^ (n >> 13)) * 1274126177u; n ^= n >> 16;
            return (n & 0xFFFFFF) / 16777215f;
        }
        protected static float VNoise(float x, float z, int seed)
        {
            int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z); float fx = x - ix, fz = z - iz;
            float a = VHash(ix, iz, seed), b = VHash(ix + 1, iz, seed), c = VHash(ix, iz + 1, seed), d = VHash(ix + 1, iz + 1, seed);
            float u = Smooth01(fx), v = Smooth01(fz);
            return (a * (1 - u) + b * u) * (1 - v) + (c * (1 - u) + d * u) * v;
        }
        protected static float FBM(float x, float z, int seed, int oct)
        {
            float s = 0f, amp = 0.5f, f = 1f, norm = 0f;
            for (int i = 0; i < oct; i++) { s += amp * (VNoise(x * f, z * f, seed + i * 17) * 2f - 1f); norm += amp; amp *= 0.5f; f *= 2f; }
            return s / norm;
        }
        // Gradient (Perlin) noise, about -0.7..0.7. Quintic fade.
        protected static float GNoise(float x, float z, int seed)
        {
            int ix = Mathf.FloorToInt(x), iz = Mathf.FloorToInt(z); float fx = x - ix, fz = z - iz;
            float G(int i, int j, float dx, float dz) { float a = VHash(i, j, seed) * 6.2831853f; return Mathf.Cos(a) * dx + Mathf.Sin(a) * dz; }
            float u = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f), v = fz * fz * fz * (fz * (fz * 6f - 15f) + 10f);
            float n00 = G(ix, iz, fx, fz), n10 = G(ix + 1, iz, fx - 1f, fz), n01 = G(ix, iz + 1, fx, fz - 1f), n11 = G(ix + 1, iz + 1, fx - 1f, fz - 1f);
            float a0 = n00 + (n10 - n00) * u, a1 = n01 + (n11 - n01) * u;
            return a0 + (a1 - a0) * v;
        }
        protected static float Smooth01(float t) { t = Mathf.Clamp01(t); return t * t * (3f - 2f * t); }

        // Biomes this mode is enabled in (amplitude>0) — the per-point apply gate / site biome mask.
        internal int EnabledBiomeMask()
        {
            int m = 0, mi = PipelineIndex;
            foreach (var kv in Plugin._biomeParams)
            {
                var bp = kv.Value;
                if (bp != null && mi >= 0 && mi < bp.Length && bp[mi] != null && bp[mi].Length > 0 && bp[mi][0] > 0f) m |= (int)kv.Key;
            }
            return m;
        }
    }
}
