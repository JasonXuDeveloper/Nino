using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Rank 2 to 4 arrays whose lower bounds are not zero write the bytes of the zero-based array of the same
/// lengths; reading gives a zero-based array (#614).
/// </summary>
[TestClass]
public class MultiDimLowerBoundTests
{
    [TestMethod]
    public void Rank2UnmanagedWritesTheZeroBasedBytes()
    {
        int[,] shifted = (int[,])Array.CreateInstance(typeof(int), new[] { 2, 3 }, new[] { 1, 4 });
        int[,] zeroBased = new int[2, 3];
        Fill2(shifted, zeroBased, i => i * 10 + 1);

        AssertSameBytesAndZeroBasedRead(shifted, zeroBased);
    }

    [TestMethod]
    public void Rank2ManagedWritesTheZeroBasedBytes()
    {
        string[,] shifted = (string[,])Array.CreateInstance(typeof(string), new[] { 2, 2 }, new[] { -3, 5 });
        string[,] zeroBased = new string[2, 2];
        Fill2(shifted, zeroBased, i => i == 1 ? null : "s" + i);

        AssertSameBytesAndZeroBasedRead(shifted, zeroBased);
    }

    [TestMethod]
    public void Rank3UnmanagedWritesTheZeroBasedBytes()
    {
        int[,,] shifted = (int[,,])Array.CreateInstance(typeof(int), new[] { 2, 2, 2 }, new[] { 2, 0, 7 });
        int[,,] zeroBased = new int[2, 2, 2];
        Fill3(shifted, zeroBased, i => i - 3);

        AssertSameBytesAndZeroBasedRead(shifted, zeroBased);
    }

    [TestMethod]
    public void Rank3ManagedWritesTheZeroBasedBytes()
    {
        string[,,] shifted = (string[,,])Array.CreateInstance(typeof(string), new[] { 2, 1, 3 }, new[] { 1, 2, 3 });
        string[,,] zeroBased = new string[2, 1, 3];
        Fill3(shifted, zeroBased, i => "r" + i);

        AssertSameBytesAndZeroBasedRead(shifted, zeroBased);
    }

    [TestMethod]
    public void Rank4UnmanagedWritesTheZeroBasedBytes()
    {
        int[,,,] shifted = (int[,,,])Array.CreateInstance(typeof(int), new[] { 2, 1, 2, 2 }, new[] { 4, 5, 6, 7 });
        int[,,,] zeroBased = new int[2, 1, 2, 2];
        Fill4(shifted, zeroBased, i => i + 100);

        AssertSameBytesAndZeroBasedRead(shifted, zeroBased);
    }

    [TestMethod]
    public void Rank4ManagedWritesTheZeroBasedBytes()
    {
        string[,,,] shifted =
            (string[,,,])Array.CreateInstance(typeof(string), new[] { 1, 2, 1, 2 }, new[] { -1, 8, 0, 3 });
        string[,,,] zeroBased = new string[1, 2, 1, 2];
        Fill4(shifted, zeroBased, i => i == 2 ? null : "q" + i);

        AssertSameBytesAndZeroBasedRead(shifted, zeroBased);
    }

    static void AssertSameBytesAndZeroBasedRead<T>(T shifted, T zeroBased)
    {
        byte[] expected = NinoSerializer.Serialize(zeroBased);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(shifted));

        var output = new ArrayBufferWriter<byte>(expected.Length + 3);
        output.GetSpan(expected.Length + 3).Fill(0xCC);
        output.Advance(3);
        NinoSerializer.Serialize(shifted, output);
        CollectionAssert.AreEqual(expected, output.WrittenSpan[3..].ToArray());

        T read = NinoDeserializer.Deserialize<T>(expected);
        Array readArray = (Array)(object)read;
        Array original = (Array)(object)zeroBased;
        Assert.AreEqual(original.Rank, readArray.Rank);
        for (int d = 0; d < readArray.Rank; d++)
        {
            Assert.AreEqual(0, readArray.GetLowerBound(d));
            Assert.AreEqual(original.GetLength(d), readArray.GetLength(d));
        }

        CollectionAssert.AreEqual(zeroBased as Array, readArray);
    }

    static void Fill2<T>(T[,] shifted, T[,] zeroBased, Func<int, T> value)
    {
        int i = 0;
        for (int a = 0; a < shifted.GetLength(0); a++)
        for (int b = 0; b < shifted.GetLength(1); b++)
        {
            T item = value(i++);
            shifted[shifted.GetLowerBound(0) + a, shifted.GetLowerBound(1) + b] = item;
            zeroBased[a, b] = item;
        }
    }

    static void Fill3<T>(T[,,] shifted, T[,,] zeroBased, Func<int, T> value)
    {
        int i = 0;
        for (int a = 0; a < shifted.GetLength(0); a++)
        for (int b = 0; b < shifted.GetLength(1); b++)
        for (int c = 0; c < shifted.GetLength(2); c++)
        {
            T item = value(i++);
            shifted[shifted.GetLowerBound(0) + a, shifted.GetLowerBound(1) + b, shifted.GetLowerBound(2) + c] =
                item;
            zeroBased[a, b, c] = item;
        }
    }

    static void Fill4<T>(T[,,,] shifted, T[,,,] zeroBased, Func<int, T> value)
    {
        int i = 0;
        for (int a = 0; a < shifted.GetLength(0); a++)
        for (int b = 0; b < shifted.GetLength(1); b++)
        for (int c = 0; c < shifted.GetLength(2); c++)
        for (int d = 0; d < shifted.GetLength(3); d++)
        {
            T item = value(i++);
            shifted[shifted.GetLowerBound(0) + a, shifted.GetLowerBound(1) + b, shifted.GetLowerBound(2) + c,
                shifted.GetLowerBound(3) + d] = item;
            zeroBased[a, b, c, d] = item;
        }
    }
}
