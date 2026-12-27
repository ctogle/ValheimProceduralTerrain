using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace ProceduralTerrain
{
    // Measures what PT's shared (plain static, not [ThreadStatic]) fields hold: caches, dictionaries, queues, arrays and
    // the objects inside them, largest first. Runs on its own background thread every IntervalSec (and on pt_memshared),
    // so a big walk never costs a frame. Approximate: object headers ~16B, references 8B, dictionary entries ~24B
    // overhead; an object reachable from two fields counts once, under the first. Collections are read while workers
    // may write them: a plain Dictionary/HashSet that changes mid-walk is reported as "busy" (sized next round).
    internal static class SharedMeter
    {
        const float IntervalSec = 300f;
        const int SampleCap = 4096;          // walk at most this many elements per collection; extrapolate the rest
        static float _next = 120f;
        static int _running;
        static FieldInfo[]? _fields;

        internal static void Tick()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _next) return;
            _next = now + IntervalSec;
            Start("periodic");
        }

        internal static void Start(string why)
        {
            if (Interlocked.Exchange(ref _running, 1) == 1) return;
            var t = new Thread(() => { try { Run(why); } catch (Exception e) { Plugin.Log.LogWarning($"[PT-memshared] failed: {e.Message}"); } finally { _running = 0; } })
                    { IsBackground = true, Name = "PTSharedMeter", Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        static void Run(string why)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _fields ??= typeof(SharedMeter).Assembly.GetTypes()
                .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(f => !f.IsLiteral && !f.IsDefined(typeof(ThreadStaticAttribute), false) && !f.FieldType.IsPrimitive && !f.FieldType.IsEnum && f.FieldType != typeof(string))
                .ToArray();
            var seen = new HashSet<object>(RefEq.Instance);
            var rows = new List<(string name, long bytes, string note)>();
            long total = 0;
            foreach (var f in _fields)
            {
                object? v; try { v = f.GetValue(null); } catch { continue; }
                if (v == null) continue;
                string note = "";
                long b;
                try { b = Size(v, 0, seen, ref note); }
                catch (InvalidOperationException) { b = 0; note = "busy"; }
                catch (Exception e) { b = 0; note = e.GetType().Name; }
                total += b;
                if (b >= 1 << 20 || note == "busy") rows.Add(($"{f.DeclaringType?.Name}.{f.Name}", b, note));
            }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long heap = GC.GetTotalMemory(false);
            var top = rows.OrderByDescending(r => r.bytes).Take(30)
                          .Select(r => $"{r.name}={r.bytes / 1048576.0:F0}MB{(r.note.Length > 0 ? $"({r.note})" : "")}");
            Plugin.Log.LogInfo($"[PT-memshared] {why}: shared total≈{total / 1048576.0:F0}MB of heap {heap / 1048576.0:F0}MB, {_fields.Length} static fields, walked in {ms:F0}ms: {string.Join(" ", top)}");
        }

        static long Size(object v, int depth, HashSet<object> seen, ref string note)
        {
            if (depth > 8) return 0;
            var t = v.GetType();
            if (!t.IsValueType && !seen.Add(v)) return 0;
            if (v is string s) return 24 + 2L * s.Length;
            if (t.IsPrimitive || t.IsEnum || v is Type || v is Delegate || v is MemberInfo || v is UnityEngine.Object) return 0;
            if (v is Array a)
            {
                var et = t.GetElementType()!;
                if (et.IsPrimitive) return 24 + a.LongLength * System.Runtime.InteropServices.Marshal.SizeOf(et);
                long b = 24 + a.LongLength * (et.IsValueType ? 16 : IntPtr.Size);
                if (!et.IsPrimitive && !et.IsEnum) b += Elements(a, a.LongLength, depth, seen, ref note);
                return b;
            }
            if (v is IDictionary d)
            {
                long n = d.Count;
                long b = 64 + n * 24;
                b += Elements(Entries(d), 2 * n, depth, seen, ref note);
                return b;
            }
            if (v is IEnumerable en && t.IsGenericType)
            {
                long n = (t.GetProperty("Count")?.GetValue(v) as int?) ?? 0;
                long b = 64 + n * 16;
                b += Elements(en, n, depth, seen, ref note);
                return b;
            }
            long sum = t.IsValueType ? 0 : 16;
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var ft = f.FieldType;
                if (ft.IsPrimitive || ft.IsEnum) { sum += ft.IsPrimitive ? System.Runtime.InteropServices.Marshal.SizeOf(ft) : 4; continue; }
                object? fv; try { fv = f.GetValue(v); } catch { continue; }
                if (fv == null) { sum += IntPtr.Size; continue; }
                sum += Size(fv, depth + 1, seen, ref note);
            }
            return sum;
        }

        static IEnumerable Entries(IDictionary d)
        {
            foreach (DictionaryEntry e in d) { yield return e.Key; if (e.Value != null) yield return e.Value; }
        }

        // Size the elements (sampled past SampleCap items, extrapolated to n items; a dictionary passes 2×count: key+value).
        static long Elements(IEnumerable items, long n, int depth, HashSet<object> seen, ref string note)
        {
            long b = 0; int k = 0;
            foreach (var e in items)
            {
                if (e == null) continue;
                if (++k > SampleCap) break;
                b += Size(e, depth + 1, seen, ref note);
            }
            if (k > SampleCap && n > 0) { b = (long)(b * (double)n / (k - 1)); note = "sampled"; }
            return b;
        }

        sealed class RefEq : IEqualityComparer<object>
        {
            internal static readonly RefEq Instance = new();
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
