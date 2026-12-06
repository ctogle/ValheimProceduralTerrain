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
            if (!Plugin._biomeParams.TryGetValue(wg.GetBiome(wx, wz), out var bp) || bp == null) return h;
            VanillaBase = h;   // snapshot vanilla so later modes can see how much EARLIER modes already displaced the surface
            for (int k = 0; k < pipe.Length; k++)
            {
                if (pipe[k] is not HeightmapMode hm) continue;
                int mi = hm.PipelineIndex;
                if (mi < 0 || mi >= bp.Length) continue;
                var P = bp[mi];
                if (P == null || P.Length == 0 || P[0] <= 0f) continue;   // mode absent/off in this biome (amplitude gate)
                float before = h;
                float after = hm.Compose(before, wx, wz, wg, P);
                // GENERAL biome-edge fade: where a mode actually contributed near its biome boundary, taper its delta
                // to 0 across the edge instead of hard-clipping where the mode isn't enabled (ocean calderas bleed into
                // a coast; dunes fade at the AshLands edge). No-op in biome interiors (cheap GetBiomeArea gate).
                if (after != before)
                {
                    float ef = BiomeEdgeFade(wx, wz, wg, hm.EnabledBiomeMask());
                    if (ef < 1f) after = before + (after - before) * ef;
                }
                h = after;
            }
            return h;
        }

        // Vanilla (un-composed) height at the current column, set by ApplyAll before any mode runs. Lets a later mode
        // (e.g. dunes) see the cumulative displacement from EARLIER modes (e.g. a caldera) WITHOUT referencing them.
        [System.ThreadStatic] internal static float VanillaBase;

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

        // 1 fully inside an in-mask biome → 0 across the edge. Gated on GetBiomeArea==Edge so interiors pay ~nothing.
        internal static float BiomeEdgeFade(float wx, float wz, WorldGenerator wg, int mask)
        {
            if (mask == 0) return 1f;
            if (wg.GetBiomeArea(new Vector3(wx, 0f, wz)) != Heightmap.BiomeArea.Edge) return 1f;
            int inb = 0; const int N = 6; const float rr = 40f;
            for (int i = 0; i < N; i++)
            {
                float a = i * (6.2831853f / N);
                if ((mask & (int)wg.GetBiome(wx + rr * Mathf.Cos(a), wz + rr * Mathf.Sin(a))) != 0) inb++;
            }
            float t = inb / (float)N; return t * t * (3f - 2f * t);
        }
    }
}
