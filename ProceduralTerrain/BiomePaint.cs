using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // BIOME REPAINT for risen ocean-caldera islands. An ocean caldera that breached sea level is dry land, but the
    // Ocean biome carries no vegetation / locations / spawns → the island is barren. Vanilla's content systems
    // (ZoneSystem.GenerateLocations, PlaceVegetation, SpawnSystem) all decide what to place by querying GetBiome, so
    // repainting the above-sea ocean surface as a LAND biome makes ALL of them dress the island natively. Start simple:
    // above-sea ocean → Black Forest.
    //
    // CRITICAL guard: GetBiome ALSO feeds HEIGHT generation (HeightmapBuilder: GetBiome → GetBiomeHeight), so an
    // unguarded repaint would recompute the island as Black-Forest terrain and recurse (GetHeight → GetBiome →
    // GetHeight). _in makes every NESTED GetBiome return the real Ocean, so all height/datum math (including the
    // caldera's own seabed datum) sees Ocean and the caldera shape is preserved — only the top-level CONTENT queries
    // get the repainted biome. Determinism: pure function of (x,z) (GetHeight is), so every system agrees seam-free.
    [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiome), new[] { typeof(float), typeof(float), typeof(float), typeof(bool) })]
    static class OceanIslandBiomePatch
    {
        const float SeaLevel = 30f;
        const int CoarseShift = 5;   // 32 m cells — the island check is stable at km scale
        [System.ThreadStatic] static bool _in;
        [System.ThreadStatic] static int _cx, _cz; [System.ThreadStatic] static bool _cValid, _cIsland;

        static void Postfix(float wx, float wy, ref Heightmap.Biome __result)   // wy is world Z
        {
            if (__result != Heightmap.Biome.Ocean || _in || !Plugin._canvasInjection) return;
            // COARSE-CELL cache: GetHeight-per-ocean-query was a huge global cost. The island check is stable across a
            // 32 m cell → compute it once per cell, reuse for the rest.
            int cx = Mathf.FloorToInt(wx) >> CoarseShift, cz = Mathf.FloorToInt(wy) >> CoarseShift;
            if (_cValid && cx == _cx && cz == _cz) { if (_cIsland) __result = Heightmap.Biome.BlackForest; return; }
            var wg = WorldGenerator.instance;
            if (wg == null) return;
            _in = true;
            bool island;
            // composed surface (ocean caldera folded in). >sea ⇒ a risen island (vanilla ocean floor is below sea).
            try { island = wg.GetHeight(wx, wy) > SeaLevel + 1.5f; }
            finally { _in = false; }
            _cx = cx; _cz = cz; _cValid = true; _cIsland = island;
            if (island) __result = Heightmap.Biome.BlackForest;
        }
    }
}
