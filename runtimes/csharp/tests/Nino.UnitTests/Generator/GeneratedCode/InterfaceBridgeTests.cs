using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Immutable;
using Nino.UnitTests.Subset.Blocks;
using Nino.UnityTypes;

namespace Nino.UnitTests;

/// <summary>
/// The signature of an interface's method with an <c>in</c> parameter differs from a public method's of the same
/// parameters (a required modifier), so for a public implementation the C# compiler adds a method of its own that calls
/// it, which carries no <c>AggressiveInlining</c>: everything the marked method inlines is then paid from what is left
/// of the caller's budget. Formatters implement such a member explicitly, or have a marked one-liner beside a public
/// method that is called by name.
/// </summary>
[TestClass]
public class InterfaceBridgeTests
{
    [TestMethod]
    [DataRow("Nino.Core")]
    [DataRow("Nino.Immutable")]
    [DataRow("Nino.UnityTypes")]
    [DataRow("Generated, Subset")]
    [DataRow("Generated, Nino.UnitTests")]
    public void NoUnmarkedMethodOfTheCompilerStandsBeforeAMarkedOne(string code)
    {
        Type of = code switch
        {
            "Nino.Core" => typeof(NinoSerializer),
            "Nino.Immutable" => typeof(ImmutableArrayFormatter<,>),
            "Nino.UnityTypes" => typeof(AnimationCurveFormatter),
            "Generated, Subset" => typeof(BlockTuple),
            _ => typeof(InterfaceBridgeTests),
        };
        bool own = of.Assembly == typeof(InterfaceBridgeTests).Assembly;
        // The tests' own formatters are written by hand, as users write them; the generated ones are in NinoGen.
        var types = of.Assembly.GetTypes().Where(t => !own || t.Namespace == "NinoGen").ToList();
        Assert.IsTrue(types.Any(t => t.IsValueType && t.GetInterfaces().Any(i => i.Name == "INinoFormatter`1")),
            "no formatters");

        var bridges = types.SelectMany(Bridges).ToList();
        Assert.AreEqual(0, bridges.Count, string.Join("\n", bridges.Take(20)));
    }

    // The check finds what it looks for: a formatter written the obvious way has a bridge, one written explicitly none.
    [TestMethod]
    public void APublicImplementationHasSuchAMethod()
    {
        CollectionAssert.AreEqual(new[] { "WriteFixed" },
            Bridges(typeof(Public)).Select(b => b.Split('.').Last()).ToList());
        Assert.AreEqual(0, Bridges(typeof(Explicit)).Count());
    }

    private static IEnumerable<string> Bridges(Type type)
    {
        var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                      BindingFlags.DeclaredOnly);
        foreach (var method in methods)
        {
            // An explicit implementation written in C# has no public method of its name and parameters beside it, or is
            // marked itself.
            if (!method.IsPrivate || !method.IsFinal || !method.Name.Contains('.') || IsInlined(method) ||
                !method.GetParameters().Any(p => p.GetRequiredCustomModifiers().Contains(typeof(InAttribute))))
                continue;
            string name = method.Name.Substring(method.Name.LastIndexOf('.') + 1);
            if (methods.Any(m => m.IsPublic && m.Name == name && IsInlined(m) &&
                                 m.GetParameters().Length == method.GetParameters().Length))
                yield return $"{type}.{name}";
        }
    }

    private static bool IsInlined(MethodInfo method) =>
        (method.GetMethodImplementationFlags() & MethodImplAttributes.AggressiveInlining) != 0;

    private struct Public : INinoFormatter<int>
    {
        public int FixedSize => 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteFixed(in int value, ref byte destination) => destination = (byte)value;

        public void Serialize(int value, ref Writer writer) => writer.Write(value);
        public void Deserialize(ref Reader reader, ref int value) => value = reader.Read<int>();
    }

    private struct Explicit : INinoFormatter<int>
    {
        public int FixedSize => 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void INinoFormatter<int>.WriteFixed(in int value, ref byte destination) => destination = (byte)value;

        public void Serialize(int value, ref Writer writer) => writer.Write(value);
        public void Deserialize(ref Reader reader, ref int value) => value = reader.Read<int>();
    }
}
