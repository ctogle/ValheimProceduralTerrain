using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace ProceduralTerrain
{
    public partial class Plugin
    {
        internal static float LocFadeR = 20f; // MIN fade band (m) outside the exterior radius — vanilla→PT blend; actual = max(this, extR*2) via LocFade ([Location] locFadeDist)

        // BURIED RUINS: location TYPE hashes (GetStableHashCode of m_prefabName) that land on the VANILLA base height
        // and are kept OUT of protection, so a heightmap feature (dunes) buries them. Pure placement — no mode convention.
        internal static readonly HashSet<int> _buriedLocHashes = new();

        // ── Location cache ────────────────────────────────────────────────────────
        static List<(Vector3 pos, float extR, int hash)> ReadLocationInstances()
        {
            var result = new List<(Vector3, float, int)>();
            var zs = ZoneSystem.instance;
            if (zs == null || _locationInstancesField == null) return result;
            var dict = _locationInstancesField.GetValue(zs);
            if (dict == null) return result;
            if (dict.GetType().GetProperty("Values")?.GetValue(dict) is not System.Collections.IEnumerable vals) return result;
            FieldInfo? mPos = null, mLoc = null;
            foreach (var inst in vals)
            {
                if (inst == null) continue;
                mPos ??= inst.GetType().GetField("m_position");
                mLoc ??= inst.GetType().GetField("m_location");
                if (mPos?.GetValue(inst) is not Vector3 pos) continue;
                var zloc = mLoc?.GetValue(inst) as ZoneSystem.ZoneLocation;
                float extR = zloc != null ? zloc.m_exteriorRadius : 0f;
                int hash = zloc != null ? StringExtensionMethods.GetStableHashCode(zloc.m_prefabName) : 0;   // location TYPE key (matches m_locationsByHash) → client re-looks-up the ZoneLocation
                result.Add((pos, extR, hash));
            }
            return result;
        }

        // Build the full location set once, gated on ZoneSystem's own completion flag. Location
        // generation runs as a time-sliced coroutine (GenerateLocationsTimeSliced), so m_locationInstances
        // fills incrementally over several frames — reading it early caught a partial set (the "8") and
        // stranded every later location, nearby villages/houses included, outside protection while spawn
        // (generated first) looked fine. LocationsGenerated flips true only when that coroutine finishes,
        // which is exactly what the game itself gates on, so it's the authoritative "all locations in"
        // signal — no fixed delay, no count-stability guessing.
        internal static void BuildLocationCache()
        {
            if (_locationsCached) return;
            // MAIN-THREAD ONLY: reads TerrainModifier.GetAllInstances() + tm.transform (Unity, main-thread-only). The
            // rolling-bake worker reaches here via Carve; let it skip (the bake is PURELY PROCEDURAL — location
            // protection is a live overlay applied in Generate, so the worker never needs the cache). The main thread
            // (Generate / Tick) builds it. Fixes "get_transform can only be called from the main thread".
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != _mainThreadId) return;
            var zs = ZoneSystem.instance;
            if (zs == null || !zs.LocationsGenerated) return;

            var entries = ReadLocationInstances();
            if (entries.Count == 0) return;
            _locationPositions.Clear();
            int buried = 0;
            foreach (var (pos, extR, hash) in entries)
            {
                if (_buriedLocHashes.Contains(hash)) { buried++; continue; }   // buried ruins: NOT protected → dunes cover them
                _locationPositions.Add((new Vector2(pos.x, pos.z), extR));
            }
            if (buried > 0) Log.LogInfo($"[ProceduralTerrain] {buried} buried-type location(s) excluded from protection.");
            _locationsCached  = true;
            _hotReloadPending = true;
            WarmCorridorNetworks();   // build the canal corridor network now, off-thread, not on the first canal zone
            Log.LogInfo($"[ProceduralTerrain] Location cache built: {_locationPositions.Count} location(s) loaded.");
        }

        // Protection radius for a location = max(exteriorRadius, LocProtectR, reach of its own
        // terrain modifiers). Ties the fully-damped inner radius to what the location actually edits
        // (level/smooth/paint footprints can extend past m_exteriorRadius), so PT stays out of the
        // whole edited area, not just the nominal exterior circle.
        // Main-thread copy of every TerrainModifier's XZ position + radius. Prefetch/rolling workers carve off the main
        // thread; calling TerrainModifier.GetAllInstances() there crashed in vanilla's in-place sort ("Failed to
        // compare two elements") when a modifier was destroyed mid-sort, and read transforms off-thread.
        static volatile (Vector2 pos, float r)[] _tmSnapshot = Array.Empty<(Vector2, float)>();
        static int _tmSnapFrame = -1;
        internal static void RefreshTerrainModSnapshot(bool force)
        {
            int f = Time.frameCount;
            if (!force && f == _tmSnapFrame) return;
            _tmSnapFrame = f;
            var mods = TerrainModifier.GetAllInstances();
            var arr = new List<(Vector2, float)>(mods.Count);
            for (int i = 0; i < mods.Count; i++)
            {
                var tm = mods[i];
                if (tm == null) continue;
                var p = tm.transform.position;
                arr.Add((new Vector2(p.x, p.z), tm.GetRadius()));
            }
            _tmSnapshot = arr.ToArray();
        }

        static float LocProtectRadius(Vector2 pos, float extR)
        {
            float r = Mathf.Max(extR, LocProtectR);
            if (System.Threading.Thread.CurrentThread.ManagedThreadId == _mainThreadId) RefreshTerrainModSnapshot(false);
            var mods = _tmSnapshot;   // worker threads must not touch TerrainModifier (vanilla sorts it in place; Unity objects)
            for (int i = 0; i < mods.Length; i++)
            {
                var (p, mr) = mods[i];
                float dx = p.x - pos.x, dz = p.y - pos.y;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                // only count modifiers belonging to (overlapping) this location's footprint
                if (d <= r + mr + 4f)
                {
                    float reach = d + mr;
                    if (reach > r) r = reach;
                }
            }
            return r;
        }

        // Vanilla→PT blend distance OUTSIDE a location's protected radius. At least LocFadeR (the config
        // default), but scales with the location's size so big locations get a proportionally wider, gentler
        // apron that opens the terrain up around them rather than a hard LocFadeR-wide ring.
        internal static float LocFade(float extR) => Mathf.Max(LocFadeR, extR * 2f);

        static float LocFactor((Vector2 pos, float extR) loc, float worldX, float worldZ)
        {
            float dx = worldX - loc.pos.x, dz = worldZ - loc.pos.y;
            float d  = Mathf.Sqrt(dx * dx + dz * dz);
            float r  = Mathf.Max(loc.extR, LocProtectR);
            return Mathf.Clamp01((d - r) / LocFade(loc.extR));
        }

        static float LocDist((Vector2 pos, float extR) loc, float worldX, float worldZ)
        {
            float dx = worldX - loc.pos.x, dz = worldZ - loc.pos.y;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        static float LocationFactor(float worldX, float worldZ, List<(Vector2 pos, float extR)> nearbyLocs)
        {
            if (!_protectLocations || nearbyLocs.Count == 0) return 1f;
            float minFactor = 1f;
            for (int i = 0; i < nearbyLocs.Count; i++)
            {
                float f = LocFactor(nearbyLocs[i], worldX, worldZ);
                if (f < minFactor) minFactor = f;
            }
            return minFactor;
        }
    }

} // namespace ProceduralTerrain
