using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BenchmarkDotNet.Attributes;

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// Correctness check of the benchmarks themselves (`--verify`, run before the benchmarks): a case that reads wrong
/// bytes, or writes another value, would still be timed. For every benchmark class it runs the global setup, then
/// every case twice (the second call on reused buffers and targets), and checks that
///  - each serialize case writes as many bytes as its Payload column says (the byte[] API's length);
///  - every case of a category that returns a value returns one deep-equal to the baseline's: Nino, MemoryPack,
///    MessagePack, protobuf-net, System.Text.Json and LuminPack read back the same data, new or in place; the check
///    converts Google.Protobuf messages and nullable wrappers before comparing the data.
/// </summary>
public static class Verify
{
    private static int _checks, _failures;

    public static int Run()
    {
        var classes = typeof(Verify).Assembly.GetTypes()
            .Where(t => t.GetMethods().Any(m => m.IsDefined(typeof(BenchmarkAttribute))))
            // The probes (CpuProbe.cs) time kernels, not cases, and never run in the suite (Program.cs): no payload or
            // value to check, and x86-only setup that fails on Arm64 runners.
            .Where(t => !t.Name.EndsWith("Probe"))
            .OrderBy(t => t.Name);
        foreach (var type in classes)
        {
            var bench = Activator.CreateInstance(type);
            foreach (var setup in type.GetMethods().Where(m => m.IsDefined(typeof(GlobalSetupAttribute))))
                setup.Invoke(bench, null);

            var categories = type.GetMethods()
                .Where(m => m.IsDefined(typeof(BenchmarkAttribute)))
                .GroupBy(m => string.Join(",", m.GetCustomAttribute<BenchmarkCategoryAttribute>()?.Categories ?? []));
            foreach (var category in categories)
                VerifyCategory(type, bench, category.OrderByDescending(m => m.GetCustomAttribute<BenchmarkAttribute>().Baseline));
        }

        Console.WriteLine(_failures == 0 ? $"VERIFY OK ({_checks} checks)" : $"VERIFY FAILED ({_failures} of {_checks} checks)");
        return _failures == 0 ? 0 : 1;
    }

    private static void VerifyCategory(Type type, object bench, IEnumerable<MethodInfo> methods)
    {
        object expected = null;
        string expectedFrom = null;
        foreach (var method in methods)
        {
            var name = $"{type.Name}.{method.Name}";
            object result;
            try
            {
                if (method.GetCustomAttribute<RefillCaseAttribute>() is { } refill)
                    result = VerifyRefill(type, bench, method, refill, name);
                else
                {
                    method.Invoke(bench, null);
                    result = method.Invoke(bench, null);
                }
            }
            catch (TargetInvocationException e)
            {
                Check(name + " throws " + e.InnerException?.GetType().Name + ": " + e.InnerException?.Message, false);
                continue;
            }

            if (BenchmarkPayloadRegistry.TryGet(method.Name, out var size))
            {
                // Serialize cases return the bytes written (int) or the bytes (byte[]).
                var written = result switch { int n => n, byte[] bytes => bytes.Length, _ => -1 };
                Check($"{name} writes {written} bytes, its payload is {size}", written == size);
                continue;
            }

            // Pooled cases return a member of a value already back in the pool.
            if (method.ReturnType == typeof(int) && (type == typeof(PooledTest) || type == typeof(PooledGraphTest))) continue;
            if (expectedFrom == null)
            {
                (expected, expectedFrom) = (result, method.Name);
                Check(name + " returns a value", result != null || method.IsDefined(typeof(ReadsNullAttribute)));
                continue;
            }

#if !NINO_BENCH_V3
            result = ProtobufModel.ReadBack(result, expected?.GetType() ?? method.ReturnType);
#endif
            Check($"{name} reads what {expectedFrom} reads", Same(expected, result, new HashSet<(object, object)>()));
        }
    }

    private static object VerifyRefill(Type type, object bench, MethodInfo method, RefillCaseAttribute refill, string name)
    {
        const BindingFlags fields = BindingFlags.Public | BindingFlags.NonPublic;
        var target = type.GetField(refill.Target, fields | BindingFlags.Instance)!.GetValue(bench);
        var expected = type.GetField(refill.Value, fields | BindingFlags.Static)!.GetValue(null);
        object result = null;
        for (int call = 1; call <= 2; call++)
        {
            result = method.Invoke(bench, null);
            Check($"{name} keeps its target on call {call}", target != null && ReferenceEquals(target, result));
            Check($"{name} refills its target on call {call}", Same(expected, result, new HashSet<(object, object)>()));
        }

        return result;
    }

    private static void Check(string what, bool ok)
    {
        _checks++;
        if (ok) return;
        _failures++;
        Console.WriteLine("FAIL " + what);
    }

    private static bool Same(object a, object b, HashSet<(object, object)> seen)
    {
        a = Normalize(a);
        b = Normalize(b);
        if (a == null || b == null) return a == null && b == null;
        var type = a.GetType();
        if (!type.IsValueType && !seen.Add((a, b))) return true; // a cycle: compared on the way in

        switch (a)
        {
            // MessagePack reads a local DateTime back in UTC: the same instant. It writes an unspecified one as it is,
            // as UTC: the same clock time.
            case DateTime t:
                return b is DateTime u && (t.ToUniversalTime() == u.ToUniversalTime() ||
                                           t.Kind == DateTimeKind.Unspecified && t.Ticks == u.Ticks);
            case StringBuilder s: return b is StringBuilder c && s.ToString() == c.ToString();
            // The integer bag case preserves multiplicity. Its enumeration order depends on how it was filled.
            case ConcurrentBag<int> bag:
                return b is ConcurrentBag<int> other && bag.OrderBy(i => i).SequenceEqual(other.OrderBy(i => i));
            case string or Uri or Version: return a.Equals(b);
        }

        if (Grouping(type) is { } key && !Same(key.GetValue(a), Grouping(b.GetType())?.GetValue(b), seen)) return false;
        if (a is IDictionary da)
            return b is IDictionary db && SameDictionary(da, db, seen);
        if (a is IEnumerable ea)
        {
            if (b is not IEnumerable eb) return false;
            var la = ea.Cast<object>().ToList();
            var lb = eb.Cast<object>().ToList();
            return la.Count == lb.Count && la.Zip(lb).All(p => Same(p.First, p.Second, seen));
        }

        if (type != b.GetType()) return false;
        // Tuples field by field: their Equals compares a class member by reference.
        if (type.IsPrimitive || type.IsEnum || OverridesEquals(type) && a is not ITuple) return a.Equals(b);
        for (var t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
        {
            foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                              BindingFlags.DeclaredOnly))
                if (!Same(field.GetValue(a), field.GetValue(b), seen))
                    return false;
        }

        return true;
    }

    private static bool SameDictionary(IDictionary first, IDictionary second, HashSet<(object, object)> seen)
    {
        if (first.Count != second.Count) return false;
        if (first.Keys.Cast<object>().All(second.Contains))
            return first.Keys.Cast<object>().All(key => Same(first[key], second[key], seen));

        // A read can recreate a key with reference equality. Match each serialized entry exactly once by value.
        var remaining = new List<DictionaryEntry>(second.Count);
        foreach (DictionaryEntry entry in second) remaining.Add(entry);
        foreach (DictionaryEntry entry in first)
        {
            int match = remaining.FindIndex(other =>
            {
                var candidate = new HashSet<(object, object)>(seen);
                return Same(entry.Key, other.Key, candidate) && Same(entry.Value, other.Value, candidate);
            });
            if (match < 0) return false;
            remaining.RemoveAt(match);
        }
        return true;
    }

    /// <summary>The underlying value of a nullable wrapper, memory, sequence or lazy value.</summary>
    private static object Normalize(object value)
    {
        if (value == null) return null;
        var type = value.GetType();
        if (type.GetMethod("ToNullable", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes) is { } toNullable)
            return toNullable.Invoke(value, null);
        if (!type.IsGenericType) return value;
        var definition = type.GetGenericTypeDefinition();
        if (definition == typeof(Lazy<>)) return type.GetProperty("Value")!.GetValue(value);
        if (definition == typeof(Memory<>) || definition == typeof(ReadOnlyMemory<>))
            return type.GetMethod("ToArray")!.Invoke(value, null);
        if (definition == typeof(ReadOnlySequence<>))
            return typeof(BuffersExtensions).GetMethod(nameof(BuffersExtensions.ToArray))!
                .MakeGenericMethod(type.GetGenericArguments()).Invoke(null, [value]);
        return value;
    }

    private static PropertyInfo Grouping(Type type) => type.GetInterfaces()
        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IGrouping<,>))
        ?.GetProperty("Key");

    private static bool OverridesEquals(Type type)
    {
        var equals = type.GetMethod(nameof(Equals), [typeof(object)]);
        return equals != null && equals.DeclaringType != typeof(object) && equals.DeclaringType != typeof(ValueType) &&
               !equals.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute));
    }
}

/// <summary>A baseline case whose value is null (NullableTest's NullableObject): Verify then checks that every other
/// library reads null too, instead of failing the baseline for returning none.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ReadsNullAttribute : Attribute;

/// <summary>An in-place read-only benchmark whose target and source value Verify checks on successive calls.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RefillCaseAttribute(string target, string value) : Attribute
{
    public string Target { get; } = target;
    public string Value { get; } = value;
}
