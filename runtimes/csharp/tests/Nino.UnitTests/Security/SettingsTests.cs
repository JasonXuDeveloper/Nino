#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

namespace Nino.UnitTests;

/// <summary>
/// The limits of <see cref="NinoSettings"/> are frozen the first time Nino uses them, so each case runs in a load
/// context of its own: a fresh copy of Nino.Core, of this assembly and of Nino.UnitTests.Subset (their generated
/// formatters register with that copy), where the case sets the limits before anything reads them. Cases are the static methods of
/// <see cref="SettingsProbes"/>, called by name; they return "ok" or what went wrong.
/// </summary>
[TestClass]
public class SettingsTests
{
    private sealed class Isolated : AssemblyLoadContext
    {
        private readonly string _directory = Path.GetDirectoryName(typeof(SettingsTests).Assembly.Location);

        protected override Assembly Load(AssemblyName name) =>
            name.Name is "Nino.Core" or "Nino.UnitTests" or "Nino.UnitTests.Subset" or "Nino.Immutable" or "Nino.UnityTypes"
                ? LoadFromAssemblyPath(Path.Combine(_directory, name.Name + ".dll"))
                : null;
    }

    /// <summary>Runs a case of <see cref="SettingsProbes"/> in a copy of Nino of its own (for other test classes).</summary>
    public static void RunProbe(string probe, byte[] data = null) => Run(probe, data);

    private static void Run(string probe, byte[] data = null)
    {
        var copy = new Isolated().LoadFromAssemblyPath(typeof(SettingsTests).Assembly.Location);
        Assert.AreNotSame(typeof(NinoSettings).Assembly,
            copy.GetType(typeof(SettingsProbes).FullName)!.GetMethod(nameof(SettingsProbes.CoreAssembly))!.Invoke(null, null));
        // Some probes nest hundreds of levels, more than macOS's 512 KB threads hold in unoptimized code.
        string result = null;
        Rt.OnSmallStack(() => result = (string)copy.GetType(typeof(SettingsProbes).FullName)!.GetMethod(probe)!
            .Invoke(null, new object[] { data }), Rt.DepthLimitStack);
        Assert.AreEqual("ok", result, probe);
    }

    [TestMethod]
    public void DefaultsAreTheLimitsOfBefore()
    {
        // Read in this process (which has used Nino already): the defaults (DefaultMaxDepth is 512), and frozen.
        Assert.AreEqual(NinoSettings.DefaultMaxDepth, NinoSettings.MaxDepth);
        Assert.AreEqual(int.MaxValue, NinoSettings.MaxCollectionLength);
        Assert.AreEqual(NinoSettings.DefaultMaxHashCollisions, NinoSettings.MaxHashCollisions);
    }

    [TestMethod]
    public void SettingALimitAfterFirstUseThrows() => Run(nameof(SettingsProbes.SetAfterUse));

    [TestMethod]
    public void OutOfRangeLimitsAreRejected() => Run(nameof(SettingsProbes.OutOfRange));

    [TestMethod]
    public void CollectionLengthLimit() => Run(nameof(SettingsProbes.CollectionLength));

    [TestMethod]
    public void HashCollisionLimit() => Run(nameof(SettingsProbes.HashCollisions));

    [TestMethod]
    public void CollidingRawSetUnderARaisedLimit() => Run(nameof(SettingsProbes.CollidingRawSet));

    [TestMethod]
    public void DepthLimit()
    {
        // Written here, under the default limit: 300 structs, each holding the next through its list.
        byte[] data = null;
        Rt.OnSmallStack(() => data = NinoSerializer.Serialize(SettingsProbes.Chain(300)), Rt.DepthLimitStack);
        Run(nameof(SettingsProbes.Depth), data);
    }
}

/// <summary>The cases of <see cref="SettingsTests"/>, run in a copy of Nino of their own.</summary>
public static partial class SettingsProbes
{
    public static Assembly CoreAssembly() => typeof(NinoSettings).Assembly;

    public static UntrustedStructNode Chain(int depth)
    {
        var node = new UntrustedStructNode { V = depth, Kids = new List<UntrustedStructNode>() };
        for (int i = depth - 1; i > 0; i--)
            node = new UntrustedStructNode { V = i, Kids = new List<UntrustedStructNode> { node } };
        return node;
    }

    private static string Throws<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            return e.GetType() == typeof(TException) ? null : $"{what}: {e.GetType().Name}: {e.Message}";
        }

        return $"{what}: nothing thrown";
    }

    public static string SetAfterUse(byte[] _)
    {
        NinoSettings.MaxDepth = 300;
        NinoSettings.MaxCollectionLength = 1000;
        NinoDeserializer.Deserialize<List<int>>(NinoSerializer.Serialize(new List<int> { 1 }));
        return Throws<InvalidOperationException>(() => NinoSettings.MaxDepth = 400, "MaxDepth") ??
               Throws<InvalidOperationException>(() => NinoSettings.MaxCollectionLength = 10, "MaxCollectionLength") ??
               (NinoSettings.MaxDepth == 300 && NinoSettings.MaxCollectionLength == 1000 ? "ok" : "changed");
    }

    /// <summary>Keys of one hash code, more than the default limit, read under a raised one.</summary>
    public static string ImmutableCollidingKeys(byte[] _) => UnderRaisedLimit(() =>
        BclTypeTests.SameImmutable(BclTypeTests.CancellingLongs(1000), i => -1L - i));

    /// <inheritdoc cref="ImmutableCollidingKeys"/>
    public static string CollidingRawSet(byte[] _) => UnderRaisedLimit(() =>
        HashTableFillTests.CheckSet(HashTableFillTests.CollidingGuids(200), Guid.Empty));

    private static string UnderRaisedLimit(Action check)
    {
        NinoSettings.MaxHashCollisions = 2000;
        try
        {
            check();
            return "ok";
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    public static string OutOfRange(byte[] _) =>
        Throws<ArgumentOutOfRangeException>(() => NinoSettings.MaxDepth = 127, "MaxDepth 127") ??
        Throws<ArgumentOutOfRangeException>(() => NinoSettings.MaxCollectionLength = -1, "MaxCollectionLength -1") ??
        Throws<ArgumentOutOfRangeException>(() => NinoSettings.MaxHashCollisions = 0, "MaxHashCollisions 0") ??
        "ok";

    public static string CollectionLength(byte[] _)
    {
        NinoSettings.MaxCollectionLength = 3;
        static byte[] Bytes<T>(T value) => NinoSerializer.Serialize(value);
        // Written before any read: the writer has no length limit.
        var list4 = Bytes(new List<int> { 1, 2, 3, 4 });
        var array4 = Bytes(new[] { 1, 2, 3, 4 });
        var strings4 = Bytes(new[] { "a", "b", "c", "d" });
        var map4 = Bytes(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3, [4] = 4 });
        var grid = Bytes(new int[2, 2]);
        var holder = Bytes(new UntrustedStructNode { Kids = new List<UntrustedStructNode> { new(), new(), new(), new() } });
        if (NinoDeserializer.Deserialize<List<int>>(Bytes(new List<int> { 1, 2, 3 })).Count != 3 ||
            NinoDeserializer.Deserialize<int[]>(Bytes(new[] { 1, 2, 3 })).Length != 3 ||
            NinoDeserializer.Deserialize<int[]>(Bytes((int[])null)) != null ||
            NinoDeserializer.Deserialize<List<string>>(Bytes((List<string>)null)) != null)
            return "a length within the limit was not read";
        int[] existing = new int[1];
        return Throws<NinoDataException>(() => NinoDeserializer.Deserialize<List<int>>(list4), "List<int>") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<int[]>(array4), "int[]") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize(array4, ref existing), "int[] into one") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<string[]>(strings4), "string[]") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<int, int>>(map4), "Dictionary") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<int[,]>(grid), "int[,]") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<UntrustedStructNode>(holder), "member") ??
               "ok";
    }

    public static string HashCollisions(byte[] _)
    {
        NinoSettings.MaxHashCollisions = 3;
        // Longs whose halves cancel out: all hash to 0. Four in one bucket (the last finds 3) are read, five are not.
        long Key(int i, int hash) => (long)i << 32 | (uint)(i ^ hash);
        long[] Keys(int count) => Enumerable.Range(1, count).Select(i => Key(i, 0)).ToArray();
        byte[] Bytes<T>(T value) => NinoSerializer.Serialize(value);
        var map4 = Bytes(Keys(4).ToDictionary(k => k, k => 1));
        var set4 = Bytes(Keys(4).ToHashSet());
        var ints4 = Bytes(HashFloodingTests.CollidingInts(4));
        var map5 = Bytes(Keys(5).ToDictionary(k => k, k => 1));
        var set5 = Bytes(Keys(5).ToHashSet());
        var ints5 = Bytes(HashFloodingTests.CollidingInts(5));
        var names5 = Bytes(Keys(5).ToDictionary(k => k, k => "v"));
        var objects5 = Bytes(Enumerable.Range(0, 5).ToDictionary(i => new FloodKey { Id = i * 7 }, i => i));
        var spread = Bytes(Enumerable.Range(0, 1000).ToHashSet());
        if (NinoDeserializer.Deserialize<Dictionary<long, int>>(map4).Count != 4 ||
            NinoDeserializer.Deserialize<HashSet<long>>(set4).Count != 4 ||
            NinoDeserializer.Deserialize<HashSet<int>>(ints4).Count != 4 ||
            NinoDeserializer.Deserialize<HashSet<int>>(spread).Count != 1000)
            return "keys within the limit were not read";
        // Four keys in one bucket and two in each of ten: more collisions than the limit, but not in one bucket.
        var within = Keys(4).Concat(Enumerable.Range(2, 20).Select(i => Key(i % 2 + 1, i / 2))).ToArray();
        var refilled = within.ToDictionary(k => k, k => -1);
        NinoDeserializer.Deserialize(Bytes(within.ToDictionary(k => k, k => 1)), ref refilled);
        if (refilled.Count != within.Length || within.Any(k => refilled[k] != 1))
            return "a refill within the limit was not read";
        // The map's own keys in order: its values are read in place, and the limit is the one of a new map.
        string Refill<TValue>(TValue value)
        {
            var data = Bytes(Keys(5).ToDictionary(k => k, k => value));
            var map = Keys(5).ToDictionary(k => k, k => default(TValue));
            return Throws<NinoDataException>(() => NinoDeserializer.Deserialize(data, ref map),
                $"refill with {typeof(TValue)}");
        }

        var existing = Keys(5).ToDictionary(k => k, k => -1);
        return Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<long, int>>(map5), "raw pairs") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize(map5, ref existing), "raw refill") ??
               Refill(true) ?? Refill(1.5m) ?? Refill((int?)7) ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<HashSet<long>>(set5), "raw set") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<HashSet<int>>(ints5), "raw int set") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<long, string>>(names5),
                   "string values") ??
               Throws<NinoDataException>(() => NinoDeserializer.Deserialize<Dictionary<FloodKey, int>>(objects5),
                   "object keys") ??
               Throws<InvalidOperationException>(() => NinoSettings.MaxHashCollisions = 10, "set after use") ??
               "ok";
    }

    public static string Depth(byte[] deep)
    {
        NinoSettings.MaxDepth = 200;
        if (NinoDeserializer.Deserialize<UntrustedStructNode>(NinoSerializer.Serialize(Chain(150))).Kids.Count != 1)
            return "150 levels were not read";
        return Throws<NinoDataException>(() => NinoDeserializer.Deserialize<UntrustedStructNode>(deep), "read 300") ??
               "ok";
    }
}
#endif
