using System;
using UnityEngine;

namespace ProceduralTerrain
{
    // ── pt_eiktest ───────────────────────────────────────────────────────────────────────────────────────────────
    // For each zone in an n×n block: carve at full bake res with eikonalmode=permode, lazy, then end (caches cleared before
    // each, so neither run reuses a field built by the other). Compares the post-blur, pre-island field's solid/air sign
    // over the zone's OWNED columns, and reports setup time, eikonal time and the number of redistance passes.
    public partial class Plugin
    {
        static void EikTestRun(int cox, int coz, int n)
        {
            const int W = 64;
            int overlap = _overlap;
            try
            {
                _coarseOverrideXZ = _bakeCoarseXZ; _coarseOverrideY = _bakeCoarseY;
                _forceFreshCarve = true; _captureField = true;
                var wg = WorldGenerator.instance; float s = ActiveScale();
                int half = n / 2;
                long totFlipL = 0, totFlipE = 0, totSolid = 0; int zones = 0, runsP = 0, runsL = 0, runsE = 0;
                double setP = 0, setL = 0, setE = 0, eikP = 0, eikL = 0, eikE = 0;
                for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    int ox = cox + (i - half) * W, oz = coz + (j - half) * W;
                    if (ZonePrefetcher.IsFarZone(ox, oz)) continue;
                    var (yLo, yHi) = ComputeYBoundsPublic(ox, oz, W, s, wg);

                    bool[]? Run(int mode, out int bw, out int bh, out double setMs, out double eikMs, out int runs)
                    {
                        _noNbrReuse = true;   // build every field fresh (the capture is pre-island, so face caches don't matter)
                        _eikModeOverride = mode; _capSolid = null; _capEikRuns = 0; _capEikRunsAtCap = 0;
                        Carve(null, ox, oz, W, yLo, yHi);
                        bw = _capBw; bh = _capBh; setMs = _capSetupMs; eikMs = _capEikMs; runs = _capEikRunsAtCap;
                        return _capSolid;
                    }
                    var P = Run(1, out var bwP, out var bhP, out var sP, out var eP, out var rP);
                    var L = Run(2, out var bwL, out var bhL, out var sL, out var eL, out var rL);
                    var E = Run(3, out var bwE, out var bhE, out var sE, out var eE, out var rE);
                    if (P == null || L == null || E == null || bwP != bwL || bhP != bhL || bwP != bwE || bhP != bhE)
                    { Log.LogInfo($"[PT-eiktest] ({ox},{oz}) skipped — no field captured or shape differs (P={P != null} L={L != null} E={E != null})"); continue; }

                    int bw = bwP, bh = bhP, stX = bh * bw; long solid = 0;
                    (long flip, long surf) Diff(bool[] X)
                    {
                        long f = 0, sf = 0;
                        for (int cx = overlap; cx < overlap + W; cx++)
                        for (int cz = overlap; cz < overlap + W; cz++)
                        for (int cy = 0; cy < bh; cy++)
                        {
                            int k = cx * stX + cy * bw + cz;
                            if (P[k] != X[k])
                            {
                                f++;
                                // next to a permode surface (a ±1 voxel shift) vs a new/lost feature
                                if ((cy > 0 && P[k - bw] != P[k]) || (cy < bh - 1 && P[k + bw] != P[k])) sf++;
                            }
                        }
                        return (f, sf);
                    }
                    for (int cx = overlap; cx < overlap + W; cx++)
                    for (int cz = overlap; cz < overlap + W; cz++)
                    for (int cy = 0; cy < bh; cy++) if (P[cx * stX + cy * bw + cz]) solid++;
                    var (fL, sfL) = Diff(L); var (fE, sfE) = Diff(E);
                    string Pct(long f) => solid > 0 ? (100.0 * f / solid).ToString("F3") : "0";
                    zones++; totFlipL += fL; totFlipE += fE; totSolid += solid;
                    setP += sP; setL += sL; setE += sE; eikP += eP; eikL += eL; eikE += eE; runsP += rP; runsL += rL; runsE += rE;
                    Log.LogInfo($"[PT-eiktest] ({ox},{oz}) vs permode: lazy flipped={fL} ({Pct(fL)}%, {sfL} at a surface)  end flipped={fE} ({Pct(fE)}%, {sfE} at a surface)  setup ms permode/lazy/end={sP:F0}/{sL:F0}/{sE:F0}  eikonal ms {eP:F0}/{eL:F0}/{eE:F0}  passes {rP}/{rL}/{rE}");
                }
                Log.LogInfo($"[PT-eiktest] TOTAL {zones} zones around ({cox},{coz}): vs permode flipped lazy={totFlipL} ({(totSolid > 0 ? 100.0 * totFlipL / totSolid : 0):F3}%) end={totFlipE} ({(totSolid > 0 ? 100.0 * totFlipE / totSolid : 0):F3}%)  setup ms permode/lazy/end={setP:F0}/{setL:F0}/{setE:F0}  eikonal ms {eikP:F0}/{eikL:F0}/{eikE:F0}  passes {runsP}/{runsL}/{runsE}");
            }
            catch (Exception e) { Log.LogWarning($"[PT-eiktest] failed: {e}"); }
            finally { _coarseOverrideXZ = 0; _coarseOverrideY = 0; _forceFreshCarve = false; _captureField = false; _eikModeOverride = 0; _capSolid = null; _noNbrReuse = false; }
        }
    }
}
