using System;
using System.Buffers;
using System.IO;
using MemoryPack;
using MessagePack;
#if !NINO_BENCH_V3
using LuminPack;
using LuminPack.Utility;
using Nino.Core;
using System.Collections.Generic;
#endif
using ProtoBuf;

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// Arrays of a million objects whose order in the array is not their order in memory, as objects created and replaced
/// over a program's life are: the array is shuffled after its objects were allocated, so each element is a cache miss
/// the hardware prefetcher cannot predict. Every other class allocates its objects in order and fits in the cache.
/// Shapes (CommonTypes.cs, through their abstract base) and <see cref="ScatteredItem"/>s (their names allocated in an
/// order of their own, elsewhere again) are serialized, and the items
/// read into an existing shuffled array (Nino and MemoryPack, which reuse its objects); the same shapes in allocation
/// order show what the hardware prefetcher does alone, and 8,192 of them in order, written again and again, stay in
/// the cache. Against MemoryPack, MessagePack and protobuf-net.
/// </summary>
[NinoJob]
public class ScatteredTest
{
    private const int Count = 1_000_000;
    private const int HotCount = 8192;

    private static readonly Shape[] InOrderShapes = new Shape[Count];
    private static readonly Shape[] ScatteredShapes;
    private static readonly Shape[] HotShapes;
    private static readonly ScatteredItem[] Items = new ScatteredItem[Count];

    private static readonly byte[] NinoItems;
    private static readonly byte[] MemoryPackItems;

#if !NINO_BENCH_V3
    private const int LuminCapacity = Count * 48;
    private LuminBufferWriter _luminBuffer;
    private Shape[] _memoryPackShapeTarget, _luminShapeTarget;
    private ScatteredItem[] _luminItemTarget;

    private static class LuminReadPayloads
    {
        internal static readonly byte[] ItemsBytes = LuminPackBuffers.Bytes(Items,
            (value, writer) => LuminPackSerializer.Serialize(value, writer), LuminCapacity);
        internal static readonly byte[] ShapesBytes = LuminPackBuffers.Bytes(ScatteredShapes,
            (value, writer) => LuminPackSerializer.Serialize(value, writer), LuminCapacity);
    }

    private ScatteredItem[] _ninoTarget;
    private Shape[] _shapeTarget;

    private static class ShapePayload
    {
        internal static readonly byte[] Bytes = NinoSerializer.Serialize(ScatteredShapes);
    }

    private static class LinkedShapeInput
    {
        internal static readonly LinkedList<Shape> Shapes = new(ScatteredShapes);
    }

    private static class SetShapeInput
    {
        internal static readonly HashSet<Shape> Shapes = new(ScatteredShapes);
    }

    private static class MapShapeInput
    {
        internal static readonly Dictionary<int, Shape> Shapes = Make();

        private static Dictionary<int, Shape> Make()
        {
            var dictionary = new Dictionary<int, Shape>(Count);
            for (int i = 0; i < Count; i++)
                dictionary.Add(i, ScatteredShapes[i]);
            return dictionary;
        }
    }
#endif
    private ScatteredItem[] _memoryPackTarget;
#if NINO_BENCH_V3
    private ArrayBufferWriter<byte> _ninoBuffer;
#else
    private NinoArrayBufferWriter _ninoBuffer;
#endif
    private ArrayBufferWriter<byte> _memoryPackBuffer;
#if !NINO_BENCH_V3
    private ArrayBufferWriter<byte> _messagePackBuffer;
    private MemoryStream _protobufStream;
#endif

    static ScatteredTest()
    {
        var random = new Random(20240607);
        for (int i = 0; i < Count; i++)
            InOrderShapes[i] = i % 2 == 0
                ? new Circle { Color = i, Radius = i * 0.5f }
                : new Rect { Color = i, Width = i, Height = -i };
        ScatteredShapes = (Shape[])InOrderShapes.Clone();
        random.Shuffle(ScatteredShapes);
        HotShapes = InOrderShapes.AsSpan(0, HotCount).ToArray();
        for (int i = 0; i < Count; i++)
            Items[i] = new ScatteredItem { Id = i, Value = i * 7L };
        // The names allocated in another order than the items, as members assigned after their object was created.
        int[] order = new int[Count];
        for (int i = 0; i < Count; i++)
            order[i] = i;
        random.Shuffle(order);
        foreach (int i in order)
            Items[i].Name = "item " + i;
        random.Shuffle(Items);

#if NINO_BENCH_V3
        NinoItems = NinoGen.Serializer.Serialize(Items);
#else
        NinoItems = NinoSerializer.Serialize(Items);
#endif
        MemoryPackItems = MemoryPackSerializer.Serialize(Items);

#if NINO_BENCH_V3
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeScatteredShapes), NinoGen.Serializer.Serialize(ScatteredShapes).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeScatteredShapes), MemoryPackSerializer.Serialize(ScatteredShapes).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeInOrderShapes), NinoGen.Serializer.Serialize(InOrderShapes).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeInOrderShapes), MemoryPackSerializer.Serialize(InOrderShapes).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeHotShapes), NinoGen.Serializer.Serialize(HotShapes).Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeHotShapes), MemoryPackSerializer.Serialize(HotShapes).Length);
        BenchmarkPayloadRegistry.Register(nameof(NinoSerializeScatteredItems), NinoItems.Length);
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeScatteredItems), MemoryPackItems.Length);
#else
        Register(ScatteredShapes, nameof(NinoSerializeScatteredShapes), nameof(MemoryPackSerializeScatteredShapes),
            nameof(MessagePackSerializeScatteredShapes), nameof(ProtobufSerializeScatteredShapes));
        Register(InOrderShapes, nameof(NinoSerializeInOrderShapes), nameof(MemoryPackSerializeInOrderShapes),
            nameof(MessagePackSerializeInOrderShapes), nameof(ProtobufSerializeInOrderShapes));
        Register(HotShapes, nameof(NinoSerializeHotShapes), nameof(MemoryPackSerializeHotShapes),
            nameof(MessagePackSerializeHotShapes), nameof(ProtobufSerializeHotShapes));
        Register(Items, nameof(NinoSerializeScatteredItems), nameof(MemoryPackSerializeScatteredItems),
            nameof(MessagePackSerializeScatteredItems), nameof(ProtobufSerializeScatteredItems));
#endif
    }

#if !NINO_BENCH_V3

    [Benchmark, BenchmarkCategory("ScatteredShapesSerialize")]
    public int LuminPackSerializeScatteredShapes()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(ScatteredShapes, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("InOrderShapesSerialize")]
    public int LuminPackSerializeInOrderShapes()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(InOrderShapes, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("HotShapesSerialize")]
    public int LuminPackSerializeHotShapes()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(HotShapes, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("ScatteredItemsSerialize")]
    public int LuminPackSerializeScatteredItems()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(Items, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("ScatteredLinkedShapesSerialize")]
    public int LuminPackSerializeScatteredLinkedShapes()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(LinkedShapeInput.Shapes, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("ScatteredShapeSetSerialize")]
    public int LuminPackSerializeScatteredShapeSet()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(SetShapeInput.Shapes, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("ScatteredShapeMapSerialize")]
    public int LuminPackSerializeScatteredShapeMap()
    {
        _luminBuffer ??= LuminPackBuffers.Rent(LuminCapacity);
        _luminBuffer.ResetForReuse();
        LuminPackSerializer.Serialize(MapShapeInput.Shapes, _luminBuffer);
        return _luminBuffer.CurrentIndex;
    }

    [Benchmark, BenchmarkCategory("ScatteredLinkedShapesSerialize")]
    public int MemoryPackSerializeScatteredLinkedShapes()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, LinkedShapeInput.Shapes);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ScatteredShapeSetSerialize")]
    public int MemoryPackSerializeScatteredShapeSet()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, SetShapeInput.Shapes);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ScatteredShapeMapSerialize")]
    public int MemoryPackSerializeScatteredShapeMap()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, MapShapeInput.Shapes);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ScatteredItemsDeserializeInto")]
    public ScatteredItem[] LuminPackDeserializeScatteredItemsInto()
    {
        _luminItemTarget ??= Targets(3);
        LuminPackSerializer.Deserialize(LuminReadPayloads.ItemsBytes, ref _luminItemTarget);
        return _luminItemTarget;
    }

    [Benchmark, BenchmarkCategory("ScatteredShapesDeserializeInto")]
    public Shape[] LuminPackDeserializeScatteredShapesInto()
    {
        _luminShapeTarget ??= MakeShapeTarget();
        LuminPackSerializer.Deserialize(LuminReadPayloads.ShapesBytes, ref _luminShapeTarget);
        return _luminShapeTarget;
    }

    private static class MemoryPackShapePayload
    {
        internal static readonly byte[] Bytes = MemoryPackSerializer.Serialize(ScatteredShapes);
    }

    [Benchmark, BenchmarkCategory("ScatteredShapesDeserializeInto")]
    public Shape[] MemoryPackDeserializeScatteredShapesInto()
    {
        _memoryPackShapeTarget ??= MakeShapeTarget();
        MemoryPackSerializer.Deserialize(MemoryPackShapePayload.Bytes, ref _memoryPackShapeTarget);
        return _memoryPackShapeTarget;
    }
#endif

#if !NINO_BENCH_V3
    private static void Register<T>(T[] value, string nino, string memoryPack, string messagePack, string protobuf)
    {
        BenchmarkPayloadRegistry.Register(nino, NinoSerializer.Serialize(value).Length);
        BenchmarkPayloadRegistry.Register(memoryPack, MemoryPackSerializer.Serialize(value).Length);
        BenchmarkPayloadRegistry.Register(messagePack, MessagePackSerializer.Serialize(value).Length);
        BenchmarkPayloadRegistry.Register(protobuf, ProtobufModel.Serialize(value).Length);
    }
#endif

    [GlobalSetup]
    public void Setup()
    {
#if NINO_BENCH_V3
        _ninoBuffer = new ArrayBufferWriter<byte>(Count * 32);
#else
        _ninoBuffer = new NinoArrayBufferWriter(Count * 32);
#endif
        _memoryPackBuffer = new ArrayBufferWriter<byte>(Count * 32);
#if !NINO_BENCH_V3
        _messagePackBuffer = new ArrayBufferWriter<byte>(Count * 32);
        _protobufStream = new MemoryStream(Count * 32);
        _ninoTarget = Targets(1);
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeScatteredShapes), LuminPackSerializeScatteredShapes());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeInOrderShapes), LuminPackSerializeInOrderShapes());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeHotShapes), LuminPackSerializeHotShapes());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeScatteredItems), LuminPackSerializeScatteredItems());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeScatteredLinkedShapes), LuminPackSerializeScatteredLinkedShapes());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeScatteredShapeSet), LuminPackSerializeScatteredShapeSet());
        BenchmarkPayloadRegistry.Register(nameof(LuminPackSerializeScatteredShapeMap), LuminPackSerializeScatteredShapeMap());
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeScatteredLinkedShapes), MemoryPackSerializeScatteredLinkedShapes());
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeScatteredShapeSet), MemoryPackSerializeScatteredShapeSet());
        BenchmarkPayloadRegistry.Register(nameof(MemoryPackSerializeScatteredShapeMap), MemoryPackSerializeScatteredShapeMap());
#endif
        _memoryPackTarget = Targets(2);
    }

    /// <summary>The objects a read into an existing array reuses, shuffled as <see cref="Items"/> are.</summary>
    private static ScatteredItem[] Targets(int seed)
    {
        var targets = new ScatteredItem[Count];
        for (int i = 0; i < Count; i++)
            targets[i] = new ScatteredItem();
        new Random(seed).Shuffle(targets);
        return targets;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredShapesSerialize")]
    public int NinoSerializeScatteredShapes()
    {
        _ninoBuffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(ScatteredShapes, _ninoBuffer);
#else
        NinoSerializer.Serialize(ScatteredShapes, _ninoBuffer);
#endif
        return _ninoBuffer.WrittenCount;
    }

#if !NINO_BENCH_V3
    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredLinkedShapesSerialize")]
    public int NinoSerializeScatteredLinkedShapes()
    {
        _ninoBuffer.ResetWrittenCount();
        NinoSerializer.Serialize(LinkedShapeInput.Shapes, _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredShapeSetSerialize")]
    public int NinoSerializeScatteredShapeSet()
    {
        _ninoBuffer.ResetWrittenCount();
        NinoSerializer.Serialize(SetShapeInput.Shapes, _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredShapeMapSerialize")]
    public int NinoSerializeScatteredShapeMap()
    {
        _ninoBuffer.ResetWrittenCount();
        NinoSerializer.Serialize(MapShapeInput.Shapes, _ninoBuffer);
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredShapesDeserializeInto")]
    public Shape[] NinoDeserializeScatteredShapesInto()
    {
        _shapeTarget ??= MakeShapeTarget();
        NinoDeserializer.Deserialize(ShapePayload.Bytes, ref _shapeTarget);
        return _shapeTarget;
    }

    private static Shape[] MakeShapeTarget()
    {
        var shapes = Array.ConvertAll(InOrderShapes, static shape => shape is Circle ? (Shape)new Circle() : new Rect());
        new Random(20240607).Shuffle(shapes);
        return shapes;
    }
#endif

    [Benchmark, BenchmarkCategory("ScatteredShapesSerialize")]
    public int MemoryPackSerializeScatteredShapes()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, ScatteredShapes);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("InOrderShapesSerialize")]
    public int NinoSerializeInOrderShapes()
    {
        _ninoBuffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(InOrderShapes, _ninoBuffer);
#else
        NinoSerializer.Serialize(InOrderShapes, _ninoBuffer);
#endif
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("InOrderShapesSerialize")]
    public int MemoryPackSerializeInOrderShapes()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, InOrderShapes);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("HotShapesSerialize")]
    public int NinoSerializeHotShapes()
    {
        _ninoBuffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(HotShapes, _ninoBuffer);
#else
        NinoSerializer.Serialize(HotShapes, _ninoBuffer);
#endif
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("HotShapesSerialize")]
    public int MemoryPackSerializeHotShapes()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, HotShapes);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredItemsSerialize")]
    public int NinoSerializeScatteredItems()
    {
        _ninoBuffer.ResetWrittenCount();
#if NINO_BENCH_V3
        NinoGen.Serializer.Serialize(Items, _ninoBuffer);
#else
        NinoSerializer.Serialize(Items, _ninoBuffer);
#endif
        return _ninoBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ScatteredItemsSerialize")]
    public int MemoryPackSerializeScatteredItems()
    {
        _memoryPackBuffer.ResetWrittenCount();
        MemoryPackSerializer.Serialize(_memoryPackBuffer, Items);
        return _memoryPackBuffer.WrittenCount;
    }

    [Benchmark(Baseline = true), BenchmarkCategory("ScatteredItemsDeserializeInto")]
    public ScatteredItem[] NinoDeserializeScatteredItemsInto()
    {
#if NINO_BENCH_V3
        // A new array and new items: v3 has no overload that reads into an existing array or [NinoType] object.
        NinoGen.Deserializer.Deserialize(NinoItems, out ScatteredItem[] ret);
        return ret;
#else
        NinoDeserializer.Deserialize(NinoItems, ref _ninoTarget);
        return _ninoTarget;
#endif
    }

    [Benchmark, BenchmarkCategory("ScatteredItemsDeserializeInto")]
    public ScatteredItem[] MemoryPackDeserializeScatteredItemsInto()
    {
        MemoryPackSerializer.Deserialize(MemoryPackItems, ref _memoryPackTarget);
        return _memoryPackTarget;
    }

#if !NINO_BENCH_V3
    [Benchmark, BenchmarkCategory("ScatteredShapesSerialize")]
    public int MessagePackSerializeScatteredShapes()
    {
        _messagePackBuffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_messagePackBuffer, ScatteredShapes);
        return _messagePackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ScatteredShapesSerialize")]
    public int ProtobufSerializeScatteredShapes()
    {
        _protobufStream.SetLength(0);
        Serializer.Serialize(_protobufStream, ScatteredShapes);
        return (int)_protobufStream.Length;
    }

    [Benchmark, BenchmarkCategory("InOrderShapesSerialize")]
    public int MessagePackSerializeInOrderShapes()
    {
        _messagePackBuffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_messagePackBuffer, InOrderShapes);
        return _messagePackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("InOrderShapesSerialize")]
    public int ProtobufSerializeInOrderShapes()
    {
        _protobufStream.SetLength(0);
        Serializer.Serialize(_protobufStream, InOrderShapes);
        return (int)_protobufStream.Length;
    }

    [Benchmark, BenchmarkCategory("HotShapesSerialize")]
    public int MessagePackSerializeHotShapes()
    {
        _messagePackBuffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_messagePackBuffer, HotShapes);
        return _messagePackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("HotShapesSerialize")]
    public int ProtobufSerializeHotShapes()
    {
        _protobufStream.SetLength(0);
        Serializer.Serialize(_protobufStream, HotShapes);
        return (int)_protobufStream.Length;
    }

    [Benchmark, BenchmarkCategory("ScatteredItemsSerialize")]
    public int MessagePackSerializeScatteredItems()
    {
        _messagePackBuffer.ResetWrittenCount();
        MessagePackSerializer.Serialize(_messagePackBuffer, Items);
        return _messagePackBuffer.WrittenCount;
    }

    [Benchmark, BenchmarkCategory("ScatteredItemsSerialize")]
    public int ProtobufSerializeScatteredItems()
    {
        _protobufStream.SetLength(0);
        Serializer.Serialize(_protobufStream, Items);
        return (int)_protobufStream.Length;
    }
#endif
}
