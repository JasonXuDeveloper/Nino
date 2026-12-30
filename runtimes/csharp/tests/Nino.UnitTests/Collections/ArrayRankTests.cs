using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;
using Nino.Core.CompilerServices;

namespace Nino.UnitTests;

[TestClass]
public class ArrayRankTests
{
    [TestMethod]
    public void GeneratedRankFiveMemberRoundTrips()
    {
        var value = new RankedMember { Grid = new int[1, 1, 1, 1, 2] };
        value.Grid[0, 0, 0, 0, 1] = 42;
        var read = NinoDeserializer.Deserialize<RankedMember>(NinoSerializer.Serialize(value));
        Assert.AreEqual(42, read.Grid[0, 0, 0, 0, 1]);
    }

    [TestMethod]
    public void HigherRankFormatterRejectsMismatchedElementType()
    {
        var array = new int[1, 1, 1, 1, 1];
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            NinoDirect.Serialize<int[,,,,], HigherRankArrayFormatter<int[,,,,], long, UnmanagedFormatter<long>>>(array));
    }

    [TestMethod]
    [DataRow(2, 0)]
    [DataRow(3, 1)]
    [DataRow(4, 3)]
    [DataRow(5, 4)]
    [DataRow(32, 31)]
    public void LowerBoundsAreNotStored(int rank, int dimension)
    {
        // The legacy rank 2–4 formatter supports explicit bounds for empty arrays.
        foreach (int count in rank <= 4 ? new[] { 0 } : new[] { 0, 2 })
        foreach (int bound in new[] { -1, 1 })
        {
            var lengths = Enumerable.Repeat(1, rank).ToArray();
            var bounds = new int[rank];
            bounds[dimension] = bound;
            lengths[dimension] = count;
            var value = Array.CreateInstance(typeof(int), lengths, bounds);
            for (int i = 0; i < count; i++)
            {
                var indices = (int[])bounds.Clone();
                indices[dimension] += i;
                value.SetValue(10 + i, indices);
            }

            var type = value.GetType();
            var bytes = NinoSerializer.SerializeBoxed(value, type);
            var output = new ArrayBufferWriter<byte>();
            NinoSerializer.SerializeBoxed(value, output, type);
            CollectionAssert.AreEqual(bytes, output.WrittenSpan.ToArray());
            var read = (Array)NinoDeserializer.DeserializeBoxed(bytes, type);
            CollectionAssert.AreEqual(lengths, Enumerable.Range(0, rank).Select(read.GetLength).ToArray());
            Assert.AreEqual(0, read.GetLowerBound(dimension));
            CollectionAssert.AreEqual(value.Cast<int>().ToArray(), read.Cast<int>().ToArray());
        }
    }

    [TestMethod]
    public void RankOneArrayWithExplicitBoundsIsUnsupported()
    {
        var value = Array.CreateInstance(typeof(int), new[] { 2 }, new[] { 1 });
        var error = Assert.ThrowsExactly<NotSupportedException>(() => NinoSerializer.SerializeBoxed(value, value.GetType()));
        StringAssert.Contains(error.Message, "explicit bounds");
    }

    [TestMethod]
    public void LowerRankReadAllocatesZeroBasedWhenTheShapeDiffers()
    {
        var source = new int[,] { { 10, 20 } };
        object existing = Array.CreateInstance(typeof(int), new[] { 1, 3 }, new[] { 0, -1 });
        NinoDeserializer.DeserializeBoxed(NinoSerializer.SerializeBoxed(source, typeof(int[,])), ref existing, typeof(int[,]));
        var grid = (int[,])existing;
        Assert.AreEqual(0, grid.GetLowerBound(1));
        Assert.AreEqual(20, grid[0, 1]);
    }

    [TestMethod]
    [DataRow(new[] { 50_000, 50_000, 0 })]
    [DataRow(new[] { 50_000, 50_000, 1, 0 })]
    [DataRow(new[] { 50_000, 50_000, 1, 1, 0 })]
    public void AnEmptyArrayOfLongDimensionsIsReadAtEveryRank(int[] lengths)
    {
        // The product of the leading lengths is more than an array can hold, but the array has no element.
        var value = Array.CreateInstance(typeof(int), lengths);
        var read = (Array)NinoDeserializer.DeserializeBoxed(NinoSerializer.SerializeBoxed(value, value.GetType()), value.GetType());
        CollectionAssert.AreEqual(lengths, Enumerable.Range(0, lengths.Length).Select(read.GetLength).ToArray());
    }

    [TestMethod]
    public void HigherRanksCheckAllLengthsAndReplaceADifferentShape()
    {
        var type = typeof(int).MakeArrayType(5);
        var header = new byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), -1);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.DeserializeBoxed(header, type));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0), 65_536);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 65_536);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 0);
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.DeserializeBoxed(header, type));

        var value = new int[1, 1, 1, 1, 2];
        value[0, 0, 0, 0, 1] = 23;
        var bytes = NinoSerializer.SerializeBoxed(value, type);
        object destination = Array.CreateInstance(typeof(int), new[] { 1, 1, 1, 1, 3 }, new[] { 0, 0, 0, 0, -1 });
        NinoDeserializer.DeserializeBoxed(bytes, ref destination, type);
        var roundTrip = (int[,,,,])destination;
        Assert.AreEqual(0, roundTrip.GetLowerBound(4));
        Assert.AreEqual(23, roundTrip[0, 0, 0, 0, 1]);

        var empty = new int[2, 0, 4, 5, 6];
        var read = (Array)NinoDeserializer.DeserializeBoxed(NinoSerializer.SerializeBoxed(empty, type), type);
        CollectionAssert.AreEqual(new[] { 2, 0, 4, 5, 6 }, Enumerable.Range(0, 5).Select(read.GetLength).ToArray());
        Assert.IsNull(NinoDeserializer.DeserializeBoxed(NinoSerializer.SerializeBoxed(null, type), type));
    }
}

[NinoType]
public sealed class RankedMember
{
    public int[,,,,] Grid;
}
