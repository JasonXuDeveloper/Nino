using System;
using System.Buffers;
using System.Linq;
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
    [DataRow(new[] { 2, 3 }, new[] { 1, 4 })]
    [DataRow(new[] { 2, 2 }, new[] { -3, 5 })]
    [DataRow(new[] { 2, 2, 2 }, new[] { 2, 0, 7 })]
    [DataRow(new[] { 2, 1, 3 }, new[] { 1, 2, 3 })]
    [DataRow(new[] { 2, 1, 2, 2 }, new[] { 4, 5, 6, 7 })]
    [DataRow(new[] { 1, 2, 1, 2 }, new[] { -1, 8, 0, 3 })]
    public void LowerBoundsAreNotWritten(int[] lengths, int[] lowerBounds)
    {
        Check(lengths, lowerBounds, i => i * 10 + 1);
        Check(lengths, lowerBounds, i => i == 1 ? null : "s" + i);
    }

    [TestMethod]
    public void AnArrayWithLowerBoundsIsReadInto()
    {
        var target = (int[,])Array.CreateInstance(typeof(int), new[] { 1, 2 }, new[] { 3, 4 });
        var same = target;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new[,] { { 7, 8 } }), ref target);
        Assert.AreSame(same, target);
        Assert.AreEqual(7, target[3, 4]);
        Assert.AreEqual(8, target[3, 5]);
    }

    [TestMethod]
    public void AnArrayOfASubtypeIsNotReadInto()
    {
        // A GridCat[,] is a GridAnimal[,] to the compiler, but must never hold a dog.
        var cats = new GridCat[1, 1];
        GridAnimal[,] target = cats;
        NinoDeserializer.Deserialize(
            NinoSerializer.Serialize(new GridAnimal[,] { { new GridDog { Name = "rex" } } }), ref target);
        Assert.AreEqual(typeof(GridAnimal[,]), target.GetType());
        Assert.AreEqual("rex", ((GridDog)target[0, 0]).Name);
        Assert.IsNull(cats[0, 0]);
    }

    private static void Check<T>(int[] lengths, int[] lowerBounds, Func<int, T> value)
    {
        var shifted = Array.CreateInstance(typeof(T), lengths, lowerBounds);
        var zeroBased = Array.CreateInstance(typeof(T), lengths);
        for (int i = 0; i < zeroBased.Length; i++)
        {
            // The place of element i, the last index varying fastest.
            var at = new int[lengths.Length];
            for (int d = lengths.Length - 1, rest = i; d >= 0; rest /= lengths[d--])
                at[d] = rest % lengths[d];
            zeroBased.SetValue(value(i), at);
            shifted.SetValue(value(i), at.Zip(lowerBounds, (index, bound) => index + bound).ToArray());
        }

        switch (lengths.Length)
        {
            case 2: Check((T[,])shifted, (T[,])zeroBased); break;
            case 3: Check((T[,,])shifted, (T[,,])zeroBased); break;
            default: Check((T[,,,])shifted, (T[,,,])zeroBased); break;
        }
    }

    private static void Check<TArray>(TArray shifted, TArray zeroBased)
    {
        byte[] expected = NinoSerializer.Serialize(zeroBased);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(shifted));

        var output = new ArrayBufferWriter<byte>(expected.Length + 3);
        output.GetSpan(expected.Length + 3).Fill(0xCC);
        output.Advance(3);
        NinoSerializer.Serialize(shifted, output);
        CollectionAssert.AreEqual(expected, output.WrittenSpan[3..].ToArray());

        var original = (Array)(object)zeroBased;
        var read = (Array)(object)NinoDeserializer.Deserialize<TArray>(expected);
        for (int d = 0; d < original.Rank; d++)
        {
            Assert.AreEqual(0, read.GetLowerBound(d));
            Assert.AreEqual(original.GetLength(d), read.GetLength(d));
        }

        CollectionAssert.AreEqual(original, read);
    }
}

[NinoType]
public abstract partial class GridAnimal
{
}

[NinoType]
public partial class GridCat : GridAnimal
{
    public int Lives;
}

[NinoType]
public partial class GridDog : GridAnimal
{
    public string Name;
}
