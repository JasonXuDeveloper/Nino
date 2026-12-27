using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests.GenericPolymorphism
{
    // Every shape of a generic type that has subtypes: a generic abstract class or interface, an abstract class nested
    // in a generic type, generic subtypes of non-generic bases, in each format. A generic base dispatches the subtypes
    // of each of its closed instances declared here through generated code, and anything else through the registry;
    // #203: the generator once emitted a static dispatch with no root for these types and the project did not
    // compile. The types below compile with the generated code, so a regression in any of them fails the build of this
    // project.

    [NinoType(false, format: NinoFormat.VersionTolerant)]
    public abstract class GenericPolyBase
    {
        [NinoMember(1)] public int Id;
    }

    [NinoType(false, format: NinoFormat.VersionTolerant)]
    public abstract class GenericPolyBox<T> : GenericPolyBase
    {
        [NinoMember(2)] public T Value;
    }

    [NinoType(false, format: NinoFormat.VersionTolerant)]
    public sealed class GenericPolyIntBox : GenericPolyBox<int>
    {
    }

    [NinoType(false, format: NinoFormat.VersionTolerant)]
    public abstract class NonGenericPolyBase
    {
        [NinoMember(1)] public int Id;
    }

    [NinoType(false, format: NinoFormat.VersionTolerant)]
    public sealed class NonGenericPolyLeaf : NonGenericPolyBase
    {
        [NinoMember(2)] public int Value;
    }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class PureBox<T> { public T Value; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class PureIntBox : PureBox<int> { public int X; }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class VtBox<T> { public T Value; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class VtIntBox : VtBox<int> { public int X; }

    [NinoType(format: NinoFormat.Keyed)] public abstract class KeyedBox<T> { public T Value; }
    [NinoType(format: NinoFormat.Keyed)] public sealed class KeyedIntBox : KeyedBox<int> { public int X; }

    [NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)] public abstract class TrackedBox<T> { public T Value; }
    [NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)] public sealed class TrackedIntBox : TrackedBox<int> { public TrackedBox<int> Next; }

    [NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)] public abstract class TrackedBase { public int A; }
    [NinoType(trackReferences: true, format: NinoFormat.VersionTolerant)] public sealed class TrackedGenericLeaf<T> : TrackedBase { public T Value; }

    // One generic base, three closed instances with subtypes here (one dispatch each): a value type, a sealed class and
    // a class with subtypes as the type argument.
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class SealedArg { public int S; }
    [NinoType(format: NinoFormat.VersionTolerant)] public class OpenArg { public int O; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class OpenArgChild : OpenArg { public int C; }
    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class ArgBox<T> { public T Value; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class IntArgA : ArgBox<int> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class IntArgB : ArgBox<int> { public int B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class SealedArgA : ArgBox<SealedArg> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class SealedArgB : ArgBox<SealedArg> { public int B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class OpenArgA : ArgBox<OpenArg> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public class OpenArgB : ArgBox<OpenArg> { public int B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class OpenArgBChild : OpenArgB { public int C; }

    // Tuples as the type argument: unmanaged, managed, and holding a sealed class and a class with subtypes.
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class UnmanagedTupleArg : ArgBox<(int, long)> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class ManagedTupleArg : ArgBox<(int, string)> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class SealedTupleArg : ArgBox<(SealedArg, int)> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public class OpenTupleArg : ArgBox<(OpenArg, int)> { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class OpenTupleArgChild : OpenTupleArg { public int C; }

    // Positional, so that the run loops of each closed base compose the bodies: of a fixed size with the id in one
    // reservation, a tuple taken apart into its items, a class item and a text.
    [NinoType] public sealed class RunSealed { public int S; public short T; }
    [NinoType] public class RunOpen { public int O; }
    [NinoType] public sealed class RunOpenLeaf : RunOpen { public string C; }
    [NinoType] public abstract class RunBox<T> { public T Value; }
    [NinoType] public sealed class RunNumber<T> : RunBox<T> { public int Number; }
    [NinoType] public sealed class RunText<T> : RunBox<T> { public string Text; }
    [NinoType] public class RunFlag<T> : RunBox<T> { public byte Flag; }
    [NinoType] public sealed class RunFlagLeaf<T> : RunFlag<T> { public long Last; }

    // A generic class with instances of its own and subtypes.
    [NinoType(format: NinoFormat.VersionTolerant)] public class Node<T> { public T Value; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class IntNode : Node<int> { public int N; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class OpenArgNode : Node<OpenArg> { public int N; }

    [NinoType(format: NinoFormat.VersionTolerant)] public class ClassBase { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public class ClassBox<T> : ClassBase { public T Value; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class ClassIntBox : ClassBox<int> { public int B; }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class Chain1<T> { public T A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class Chain2<T, U> : Chain1<T> { public U B; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class ChainLeaf : Chain2<int, string> { public int C; }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class SealedGenericBase { public int A; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class SealedGenericLeaf<T> : SealedGenericBase { public T Value; }

    [NinoType]
    public abstract class ClosedDispatchRoot
    {
        public long Sequence;
        public string Stream;
        public long Timestamp;
    }
    [NinoType] public sealed class ClosedDispatchLeaf<T> : ClosedDispatchRoot { public T Value; }
    [NinoType] public abstract class ClosedDispatchGenericRoot<T> : ClosedDispatchRoot { }
    public class ClosedDispatchOuter<TOuter>
    {
        [NinoType] public sealed class Leaf<TInner> : ClosedDispatchGenericRoot<TOuter>
        {
            public TOuter Outer;
            public TInner Inner;
        }
    }

    [NinoType(format: NinoFormat.VersionTolerant)] public interface IGenericA<T> { }
    [NinoType(format: NinoFormat.VersionTolerant)] public interface IGenericB<T> : IGenericA<T> { }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class GenericInterfaceLeaf : IGenericB<int> { public int V; }

    [NinoType(format: NinoFormat.VersionTolerant)] public interface IGenericValue<T> { }
    [NinoType(format: NinoFormat.VersionTolerant)] public struct GenericValueStruct<T> : IGenericValue<T> { public T V; }
    [NinoType(format: NinoFormat.VersionTolerant)] public struct IntValueStruct : IGenericValue<int> { public int V; }

    [NinoType(format: NinoFormat.VersionTolerant)] public interface IVariant<out T> { }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class VariantLeaf : IVariant<string> { public string S; }

    [NinoType(format: NinoFormat.VersionTolerant)] public interface IStructConstrained<T> where T : struct { }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class StructConstrainedLeaf : IStructConstrained<DateTime> { public DateTime D; }

    [NinoType(format: NinoFormat.VersionTolerant)] public interface IShape { }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class GenericShape<T> : IShape { public T V; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class Square : IShape { public int S; }

    public partial class Container<T>
    {
        [NinoType(format: NinoFormat.VersionTolerant)] public abstract partial class Inner { public int A; }
        [NinoType(format: NinoFormat.VersionTolerant)] public sealed partial class InnerLeaf : Inner { public int B; }
    }

    public partial class GenericNodeHolder<T>
    {
        [NinoType(format: NinoFormat.VersionTolerant)] public abstract partial class Node { public T V; }
        [NinoType(format: NinoFormat.VersionTolerant)] public sealed partial class Leaf : Node { public int W; }
    }

    public partial class Outer<T>
    {
        public partial class Middle<U>
        {
            [NinoType(format: NinoFormat.VersionTolerant)] public abstract partial class Deep { public T A; public U B; }
            [NinoType(format: NinoFormat.VersionTolerant)] public sealed partial class DeepLeaf : Deep { public int C; }
        }
    }

    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class Payload { public int P; }
    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class Constrained<T> where T : class, new() { public T Value; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class ConstrainedLeaf : Constrained<Payload> { }

    [NinoType(inheritedBySubtypes: false, format: NinoFormat.VersionTolerant)] public abstract class NoInheritance<T> { public T V; }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract record RecordBase<T>(T V);
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed record IntRecord(int V, int W) : RecordBase<int>(V);

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class Wrap<T> { public T V; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class WrapList<T> : Wrap<List<T>> { }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class WithConstructor<T> { public T V; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class ConstructorLeaf : WithConstructor<int>
    {
        public readonly int W;
        [NinoConstructor(nameof(V), nameof(W))] public ConstructorLeaf(int v, int w) { V = v; W = w; }
    }
    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class NonGenericMiddle : WithConstructor<string> { public int M; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class NonGenericMiddleLeaf : NonGenericMiddle { public int L; }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class ThreeParameters<T1, T2, T3> { public T1 A; public T2 B; public T3 C; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class ThreeParametersLeaf : ThreeParameters<int, string, List<int>> { }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class SelfReferencing<T> where T : SelfReferencing<T> { public T Next; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class SelfReferencingLeaf : SelfReferencing<SelfReferencingLeaf> { public int V; }

    [NinoType(format: NinoFormat.VersionTolerant)] public abstract class CollectionsOfT<T> { public T[] Items; public Dictionary<string, T> Map; }
    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class CollectionsOfNullableInt : CollectionsOfT<int?> { }

    [NinoType(format: NinoFormat.VersionTolerant)] public sealed class Holder
    {
        public PureBox<int> Single;
        public List<PureBox<int>> Many;
        public IGenericA<int> ByInterface;
    }

    [TestClass]
    public class GenericPolymorphicFormatterTests
    {
        [TestMethod]
        public void ClosedSubtypeCasesKeepTheirWireIdsAndReuseMatchingSlots()
        {
            var number = new ClosedDispatchLeaf<int> { Value = 42 };
            var text = new ClosedDispatchLeaf<string> { Value = "text" };
            var nested = new ClosedDispatchOuter<int>.Leaf<string> { Outer = 7, Inner = "nested" };
            ClosedDispatchRoot[] values = { number, text, nested, null };
            foreach (var value in values.Take(3))
            {
                byte[] single = NinoSerializer.Serialize(value);
                Assert.AreEqual(NinoTypeId.Of(value.GetType()), BitConverter.ToInt32(single, 0));
            }

            var same = new ClosedDispatchLeaf<int>();
            var sameNested = new ClosedDispatchOuter<int>.Leaf<string>();
            ClosedDispatchRoot[] target = { same, new ClosedDispatchLeaf<int>(), sameNested, text };
            var bytes = NinoSerializer.Serialize(values);
            NinoDeserializer.Deserialize(bytes, ref target);

            Assert.AreSame(same, target[0]);
            Assert.AreEqual(42, same.Value);
            Assert.AreEqual("text", ((ClosedDispatchLeaf<string>)target[1]).Value);
            Assert.AreSame(sameNested, target[2]);
            Assert.AreEqual(7, sameNested.Outer);
            Assert.AreEqual("nested", sameNested.Inner);
            Assert.IsNull(target[3]);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));

            ClosedDispatchGenericRoot<int>[] closedBase = { nested };
            var closedResult = NinoDeserializer.Deserialize<ClosedDispatchGenericRoot<int>[]>(
                NinoSerializer.Serialize(closedBase));
            var closedLeaf = (ClosedDispatchOuter<int>.Leaf<string>)closedResult[0];
            Assert.AreEqual(7, closedLeaf.Outer);
            Assert.AreEqual("nested", closedLeaf.Inner);
        }

        [TestMethod]
        public void RuntimeOnlyClosedSubtypeFallsBackToTheRegistry()
        {
            var type = typeof(ClosedDispatchLeaf<>).MakeGenericType(typeof(uint));
            var field = type.GetField(nameof(ClosedDispatchLeaf<int>.Value));
            var value = (ClosedDispatchRoot)Activator.CreateInstance(type);
            field.SetValue(value, 123u);

            var values = new ClosedDispatchRoot[] { new ClosedDispatchLeaf<int> { Value = 42 }, value };
            var bytes = NinoSerializer.Serialize(values);
            var target = NinoDeserializer.Deserialize<ClosedDispatchRoot[]>(bytes);
            Assert.AreEqual(42, ((ClosedDispatchLeaf<int>)target[0]).Value);
            Assert.AreEqual(type, target[1].GetType());
            Assert.AreEqual(123u, (uint)field.GetValue(target[1]));
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
        }

        [TestMethod]
        public void PolymorphicStringPrefixMatchesSeparateWritesWhenTheBufferGrows()
        {
            foreach (int capacity in new[] { 1, 512 })
            foreach (string text in new[] { null, "", "orders-42", "café", new string('漢', 80) })
            {
                ClosedDispatchRoot value = new ClosedDispatchLeaf<int>
                    { Sequence = 21, Stream = text, Timestamp = 34, Value = 55 };
                using var actual = new NinoArrayBufferWriter(capacity);
                NinoSerializer.Serialize(value, actual);

                using var expected = new NinoArrayBufferWriter(1);
                var writer = new Writer(expected);
                writer.UnsafeWrite(NinoTypeId.Of(value.GetType()));
                writer.UnsafeWrite(value.Sequence);
                writer.Write(text);
                writer.UnsafeWrite(value.Timestamp);
                writer.UnsafeWrite(55);
                writer.Flush();
                CollectionAssert.AreEqual(expected.WrittenSpan.ToArray(), actual.WrittenSpan.ToArray());
            }
        }

        // Through TBase: the runtime type, the values and the bytes of a second write survive, and null stays null.
        private static TBase RoundTrip<TBase>(TBase value, Func<TBase, bool> check)
        {
            byte[] bytes = NinoSerializer.Serialize<TBase>(value);
            Assert.IsTrue(bytes.Length > 0);
            var result = NinoDeserializer.Deserialize<TBase>(bytes);
            Assert.IsNotNull(result);
            Assert.AreEqual(value.GetType(), result.GetType());
            Assert.IsTrue(check(result), $"values of {value.GetType().Name} through {typeof(TBase).Name}");
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize<TBase>(result));
            if (!typeof(TBase).IsValueType)
                Assert.IsNull(NinoDeserializer.Deserialize<TBase>(NinoSerializer.Serialize<TBase>(default)));
            return result;
        }

        [TestMethod]
        public void GenericAbstractUnderNonGenericBase()
        {
            RoundTrip<GenericPolyBase>(new GenericPolyIntBox { Id = 7, Value = 42 },
                r => r.Id == 7 && ((GenericPolyIntBox)r).Value == 42);
            RoundTrip<GenericPolyBox<int>>(new GenericPolyIntBox { Id = 7, Value = 42 }, r => r.Id == 7 && r.Value == 42);
            RoundTrip<NonGenericPolyBase>(new NonGenericPolyLeaf { Id = 3, Value = 4 },
                r => r.Id == 3 && ((NonGenericPolyLeaf)r).Value == 4);
        }

        [TestMethod]
        public void GenericAbstractInEachFormat()
        {
            RoundTrip<PureBox<int>>(new PureIntBox { Value = 1, X = 2 }, r => r.Value == 1 && ((PureIntBox)r).X == 2);
            RoundTrip<VtBox<int>>(new VtIntBox { Value = 1, X = 2 }, r => r.Value == 1 && ((VtIntBox)r).X == 2);
            RoundTrip<KeyedBox<int>>(new KeyedIntBox { Value = 1, X = 2 }, r => r.Value == 1 && ((KeyedIntBox)r).X == 2);
            var tracked = new TrackedIntBox { Value = 3 };
            tracked.Next = tracked;
            RoundTrip<TrackedBox<int>>(tracked, r => r.Value == 3 && ((TrackedIntBox)r).Next == r);
            RoundTrip<TrackedBase>(new TrackedGenericLeaf<int> { A = 1, Value = 2 },
                r => r.A == 1 && ((TrackedGenericLeaf<int>)r).Value == 2);
        }

        [TestMethod]
        public void GenericClassAndChains()
        {
            RoundTrip<ClassBase>(new ClassIntBox { A = 1, Value = 2, B = 3 }, r => ((ClassIntBox)r).B == 3);
            RoundTrip<ClassBox<int>>(new ClassIntBox { A = 1, Value = 2, B = 3 }, r => r.Value == 2 && ((ClassIntBox)r).B == 3);
            RoundTrip<ClassBox<int>>(new ClassBox<int> { A = 1, Value = 2 }, r => r.A == 1 && r.Value == 2);
            RoundTrip<Chain1<int>>(new ChainLeaf { A = 1, B = "b", C = 3 }, r => r.A == 1 && ((ChainLeaf)r).B == "b");
            RoundTrip<Chain2<int, string>>(new ChainLeaf { A = 1, B = "b", C = 3 }, r => r.B == "b" && ((ChainLeaf)r).C == 3);
            RoundTrip<SealedGenericBase>(new SealedGenericLeaf<int> { A = 1, Value = 2 },
                r => ((SealedGenericLeaf<int>)r).Value == 2);
            RoundTrip<WithConstructor<int>>(new ConstructorLeaf(1, 2), r => r.V == 1 && ((ConstructorLeaf)r).W == 2);
            RoundTrip<WithConstructor<string>>(new NonGenericMiddleLeaf { V = "v", M = 1, L = 2 },
                r => r.V == "v" && ((NonGenericMiddleLeaf)r).L == 2);
            RoundTrip<NonGenericMiddle>(new NonGenericMiddleLeaf { V = "v", M = 1, L = 2 }, r => r.M == 1);
        }

        [TestMethod]
        public void GenericInterfaces()
        {
            RoundTrip<IGenericA<int>>(new GenericInterfaceLeaf { V = 5 }, r => ((GenericInterfaceLeaf)r).V == 5);
            RoundTrip<IGenericB<int>>(new GenericInterfaceLeaf { V = 5 }, r => ((GenericInterfaceLeaf)r).V == 5);
            RoundTrip<IGenericValue<int>>(new IntValueStruct { V = 4 }, r => ((IntValueStruct)r).V == 4);
            RoundTrip<IGenericValue<int>>(new GenericValueStruct<int> { V = 4 }, r => ((GenericValueStruct<int>)r).V == 4);
            RoundTrip<IVariant<string>>(new VariantLeaf { S = "s" }, r => ((VariantLeaf)r).S == "s");
            RoundTrip<IVariant<object>>(new VariantLeaf { S = "s" }, r => ((VariantLeaf)r).S == "s");
            RoundTrip<IStructConstrained<DateTime>>(new StructConstrainedLeaf { D = new DateTime(2020, 1, 2) },
                r => ((StructConstrainedLeaf)r).D == new DateTime(2020, 1, 2));
            RoundTrip<IShape>(new GenericShape<int> { V = 6 }, r => ((GenericShape<int>)r).V == 6);
            RoundTrip<IShape>(new Square { S = 7 }, r => ((Square)r).S == 7);
        }

        [TestMethod]
        public void AbstractNestedInGeneric()
        {
            RoundTrip<Container<int>.Inner>(new Container<int>.InnerLeaf { A = 1, B = 2 },
                r => r.A == 1 && ((Container<int>.InnerLeaf)r).B == 2);
            RoundTrip<GenericNodeHolder<int>.Node>(new GenericNodeHolder<int>.Leaf { V = 1, W = 2 },
                r => r.V == 1 && ((GenericNodeHolder<int>.Leaf)r).W == 2);
            RoundTrip<Outer<int>.Middle<string>.Deep>(new Outer<int>.Middle<string>.DeepLeaf { A = 1, B = "b", C = 3 },
                r => r.B == "b" && ((Outer<int>.Middle<string>.DeepLeaf)r).C == 3);
        }

        [TestMethod]
        public void ConstraintsRecordsAndTypeArguments()
        {
            RoundTrip<Constrained<Payload>>(new ConstrainedLeaf { Value = new Payload { P = 9 } }, r => r.Value.P == 9);
            RoundTrip<RecordBase<int>>(new IntRecord(1, 2), r => r.V == 1 && ((IntRecord)r).W == 2);
            RoundTrip<Wrap<List<int>>>(new WrapList<int> { V = new List<int> { 1, 2 } }, r => r.V.SequenceEqual(new[] { 1, 2 }));
            RoundTrip<ThreeParameters<int, string, List<int>>>(new ThreeParametersLeaf { A = 1, B = "x", C = new List<int> { 3 } },
                r => r.A == 1 && r.B == "x" && r.C[0] == 3);
            RoundTrip<SelfReferencing<SelfReferencingLeaf>>(new SelfReferencingLeaf { V = 1, Next = new SelfReferencingLeaf { V = 2 } },
                r => r.Next.V == 2 && r.Next.Next == null);
            RoundTrip<CollectionsOfT<int?>>(new CollectionsOfNullableInt
                {
                    Items = new int?[] { 1, null },
                    Map = new Dictionary<string, int?> { ["a"] = 2, ["b"] = null }
                },
                r => r.Items[0] == 1 && r.Items[1] == null && r.Map["a"] == 2 && r.Map["b"] == null);
            // inheritedBySubtypes: false has no subtypes to write; its formatter still compiles and writes null.
            Assert.IsNull(NinoDeserializer.Deserialize<NoInheritance<int>>(NinoSerializer.Serialize<NoInheritance<int>>(null)));
        }

        [TestMethod]
        public void AsMembersAndElements()
        {
            var holder = new Holder
            {
                Single = new PureIntBox { Value = 1, X = 2 },
                Many = new List<PureBox<int>> { new PureIntBox { Value = 3, X = 4 }, null },
                ByInterface = new GenericInterfaceLeaf { V = 5 }
            };
            byte[] bytes = NinoSerializer.Serialize(holder);
            var result = NinoDeserializer.Deserialize<Holder>(bytes);
            Assert.AreEqual(2, ((PureIntBox)result.Single).X);
            Assert.AreEqual(2, result.Many.Count);
            Assert.AreEqual(4, ((PureIntBox)result.Many[0]).X);
            Assert.IsNull(result.Many[1]);
            Assert.AreEqual(5, ((GenericInterfaceLeaf)result.ByInterface).V);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(result));

            var chain = new List<Chain1<int>> { new ChainLeaf { A = 1, B = "x", C = 2 }, null };
            var chainResult = NinoDeserializer.Deserialize<List<Chain1<int>>>(NinoSerializer.Serialize(chain));
            Assert.AreEqual(2, ((ChainLeaf)chainResult[0]).C);
            Assert.IsNull(chainResult[1]);
        }

        private static List<T> RoundTrip<T>(List<T> values)
        {
            byte[] bytes = NinoSerializer.Serialize(values);
            var result = NinoDeserializer.Deserialize<List<T>>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(result));
            Assert.AreEqual(values.Count, result.Count);
            for (int i = 0; i < values.Count; i++)
                Assert.AreEqual(values[i]?.GetType(), result[i]?.GetType());
            return result;
        }

        [TestMethod]
        public void EachClosedInstanceDispatchesItsSubtypes()
        {
            var ints = RoundTrip(new List<ArgBox<int>> { new IntArgA { Value = 1, A = 2 }, new IntArgB { Value = 3, B = 4 }, null });
            Assert.AreEqual(2, ((IntArgA)ints[0]).A);
            Assert.AreEqual(3, ints[1].Value);
            Assert.AreEqual(4, ((IntArgB)ints[1]).B);

            var sealedArgs = RoundTrip(new List<ArgBox<SealedArg>>
            {
                new SealedArgA { Value = new SealedArg { S = 5 }, A = 6 }, new SealedArgB { B = 7 }, null
            });
            Assert.AreEqual(5, sealedArgs[0].Value.S);
            Assert.AreEqual(6, ((SealedArgA)sealedArgs[0]).A);
            Assert.IsNull(sealedArgs[1].Value);
            Assert.AreEqual(7, ((SealedArgB)sealedArgs[1]).B);

            var openArgs = RoundTrip(new List<ArgBox<OpenArg>>
            {
                new OpenArgA { Value = new OpenArgChild { O = 8, C = 9 }, A = 10 },
                new OpenArgB { Value = new OpenArg { O = 11 }, B = 12 },
                new OpenArgBChild { B = 13, C = 14 }, null
            });
            Assert.AreEqual(9, ((OpenArgChild)openArgs[0].Value).C);
            Assert.AreEqual(10, ((OpenArgA)openArgs[0]).A);
            Assert.AreEqual(11, openArgs[1].Value.O);
            Assert.AreEqual(14, ((OpenArgBChild)openArgs[2]).C);
            Assert.AreEqual(13, ((OpenArgB)openArgs[2]).B);

            var nodes = RoundTrip(new List<Node<int>> { new() { Value = 1 }, new IntNode { Value = 2, N = 3 }, null });
            Assert.AreEqual(1, nodes[0].Value);
            Assert.AreEqual(3, ((IntNode)nodes[1]).N);
            var openNodes = RoundTrip(new List<Node<OpenArg>>
            {
                new() { Value = new OpenArgChild { C = 4 } }, new OpenArgNode { N = 5 }
            });
            Assert.AreEqual(4, ((OpenArgChild)openNodes[0].Value).C);
            Assert.AreEqual(5, ((OpenArgNode)openNodes[1]).N);
            var unmanaged = RoundTrip(new List<ArgBox<(int, long)>> { new UnmanagedTupleArg { Value = (1, 2L), A = 3 }, null });
            Assert.AreEqual((1, 2L), unmanaged[0].Value);
            Assert.AreEqual(3, ((UnmanagedTupleArg)unmanaged[0]).A);
            var managed = RoundTrip(new List<ArgBox<(int, string)>>
            {
                new ManagedTupleArg { Value = (4, "five"), A = 6 }, new ManagedTupleArg { Value = (7, null) }, null
            });
            Assert.AreEqual((4, "five"), managed[0].Value);
            Assert.AreEqual(6, ((ManagedTupleArg)managed[0]).A);
            Assert.IsNull(managed[1].Value.Item2);
            var sealedTuple = RoundTrip(new List<ArgBox<(SealedArg, int)>>
            {
                new SealedTupleArg { Value = (new SealedArg { S = 8 }, 9), A = 10 }, new SealedTupleArg(), null
            });
            Assert.AreEqual(8, sealedTuple[0].Value.Item1.S);
            Assert.AreEqual(9, sealedTuple[0].Value.Item2);
            Assert.IsNull(sealedTuple[1].Value.Item1);
            var openTuple = RoundTrip(new List<ArgBox<(OpenArg, int)>>
            {
                new OpenTupleArg { Value = (new OpenArgChild { O = 11, C = 12 }, 13), A = 14 },
                new OpenTupleArgChild { Value = (new OpenArg { O = 15 }, 16), C = 17 }, null
            });
            Assert.AreEqual(12, ((OpenArgChild)openTuple[0].Value.Item1).C);
            Assert.AreEqual(13, openTuple[0].Value.Item2);
            Assert.AreEqual(15, openTuple[1].Value.Item1.O);
            Assert.AreEqual(17, ((OpenTupleArgChild)openTuple[1]).C);

            // Closed instances with no subtypes here go through the registry.
            RoundTrip(new List<Node<string>> { new() { Value = "s" }, null });
            RoundTrip(new List<ArgBox<long>> { null });
        }

        [TestMethod]
        public void RunsOfAClosedInstanceOverAClassReadInTheirDispatch()
        {
            // An array of a closed instance over a type argument holding a class is read by the loop of its dispatch
            // (HasReadRun, #441): every subtype, null, a slot holding the same subtype (read into) or another one
            // (replaced), and an id of another closed instance (rejected).
            var values = new ArgBox<(OpenArg, int)>[40];
            for (int i = 0; i < values.Length; i++)
                values[i] = (i % 4) switch
                {
                    0 => new OpenTupleArg { Value = (new OpenArgChild { O = i, C = -i }, i), A = i },
                    1 => new OpenTupleArgChild { Value = (new OpenArg { O = i }, i), C = i },
                    2 => null,
                    _ => new OpenTupleArg { Value = (null, i), A = -i },
                };
            byte[] bytes = NinoSerializer.Serialize(values);
            var result = NinoDeserializer.Deserialize<ArgBox<(OpenArg, int)>[]>(bytes);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(result));
            for (int i = 0; i < values.Length; i++)
                Assert.AreEqual(values[i]?.GetType(), result[i]?.GetType());
            Assert.AreEqual(-4, ((OpenArgChild)result[4].Value.Item1).C);
            Assert.AreEqual(5, ((OpenTupleArgChild)result[5]).C);
            Assert.IsNull(result[7].Value.Item1);

            var existing = new ArgBox<(OpenArg, int)>[values.Length];
            var kept = new OpenTupleArg();
            existing[0] = kept;
            existing[1] = new OpenTupleArg();
            NinoDeserializer.Deserialize(bytes, ref existing);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(existing));
            Assert.IsInstanceOfType<OpenTupleArgChild>(existing[1]);
            Assert.AreEqual(0, existing[0].Value.Item2);

            byte[] other = NinoSerializer.Serialize(new ArgBox<(int, long)>[] { new UnmanagedTupleArg { A = 1 } });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArgBox<(OpenArg, int)>[]>(other));
            var sealedTuples = NinoDeserializer.Deserialize<List<ArgBox<(SealedArg, int)>>>(NinoSerializer.Serialize(
                new List<ArgBox<(SealedArg, int)>> { new SealedTupleArg { Value = (new SealedArg { S = 1 }, 2), A = 3 } }));
            Assert.AreEqual(1, sealedTuples[0].Value.Item1.S);
        }

        [TestMethod]
        public void RunsOfClosedInstancesWriteAndReadEveryBody()
        {
            CheckRuns(new RunNumber<int> { Value = 1, Number = -2 }, new RunText<int> { Value = 3, Text = "é" },
                new RunFlag<int> { Value = 4, Flag = 5 }, new RunFlagLeaf<int> { Value = 6, Last = long.MinValue });
            CheckRuns(new RunNumber<(int, long)> { Value = (1, -2), Number = 3 }, new RunText<(int, long)> { Value = (4, 5), Text = "" },
                new RunFlag<(int, long)> { Value = (6, 7), Flag = 8 }, new RunFlagLeaf<(int, long)> { Value = (9, 10), Last = 11 });
            CheckRuns(new RunNumber<(int, string)> { Value = (1, "a"), Number = 2 }, new RunText<(int, string)> { Value = (3, null), Text = "界" },
                new RunFlag<(int, string)> { Value = (4, new string('b', 40)), Flag = 5 }, new RunFlagLeaf<(int, string)> { Value = (6, ""), Last = 7 });
            var item = new RunSealed { S = 1, T = -2 };
            CheckRuns(new RunNumber<(RunSealed, int)> { Value = (item, 3), Number = 4 }, new RunText<(RunSealed, int)> { Value = (null, 5), Text = "t" },
                new RunFlag<(RunSealed, int)> { Value = (item, 6), Flag = 7 }, new RunFlagLeaf<(RunSealed, int)> { Value = (null, 8), Last = 9 });
            RunOpen open = new() { O = 1 }, leaf = new RunOpenLeaf { O = 2, C = "leaf" };
            CheckRuns(new RunNumber<(RunOpen, int)> { Value = (open, 3), Number = 4 }, new RunText<(RunOpen, int)> { Value = (leaf, 5), Text = null },
                new RunFlag<(RunOpen, int)> { Value = (null, 6), Flag = 7 }, new RunFlagLeaf<(RunOpen, int)> { Value = (leaf, 8), Last = 9 });
        }

        /// <summary>
        /// Runs of <paramref name="kinds"/> and nulls in random order: every element's bytes are those it writes alone (also
        /// into a buffer that grows in the run), they read back into new and existing instances, and cut anywhere they are
        /// invalid data.
        /// </summary>
        private static void CheckRuns<T>(params RunBox<T>[] kinds)
        {
            for (int seed = 0; seed < 12; seed++)
            {
                int count = seed < 4 ? seed : seed * 7;
                RunBox<T>[] values = Shuffled(kinds, count, seed);
                var expected = new List<byte>(BitConverter.GetBytes(count));
                foreach (RunBox<T> value in values)
                    expected.AddRange(NinoSerializer.Serialize(value));
                byte[] bytes = expected.ToArray();
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(values));
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(values.ToList()));
                using var growing = new NinoArrayBufferWriter(1);
                NinoSerializer.Serialize(values, growing);
                CollectionAssert.AreEqual(bytes, growing.WrittenSpan.ToArray());

                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(NinoDeserializer.Deserialize<List<RunBox<T>>>(bytes)));
                RunBox<T>[] target = Copies(Shuffled(kinds, count, seed + 100));
                var before = (RunBox<T>[])target.Clone();
                NinoDeserializer.Deserialize(bytes, ref target);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(target));
                for (int i = 0; i < count; i++)
                    if (values[i] != null)
                        Assert.AreEqual(before[i]?.GetType() == values[i].GetType(), ReferenceEquals(before[i], target[i]), $"[{i}]");
            }

            RunBox<T>[] run = kinds.Append(null).Concat(kinds).ToArray();
            byte[] data = NinoSerializer.Serialize(run);
            for (int length = 0; length < data.Length; length++)
            {
                byte[] cut = data.AsSpan(0, length).ToArray();
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<RunBox<T>[]>(cut), $"{length} bytes");
                RunBox<T>[] target = Copies(Shuffled(kinds, run.Length, length));
                Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(cut, ref target), $"{length} bytes, refill");
            }

            BitConverter.GetBytes(int.MaxValue).CopyTo(data, data.Length - NinoSerializer.Serialize(run[^1]).Length);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<RunBox<T>[]>(data));

            static RunBox<T>[] Shuffled(RunBox<T>[] kinds, int count, int seed)
            {
                var random = new Random(seed);
                return Enumerable.Range(0, count).Select(_ => random.Next(5) is var kind and < 4 ? kinds[kind] : null).ToArray();
            }

            static RunBox<T>[] Copies(RunBox<T>[] values) =>
                values.Select(value => NinoDeserializer.Deserialize<RunBox<T>>(NinoSerializer.Serialize(value))).ToArray();
        }

        [TestMethod]
        public void DataOfAnotherClosedInstanceIsRejected()
        {
            byte[] sealedArg = NinoSerializer.Serialize<ArgBox<SealedArg>>(new SealedArgA { A = 1 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArgBox<OpenArg>>(sealedArg));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArgBox<int>>(sealedArg));
            byte[] tuple = NinoSerializer.Serialize<ArgBox<(int, long)>>(new UnmanagedTupleArg { A = 1 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArgBox<(int, string)>>(tuple));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArgBox<(OpenArg, int)>>(tuple));
            byte[] intNode = NinoSerializer.Serialize<Node<int>>(new IntNode { N = 1 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Node<OpenArg>>(intNode));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<ArgBox<int>>(intNode));
        }

        [TestMethod]
        public void DataOfAnotherTypeIsRejected()
        {
            // The id names a registered type that is not a subtype of the type being read.
            byte[] square = NinoSerializer.Serialize<IShape>(new Square { S = 1 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<IGenericA<int>>(square));
            byte[] leaf = NinoSerializer.Serialize<GenericPolyBase>(new GenericPolyIntBox { Id = 1, Value = 2 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<PureBox<int>>(leaf));
            byte[] keyed = NinoSerializer.Serialize<Chain1<int>>(new ChainLeaf { A = 1, B = "b", C = 2 });
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<Wrap<List<int>>>(keyed));
        }
    }
}
