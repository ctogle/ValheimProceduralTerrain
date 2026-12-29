using HarmonyLib;
using UnityEngine;

namespace ProceduralTerrain
{
    // CANVAS composition: overload the vanilla heightmap at the single root everything derives from
    // (WorldGenerator.GetBiomeHeight → m_heights/m_baseHeights, GetHeight, Voxheim's height input, location placement,
    // vegetation). PT's HEIGHTMAP modes (caldera, future macro features) are composed HERE, so terrain, locations and
    // veg conform to them natively — the Better-Continents model. 3D modes (iso/blobs/tunnels) are NOT here; they stay
    // in the carve. This is the ONLY place heightmap modes are composed: every height read (GroundHeight, ComputeYBounds,
    // ComposedSurfaceHeight, Voxheim) already carries them.
    //
    // Re-entry guard: HeightmapMode.ApplyAll → caldera reads wg.GetHeight (its datum, site seeding) → back into this
    // postfix. The guard makes those nested reads return RAW vanilla (the un-canvased base), so the caldera composes
    // against vanilla, not against itself.
    [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeHeight))]
    static class CanvasInjectionPatch
    {
        // mask is GetBiomeHeight's `out Color mask` → its ALPHA is the AshLands lava/vegetation mask (Heightmap.GetLava
        // reads it). HeightmapMode features can paint it: a flooded caldera forces mask.a=1 over its molten bowl.
        static void Postfix(float wx, float wy, ref Color mask, ref float __result)   // wy is the world Z
        {
            if (Plugin._inCanvas) return;
            var wg = WorldGenerator.instance;
            if (wg == null) return;
            Plugin._inCanvas = true;
            try
            {
                CalderaHeightmap.ResetLava();
                __result = HeightmapMode.ApplyAll(__result, wx, wy, wg);
                float la = CalderaHeightmap.ConsumeLava();
                if (la >= 0f) mask.a = la;
            }
            finally { Plugin._inCanvas = false; }
        }
    }
}
