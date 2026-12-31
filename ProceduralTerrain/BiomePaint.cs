using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // BIOME REPAINT for ocean-caldera islands. The Ocean biome carries no vegetation / locations / spawns, so an ocean
    // caldera that rises out of the sea would be barren. Vanilla's CONTENT systems (locations, vegetation, spawns,
    // clutter, minimap) decide what to place by asking GetBiome, so repainting the caldera's footprint as a land biome
    // dresses the island natively.
    //
    //   WHERE: inside an ocean caldera's owned footprint (CalderaHeightmap.InFootprint), regardless of height, so the
    //          island gets ordinary shores that run below sea level, like any vanilla coast.
    //   WHAT:  the nearest real land biome to the footprint cell (rings out to SearchR), else Meadows.
    //   WHO:   CONTENT only. Terrain generation (vanilla GetHeight / HeightmapBuilder, PT's carve and composed surface)
    //          runs inside TerrainScope and always sees the real Ocean, so heights never depend on the repaint.
    //   Deterministic: a pure function of the 64 m cell (decided at its centre), never of query order.
    [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiome), new[] { typeof(float), typeof(float), typeof(float), typeof(bool) })]
    static class OceanIslandBiomePatch
    {
        const int CellShift = 6;        // 64 m decision cells
        const float SearchR = 1024f, RingStep = 64f;
        const int CacheCap = 4096;
        [System.ThreadStatic] static int _real;   // >0: answer the real biome (terrain generation, or our own lookups)
        [System.ThreadStatic] static Dictionary<long, Heightmap.Biome>? _cells;
        [System.ThreadStatic] static int _cellsGen;
        static volatile int _gen;   // bumped on config reload → every thread drops its cache

        // Terrain generation runs inside this: GetBiome answers the real biome.
        internal static void EnterTerrain() => _real++;
        internal static bool InTerrain => _real > 0;
        internal static void ExitTerrain() => _real--;

        static void Postfix(float wx, float wy, ref Heightmap.Biome __result)   // wy is world Z
        {
            if (__result != Heightmap.Biome.Ocean || _real > 0) return;
            var wg = WorldGenerator.instance;
            if (wg == null) return;
            int cx = Mathf.FloorToInt(wx) >> CellShift, cz = Mathf.FloorToInt(wy) >> CellShift;
            long key = ((long)cx << 32) ^ (uint)cz;
            var cells = _cells ??= new Dictionary<long, Heightmap.Biome>();
            if (_cellsGen != _gen) { cells.Clear(); _cellsGen = _gen; }
            if (!cells.TryGetValue(key, out var b))
            {
                _real++;
                try { b = Decide(wg, (cx << CellShift) + (1 << (CellShift - 1)), (cz << CellShift) + (1 << (CellShift - 1))); }
                finally { _real--; }
                if (cells.Count >= CacheCap) cells.Clear();
                cells[key] = b;
            }
            __result = b;
        }

        // Ocean unless the cell centre is inside an ocean caldera's footprint; then the nearest land biome (else Meadows).
        static Heightmap.Biome Decide(WorldGenerator wg, float x, float z)
        {
            if (!InOceanCaldera(wg, x, z)) return Heightmap.Biome.Ocean;
            for (float r = RingStep; r <= SearchR; r += RingStep)
            {
                int n = Mathf.Max(8, Mathf.CeilToInt(2f * Mathf.PI * r / RingStep));
                for (int k = 0; k < n; k++)
                {
                    float a = k * 2f * Mathf.PI / n;
                    var b = wg.GetBiome(x + r * Mathf.Cos(a), z + r * Mathf.Sin(a));
                    if (b != Heightmap.Biome.Ocean) return b;
                }
            }
            return Heightmap.Biome.Meadows;
        }

        static bool InOceanCaldera(WorldGenerator wg, float x, float z)
        {
            var pipe = Plugin._pipeline;
            if (pipe == null || !Plugin._biomeParams.TryGetValue(Heightmap.Biome.Ocean, out var bp) || bp == null) return false;
            foreach (var m in pipe)
            {
                if (m is not CalderaHeightmap ch) continue;
                int mi = ch.PipelineIndex;
                if (mi < 0 || mi >= bp.Length || bp[mi] == null || bp[mi].Length == 0 || bp[mi][0] <= 0f) continue;
                if (ch.InFootprint(x, z, wg, bp[mi])) return true;
            }
            return false;
        }

        internal static void ClearCache() => _gen++;
    }

    // GetBiomeHeight called directly with a biome (the minimap does: GetBiome → GetBiomeHeight) gets the REAL biome, so
    // every caller sees the terrain's height; the canvas step inside runs in the terrain scope too.
    [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeHeight))]
    static class OceanIslandBiomeHeightPatch
    {
        static void Prefix(WorldGenerator __instance, ref Heightmap.Biome biome, float wx, float wy)
        {
            bool outside = !OceanIslandBiomePatch.InTerrain;
            OceanIslandBiomePatch.EnterTerrain();
            // only undo the repaint (a caller passing some other biome on purpose keeps it)
            if (outside && biome != Heightmap.Biome.Ocean && __instance.GetBiome(wx, wy) == Heightmap.Biome.Ocean) biome = Heightmap.Biome.Ocean;
        }
        static void Finalizer() => OceanIslandBiomePatch.ExitTerrain();
    }

    // Vanilla terrain generation: real biome throughout (heights, terrain tiles, distant LOD).
    [HarmonyPatch]
    static class OceanIslandTerrainScope
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(WorldGenerator), nameof(WorldGenerator.GetHeight), new[] { typeof(float), typeof(float) });
            yield return AccessTools.Method(typeof(WorldGenerator), nameof(WorldGenerator.GetHeight), new[] { typeof(float), typeof(float), typeof(Color).MakeByRefType() });
            yield return AccessTools.Method(typeof(WorldGenerator), nameof(WorldGenerator.GetPregenerationHeight));
            yield return AccessTools.Method(typeof(HeightmapBuilder), "Build");
        }
        static void Prefix() => OceanIslandBiomePatch.EnterTerrain();
        static void Finalizer() => OceanIslandBiomePatch.ExitTerrain();
    }
}
