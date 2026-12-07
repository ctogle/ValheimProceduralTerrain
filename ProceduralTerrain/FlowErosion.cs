using System;

namespace ProceduralTerrain
{
    // GENERIC flow-accumulation erosion operator — feature-agnostic, reusable by any heightmap feature.
    //
    // Give it:
    //   vis   = the visible surface you want to carve (row-major float[N*N]).
    //   route = the surface that dictates WHERE water flows. Usually vis plus a bias (e.g. a radial downslope for a
    //           caldera/cone so drainage runs out in spokes); pass the same array as vis for pure gravity on vis.
    //   mask  = per-cell carve weight in [0,1] (0 = never incise here, e.g. a basin floor you want left smooth).
    // Returns:
    //   delta = row-major float[N*N], each <= 0, the incision to ADD to vis. (delta, not the eroded surface.)
    //
    // Pipeline: priority-flood the route surface (Barnes 2014) so every cell drains to the border → MFD accumulation
    // (multiple-flow-direction: spread each cell's area to all lower neighbours by slope weight, which avoids the
    // 8-direction staircase of D8) → stream-power incision cut = K·area^m·mask → box-blur to remove residual grid.
    internal static class FlowErosion
    {
        static readonly int[] DX = { -1, 1, 0, 0, -1, -1, 1, 1 };
        static readonly int[] DY = { 0, 0, -1, 1, -1, 1, -1, 1 };
        static readonly float[] DD = { 1f, 1f, 1f, 1f, 1.41421356f, 1.41421356f, 1.41421356f, 1.41421356f };

        public static float[] Erode(float[] vis, float[] route, float[] mask, int N,
                                    float K, float m, float accumPow, int blurPasses)
        {
            int n = N * N;
            // ---- priority-flood the route surface -> filled heights with a guaranteed downhill path to the edge ----
            var filled = new float[n];
            Array.Copy(route, filled, n);
            var seen = new bool[n];
            var heap = new MinHeap(n);
            const float EPS = 1e-4f;
            for (int x = 0; x < N; x++) { Push(heap, seen, route, 0 * N + x); Push(heap, seen, route, (N - 1) * N + x); }
            for (int y = 0; y < N; y++) { Push(heap, seen, route, y * N + 0); Push(heap, seen, route, y * N + (N - 1)); }
            while (heap.Count > 0)
            {
                heap.Pop(out float h, out int idx);
                if (h > filled[idx]) filled[idx] = h;
                int cy = idx / N, cx = idx - cy * N;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + DX[k], ny = cy + DY[k];
                    if (nx < 0 || nx >= N || ny < 0 || ny >= N) continue;
                    int ni = ny * N + nx;
                    if (seen[ni]) continue;
                    seen[ni] = true;
                    float nh = route[ni] > h + EPS ? route[ni] : h + EPS;
                    filled[ni] = nh; heap.Push(nh, ni);
                }
            }
            // ---- order cells high -> low by filled height ----
            // Key-based sort (Array.Sort(keys, items) → fast primitive introsort) instead of a delegate comparator,
            // which fired millions of virtual calls on a big grid (dominated the ~690ms build time). Sort ascending by
            // -filled = descending by filled.
            var order = new int[n];
            var keys = new float[n];
            for (int i = 0; i < n; i++) { order[i] = i; keys[i] = -filled[i]; }
            Array.Sort(keys, order);
            // ---- MFD accumulation ----
            var area = new float[n];
            for (int i = 0; i < n; i++) area[i] = 1f;
            var wtmp = new float[8]; var itmp = new int[8];
            foreach (int idx in order)
            {
                int cy = idx / N, cx = idx - cy * N; float fi = filled[idx], tot = 0f; int cnt = 0;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + DX[k], ny = cy + DY[k];
                    if (nx < 0 || nx >= N || ny < 0 || ny >= N) continue;
                    int ni = ny * N + nx; float s = (fi - filled[ni]) / DD[k];
                    if (s > 0f) { float w = Pow(s, accumPow); wtmp[cnt] = w; itmp[cnt] = ni; tot += w; cnt++; }
                }
                if (tot > 0f) { float a = area[idx]; for (int j = 0; j < cnt; j++) area[itmp[j]] += a * wtmp[j] / tot; }
            }
            // ---- stream-power incision, masked ----
            var cut = new float[n];
            for (int i = 0; i < n; i++) cut[i] = K * Pow(area[i], m) * mask[i];
            // ---- box-blur the incision to shed any residual grid staircase ----
            for (int p = 0; p < blurPasses; p++)
            {
                var nc = new float[n]; Array.Copy(cut, nc, n);
                for (int y = 1; y < N - 1; y++)
                    for (int x = 1; x < N - 1; x++)
                    {
                        int i = y * N + x;
                        nc[i] = (cut[i] * 4f + cut[i - 1] + cut[i + 1] + cut[i - N] + cut[i + N]) / 8f;
                    }
                cut = nc;
            }
            var delta = new float[n];
            for (int i = 0; i < n; i++) delta[i] = -cut[i];
            return delta;
        }

        static void Push(MinHeap heap, bool[] seen, float[] route, int idx)
        { if (!seen[idx]) { seen[idx] = true; heap.Push(route[idx], idx); } }

        static float Pow(float b, float e)
        { return e == 0.5f ? (float)Math.Sqrt(b) : (float)Math.Pow(b, e); }

        // tiny array-backed binary min-heap of (key,value) — PriorityQueue isn't in netstandard2.1
        sealed class MinHeap
        {
            float[] _k; int[] _v; int _n;
            public MinHeap(int cap) { _k = new float[cap + 1]; _v = new int[cap + 1]; _n = 0; }
            public int Count => _n;
            public void Push(float key, int val)
            {
                if (_n + 1 >= _k.Length) { Array.Resize(ref _k, _k.Length * 2); Array.Resize(ref _v, _v.Length * 2); }
                int i = ++_n; _k[i] = key; _v[i] = val;
                while (i > 1 && _k[i >> 1] > _k[i]) { Swap(i, i >> 1); i >>= 1; }
            }
            public void Pop(out float key, out int val)
            {
                key = _k[1]; val = _v[1]; _k[1] = _k[_n]; _v[1] = _v[_n]; _n--;
                int i = 1;
                while (true)
                {
                    int l = i << 1, r = l + 1, s = i;
                    if (l <= _n && _k[l] < _k[s]) s = l;
                    if (r <= _n && _k[r] < _k[s]) s = r;
                    if (s == i) break; Swap(i, s); i = s;
                }
            }
            void Swap(int a, int b) { var tk = _k[a]; _k[a] = _k[b]; _k[b] = tk; var tv = _v[a]; _v[a] = _v[b]; _v[b] = tv; }
        }
    }
}
