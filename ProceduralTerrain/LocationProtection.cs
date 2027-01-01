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

        // BURY ([Location] bury = Type:depth[-depthMax][:pocket], ...). A listed type lands at top surface - depth
        // (depth rolled per instance from its position when a range is given) instead of on the surface, and is kept
        // OUT of protection. pocket (m of air above the buried floor) is parsed but NOT applied yet. Empty = off.
        internal static readonly Dictionary<int, (float lo, float hi, float pocket)> _buryByHash = new();
        internal static readonly HashSet<int> _buriedLocHashes = new();   // = _buryByHash keys (protection / network filter)
        internal static float BuryDepth(int hash, Vector3 pos)
        {
            if (!_buryByHash.TryGetValue(hash, out var b)) return 0f;
            if (b.hi <= b.lo) return b.lo;
            uint h = unchecked((uint)(Mathf.RoundToInt(pos.x) * 73856093) ^ (uint)(Mathf.RoundToInt(pos.z) * 19349663) ^ (uint)hash);
            h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
            return b.lo + (b.hi - b.lo) * (h / (float)uint.MaxValue);
        }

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
        // Per-type location counts + an order-independent hash of the kept set, so a count change between runs (or
        // between server and client) names WHICH types changed instead of only a total.
        internal static void LocTypeCount(Dictionary<string, (int kept, int buried)> d, ZoneSystem.ZoneLocation? zl, int hash, bool buried)
        {
            string k = zl?.m_prefabName ?? $"<unknown hash {hash}>";
            d.TryGetValue(k, out var c);
            d[k] = buried ? (c.kept, c.buried + 1) : (c.kept + 1, c.buried);
        }
        internal static void LogLocTypes(string who, Dictionary<string, (int kept, int buried)> d)
        {
            long setHash = 0; foreach (var (p, _) in _locationPositions) setHash += (long)(p.x * 73856093f) ^ (long)(p.y * 19349663f);
            var parts = new List<string>();
            foreach (var kv in d.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                parts.Add(kv.Value.buried > 0 ? $"{kv.Key}={kv.Value.kept}+{kv.Value.buried}buried" : $"{kv.Key}={kv.Value.kept}");
            Log.LogInfo($"[PT-loctypes] {who}: {d.Count} types, setHash={setHash:X16}: {string.Join(" ", parts)}");
        }

        internal static void BuildLocationCache()
        {
            if (_locationsCached) return;
            // MAIN-THREAD ONLY: loads location prefabs to measure their TerrainModifier reach (Unity, main-thread-only). The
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
            var types = new Dictionary<string, (int kept, int buried)>();
            var reachByPos = new Dictionary<Vector2, float>();
            foreach (var (pos, extR, hash) in entries)
            {
                var zl = GetZoneLocationByHash(zs, hash);
                if (_buriedLocHashes.Contains(hash)) { buried++; LocTypeCount(types, zl, hash, true); continue; }
                LocTypeCount(types, zl, hash, false);   // buried ruins: NOT protected → dunes cover them
                var p2 = new Vector2(pos.x, pos.z);
                _locationPositions.Add((p2, extR));
                reachByPos[p2] = PrefabModifierReach(GetZoneLocationByHash(zs, hash), hash);
            }
            SetLocationReach(reachByPos);
            LogLocTypes("server-cache", types);
            if (buried > 0) Log.LogInfo($"[ProceduralTerrain] {buried} buried-type location(s) excluded from protection.");
            _locationsCached  = true;
            _hotReloadPending = true;
            WarmCorridorNetworks();   // build the canal corridor network now, off-thread, not on the first canal zone
            Log.LogInfo($"[ProceduralTerrain] Location cache built: {_locationPositions.Count} location(s) loaded.");
        }

        // Per-location reach of the location PREFAB's own TerrainModifiers (max over modifiers of |local XZ| + radius),
        // keyed by location XZ position. Rotation-invariant, so it is the same whether or not the location has spawned.
        // Replaces the live-scene TerrainModifier scan, which made a zone's first carve (before its locations spawned)
        // use a smaller protection radius than later carves. Built on the main thread; workers read a swapped-in copy.
        static volatile Dictionary<Vector2, float> _locReachByPos = new();
        static readonly Dictionary<int, float> _locReachByType = new();

        internal static float PrefabModifierReach(ZoneSystem.ZoneLocation? zloc, int hash)
        {
            if (zloc == null || hash == 0) return 0f;
            if (_locReachByType.TryGetValue(hash, out float cached)) return cached;
            float reach = 0f;
            int nMods = 0; bool loaded = false;
            try
            {
                zloc.m_prefab.Load();
                var root = zloc.m_prefab.Asset;
                loaded = root != null;
                if (root != null)
                {
                    var rt = root.transform;
                    foreach (var tm in root.GetComponentsInChildren<TerrainModifier>(true))
                    {
                        nMods++;
                        Vector3 lp = rt.InverseTransformPoint(tm.transform.position);
                        float r = Mathf.Sqrt(lp.x * lp.x + lp.z * lp.z) + tm.GetRadius();
                        if (r > reach) reach = r;
                    }
                }
                zloc.m_prefab.Release();
                if (Verbose) Log.LogInfo($"[PT-locreach] {zloc.m_prefabName}: loaded={loaded} terrainModifiers={nMods} reach={reach:F1} extR={zloc.m_exteriorRadius:F1}");
            }
            catch (Exception e) { Log.LogWarning($"[PT] prefab modifier reach ({zloc.m_prefabName}): {e.Message}"); }
            _locReachByType[hash] = reach;
            return reach;
        }

        internal static void SetLocationReach(Dictionary<Vector2, float> byPos) => _locReachByPos = byPos;

        // Protection radius for a location = max(exteriorRadius, LocProtectR, reach of its prefab's terrain modifiers),
        // so PT stays out of the whole area the location edits, not just the nominal exterior circle.
        static float LocProtectRadius(Vector2 pos, float extR)
        {
            float r = Mathf.Max(extR, LocProtectR);
            if (_locReachByPos.TryGetValue(pos, out float reach) && reach > r) r = reach;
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

        // avoidlocations: 1 away from every location, 0 inside its protected radius, fading over fadeM outside it.
        // THE per-mode location mask: the carve and the composed surface both use it (via AvoidBlend).
        internal static float AvoidFactor(List<(Vector2 pos, float extR)> locs, float worldX, float worldZ, float fadeM)
        {
            float m = 1f;
            for (int i = 0; i < locs.Count; i++)
            {
                float dx = worldX - locs[i].pos.x, dz = worldZ - locs[i].pos.y;
                float r = Mathf.Max(locs[i].extR, LocProtectR);
                float f = Mathf.Clamp01((Mathf.Sqrt(dx * dx + dz * dz) - r) / fadeM);
                if (f < m) m = f;
            }
            return m;
        }

        // Pull a running column back toward its value before the mode by the mask: inside a location the mode did nothing.
        internal static bool AvoidBlend(float[] run, int baseIdx, float[] before, int beforeIdx, int n, float m)
        {
            if (m >= 1f) return false;
            for (int i = 0; i < n; i++) run[baseIdx + i] = before[beforeIdx + i] + (run[baseIdx + i] - before[beforeIdx + i]) * m;
            return true;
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
