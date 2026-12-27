using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace ProceduralTerrain
{
    // Measures what THIS thread's [ThreadStatic] fields hold (arrays, jagged arrays, lists, and arrays inside struct/class
    // fields such as CarveBuffers), largest first. Logged after a worker's first few carves: the per-worker resident scratch.
    internal static class ScratchMeter
    {
        static FieldInfo[]? _fields;
        [ThreadStatic] static int _logged;

        internal static void MaybeLog(string where)
        {
            if (_logged >= 3) return;
            _logged++;
            _fields ??= typeof(ScratchMeter).Assembly.GetTypes()
                .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(f => f.IsDefined(typeof(ThreadStaticAttribute), false)).ToArray();
            var rows = new List<(string name, long bytes)>();
            long total = 0;
            foreach (var f in _fields)
            {
                object? v; try { v = f.GetValue(null); } catch { continue; }
                if (v == null) continue;
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                long b = Size(v, 0, seen, rows, $"{f.DeclaringType?.Name}.{f.Name}");
                if (b > 0) total += b;
            }
            var top = rows.Where(r => r.bytes >= 1 << 20).OrderByDescending(r => r.bytes).Take(25)
                          .Select(r => $"{r.name}={r.bytes / 1048576.0:F0}MB");
            Plugin.Log.LogInfo($"[PT-scratch] {where} thread={System.Threading.Thread.CurrentThread.Name ?? System.Threading.Thread.CurrentThread.ManagedThreadId.ToString()} total={total / 1048576.0:F0}MB in {_fields.Length} threadstatic fields: {string.Join(" ", top)}");
        }

        // Bytes reachable through arrays/lists (and one level into struct/class fields). Records named leaves into rows.
        static long Size(object v, int depth, HashSet<object> seen, List<(string, long)> rows, string name)
        {
            if (depth > 4) return 0;
            var t = v.GetType();
            if (!t.IsValueType && !seen.Add(v)) return 0;
            if (v is Array a)
            {
                var et = t.GetElementType()!;
                long b;
                if (et.IsPrimitive) b = (long)a.LongLength * System.Runtime.InteropServices.Marshal.SizeOf(et);
                else { b = (long)a.LongLength * IntPtr.Size; foreach (var e in a) if (e != null) b += Size(e, depth + 1, seen, null!, name); }
                if (rows != null) rows.Add((name, b));
                return b;
            }
            if (v is IList l && t.IsGenericType)
            {
                long b = 0;
                var cap = t.GetProperty("Capacity")?.GetValue(v) as int? ?? l.Count;
                var et = t.GetGenericArguments()[0];
                b += (long)cap * (et.IsPrimitive ? System.Runtime.InteropServices.Marshal.SizeOf(et) : et.IsValueType ? 16 : IntPtr.Size);
                if (!et.IsPrimitive) foreach (var e in l) if (e != null && !(e is string)) b += Size(e, depth + 1, seen, null!, name);
                if (rows != null) rows.Add((name, b));
                return b;
            }
            if (v is string || t.IsPrimitive || t.IsEnum || v is IDictionary) return 0;
            if (depth >= 2) return 0;
            long sum = 0;
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                object? fv; try { fv = f.GetValue(v); } catch { continue; }
                if (fv == null) continue;
                sum += Size(fv, depth + 1, seen, rows, $"{name}.{f.Name}");
            }
            return sum;
        }

        sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceEqualityComparer Instance = new();
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
