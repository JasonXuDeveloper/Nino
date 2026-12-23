#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests
{
    /// <summary>
    /// An assembly with [NinoType]s loaded into a collectible AssemblyLoadContext unloads once it is done with
    /// (issue #199): Nino.Core keeps no reference into it after NinoRegistry.Remove, which runs when the context
    /// starts unloading. Both tests load the same types: the second one is a reload, as a hot-reloading server does
    /// (without the removal, its types would collide with the first context's ids).
    /// </summary>
    [TestClass]
    [DoNotParallelize] // Assembly scans in other tests can hold a snapshot containing the collectible assembly.
    public class UnloadTests
    {
        private const string Source = @"
using System.Collections.Generic;
using Nino.Core;

// A formatter of its own with marked type parameters: its generated registry registers their marks.
[assembly: NinoFormatter(typeof(Unloadable.CellFormatter<>))]

namespace Unloadable
{
    public sealed class Cell<T> { public T Value; }

    public struct CellFormatter<[NinoRaw] T> : INinoFormatter<Cell<T>> where T : unmanaged
    {
        public void Serialize(Cell<T> value, ref Writer writer)
        {
            writer.Write(value != null);
            if (value != null)
                writer.WriteValue(value.Value);
        }

        public void Deserialize(ref Reader reader, ref Cell<T> value)
        {
            reader.Read(out bool present);
            value = present ? new Cell<T> { Value = reader.ReadValue<T>() } : null;
        }
    }

    [NinoType]
    public abstract class Shape { public int Id; }

    [NinoType]
    public class Circle : Shape { public float Radius; public List<Shape> Children = new List<Shape>(); }

    [NinoType]
    public struct Move { public float X; public float Y; }

    public static class Use
    {
        public static bool RoundTrip()
        {
            var circle = new Circle { Id = 1, Radius = 2.5f };
            circle.Children.Add(new Circle { Id = 2, Radius = 1 });
            var shape = NinoDeserializer.Deserialize<Shape>(NinoSerializer.Serialize<Shape>(circle)) as Circle;
            var boxed = (Circle)NinoDeserializer.Deserialize<object>(NinoSerializer.Serialize<object>(circle));
            var moves = NinoDeserializer.Deserialize<Move[]>(NinoSerializer.Serialize(new[] { new Move { X = 3 } }));
            var cell = NinoDeserializer.Deserialize<Cell<long>>(NinoSerializer.Serialize(new Cell<long> { Value = -7 }));
            return cell.Value == -7 && shape != null && shape.Radius == 2.5f && ((Circle)shape.Children[0]).Id == 2 &&
                   boxed.Children.Count == 1 && moves[0].X == 3 && NinoSerializer.GetFixedSize<Move>() == 8;
        }
    }
}";

#if !NINO_CORE_NETSTANDARD // The Unloading hook is in the .NET 8+ builds of Nino.Core only; the others need Remove.
        [TestMethod]
        public void CollectibleContextUnloads() => AssertUnloads(removeFirst: false);
#endif

        [TestMethod]
        public void CollectibleContextUnloadsAfterRemove() => AssertUnloads(removeFirst: true);

        [TestMethod]
        public void WideWriteDispatchLeavesCollectibleSubtypesToTheRegistry()
        {
            var compiled = CornerCompiler.Compile(@"
using Nino.Core;
[NinoType]
public sealed class PluginSubtype : Nino.UnitTests.DispatchTests.WideRoot
{
    public int Extra;
}", false, false, null, typeof(DispatchTests).Assembly);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);

            var context = RoundTripWidePluginAndUnload(compiled.Image);
            Collect(context);
            Assert.IsFalse(context.IsAlive, "Writing a plugin subtype retained its load context.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RoundTripWidePluginAndUnload(byte[] image)
        {
            var context = new AssemblyLoadContext("nino-wide-plugin", isCollectible: true);
            using var stream = new MemoryStream(image);
            var assembly = context.LoadFromStream(stream);
            var type = assembly.GetType("PluginSubtype", throwOnError: true)!;
            var plugin = (DispatchTests.WideRoot)Activator.CreateInstance(type)!;
            plugin.Value = 17;
            type.GetField("Extra")!.SetValue(plugin, 42);
            NinoRegistry.EnsureAllInitialized();

            DispatchTests.WideRoot[] input = { new DispatchTests.WideU { Value = 11 }, plugin, null };
            var output = NinoDeserializer.Deserialize<DispatchTests.WideRoot[]>(NinoSerializer.Serialize(input));
            Assert.AreEqual(11, output[0].Value);
            Assert.AreEqual(type, output[1].GetType());
            Assert.AreEqual(17, output[1].Value);
            Assert.AreEqual(42, type.GetField("Extra")!.GetValue(output[1]));
            Assert.IsNull(output[2]);

            NinoRegistry.Remove(assembly);
            context.Unload();
            return new WeakReference(context);
        }

        /// <summary>
        /// A removed assembly stays in AppDomain.GetAssemblies until it is collected: a scan of every assembly in
        /// between (a read of an unknown type id) must not register it again, which would pin it.
        /// </summary>
        [TestMethod]
        public void RemovedAssemblyIsNotRegisteredAgain() => AssertUnloads(removeFirst: true, scanAfterRemove: true);

        [TestMethod]
        public void RemovedAssemblyIsNotRetainedWhenReadingAttributesFails()
        {
            var assembly = RemoveWhileReadingAttributes();
            Collect(assembly);
            Assert.IsFalse(assembly.IsAlive, "Initialization retained the assembly after removal.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RemoveWhileReadingAttributes()
        {
            using var started = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var assembly = new FailingAttributeAssembly(started, resume);
            var initialize = Task.Run(() => NinoRegistry.EnsureInitialized(assembly));
            try
            {
                Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)));
                NinoRegistry.Remove(assembly);
            }
            finally
            {
                resume.Set();
                initialize.GetAwaiter().GetResult();
            }

            return new WeakReference(assembly);
        }

        private sealed class FailingAttributeAssembly : Assembly
        {
            private readonly ManualResetEventSlim _started;
            private readonly ManualResetEventSlim _resume;

            public FailingAttributeAssembly(ManualResetEventSlim started, ManualResetEventSlim resume)
            {
                _started = started;
                _resume = resume;
            }

            public override object[] GetCustomAttributes(Type attributeType, bool inherit)
            {
                _started.Set();
                _resume.Wait();
                throw new TypeLoadException();
            }

            public override bool Equals(object other) => ReferenceEquals(this, other);
            public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
            public override AssemblyName GetName(bool copiedName) => new(nameof(FailingAttributeAssembly));
        }

        /// <summary>
        /// An unload followed by a load leaves the number of assemblies unchanged: the scan of every assembly must
        /// still see the new one (here, to read a type id only its registry knows).
        /// </summary>
        [TestMethod]
        public void ScanSeesAssemblyLoadedAfterAnUnload()
        {
            var compiled = CornerCompiler.Compile(Source, load: false);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);

            // A Move written through object: its type id, then X and Y.
            var bytes = new byte[12];
            BitConverter.TryWriteBytes(bytes.AsSpan(0), NinoTypeId.Compute("Unloadable.Move"));
            BitConverter.TryWriteBytes(bytes.AsSpan(4), 3f);

            // Scan with a collectible dynamic assembly loaded (which the scan skips, so nothing holds or watches
            // it), let it be collected, then load the reading assembly: the count is the same as at the scan.
            Collect(DefineAndScan(scan: false)); // first loads what defining and collecting need
            var filler = DefineAndScan(scan: true);
            Collect(filler);
            Assert.IsFalse(filler.IsAlive, "the dynamic assembly was not collected");

            var context = new AssemblyLoadContext("nino-reload", isCollectible: true);
            try
            {
                var assembly = context.LoadFromStream(new MemoryStream(compiled.Image));
                var value = NinoDeserializer.Deserialize<object>(bytes);
                Assert.AreEqual("Unloadable.Move", value.GetType().FullName);
                Assert.AreEqual(3f, value.GetType().GetField("X")!.GetValue(value));
                Assert.AreSame(assembly, value.GetType().Assembly);
                NinoRegistry.Remove(assembly);
            }
            finally
            {
                context.Unload();
            }
        }

        /// <summary>
        /// A type id no loaded assembly declares is not searched for again while nothing changes (bad or stale data
        /// read repeatedly), and is found once an assembly declaring it loads.
        /// </summary>
        [TestMethod]
        public void UnknownIdIsFoundOnceItsAssemblyLoads()
        {
            var compiled = CornerCompiler.Compile(Source.Replace("Unloadable", "LoadedLater"), load: false);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);

            int id = NinoTypeId.Compute("LoadedLater.Move");
            var bytes = new byte[12];
            BitConverter.TryWriteBytes(bytes.AsSpan(0), id);
            BitConverter.TryWriteBytes(bytes.AsSpan(4), 3f);

            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<object>(bytes));
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<object>(bytes));
            Assert.IsTrue(NinoUnknownIds.Contains(id, NinoUnknownIds.Now()), "the miss is remembered");

            var context = new AssemblyLoadContext("nino-later", isCollectible: true);
            try
            {
                var assembly = context.LoadFromStream(new MemoryStream(compiled.Image));
                Assert.IsFalse(NinoUnknownIds.Contains(id, NinoUnknownIds.Now()), "a load forgets the misses");
                var value = NinoDeserializer.Deserialize<object>(bytes);
                Assert.AreEqual("LoadedLater.Move", value.GetType().FullName);
                Assert.AreSame(assembly, value.GetType().Assembly);
                NinoRegistry.Remove(assembly);
            }
            finally
            {
                context.Unload();
            }

            // A registration forgets them too.
            int other = NinoTypeId.Compute("LoadedLater.Nowhere");
            BitConverter.TryWriteBytes(bytes.AsSpan(0), other);
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<object>(bytes));
            Assert.IsTrue(NinoUnknownIds.Contains(other, NinoUnknownIds.Now()));
            NinoRegistry.Changed();
            Assert.IsFalse(NinoUnknownIds.Contains(other, NinoUnknownIds.Now()));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference DefineAndScan(bool scan)
        {
            var dynamic = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("NinoFiller" + Guid.NewGuid().ToString("N")),
                AssemblyBuilderAccess.RunAndCollect);
            dynamic.DefineDynamicModule("Filler").DefineType("Filler.Nothing").CreateType();
            if (scan)
                NinoRegistry.EnsureAllInitialized();
            return new WeakReference(dynamic);
        }

        /// <summary>
        /// Collects until <paramref name="context"/> is gone, allowing up to 10 s for finalizers and outstanding
        /// assembly references to clear.
        /// </summary>
        private static void Collect(WeakReference context)
        {
            var time = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; context.IsAlive && (i < 20 || time.ElapsedMilliseconds < 10000); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (i >= 20)
                    System.Threading.Thread.Sleep(10);
            }
        }

        private static void AssertUnloads(bool removeFirst, bool scanAfterRemove = false)
        {
            var compiled = CornerCompiler.Compile(Source, load: false);
            Assert.AreEqual(0, compiled.Errors.Length, compiled.ErrorText);

            var context = LoadUseAndUnload(compiled.Image, removeFirst, scanAfterRemove);
            Collect(context);

            Assert.IsFalse(context.IsAlive, "the collectible context was not collected");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference LoadUseAndUnload(byte[] image, bool removeFirst, bool scanAfterRemove)
        {
            var context = new AssemblyLoadContext("nino-unload", isCollectible: true);
            var assembly = context.LoadFromStream(new MemoryStream(image));
            var use = assembly.GetType("Unloadable.Use")!;
            Assert.IsTrue((bool)use.GetMethod("RoundTrip")!.Invoke(null, null)!);

            // Through Nino's runtime-type APIs too: the boxed formatters, the object registry and the type ids.
            var circleType = assembly.GetType("Unloadable.Circle")!;
            var circle = Activator.CreateInstance(circleType);
            var bytes = NinoSerializer.SerializeBoxed(circle, circleType);
            Assert.IsInstanceOfType(NinoDeserializer.DeserializeBoxed(bytes, circleType), circleType);
            NinoTypeId.Of(circleType);

            if (removeFirst)
                NinoRegistry.Remove(assembly);
            context.Unload();
            if (scanAfterRemove)
            {
                // A miss that scans every loaded assembly, the unloading one included.
                Assert.ThrowsExactly<NinoDataException>(() =>
                    NinoDeserializer.Deserialize<object>(new byte[] { 1, 2, 3, 4 }));
                NinoRegistry.EnsureAllInitialized();
            }

            return new WeakReference(context);
        }
    }
}
#endif
