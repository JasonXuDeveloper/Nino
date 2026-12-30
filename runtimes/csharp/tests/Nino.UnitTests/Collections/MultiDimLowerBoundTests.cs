using System;
using System.Buffers;
using System.Collections;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// Arrays of rank 2 and up whose lower bounds are not zero write the bytes of the zero-based array of the same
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
    [DataRow(new[] { 1, 2, 1, 2, 2 }, new[] { -1, 8, 0, 3, 1 })]
    [DataRow(new[] { 2, 1, 1, 2, 1, 2 }, new[] { 0, 1, 2, 3, 4, -5 })]
    [DataRow(new[] { 0, 3 }, new[] { 5, -2 })]
    [DataRow(new[] { 2, 0, 3 }, new[] { 1, 2, 3 })]
    [DataRow(new[] { 2, 3, 1, 0 }, new[] { 1, 2, 3, 4 })]
    [DataRow(new[] { 2, 3, 1, 0, 2 }, new[] { 1, 2, 3, 4, 5 })]
    public void LowerBoundsAreNotWritten(int[] lengths, int[] lowerBounds)
    {
        Check(lengths, lowerBounds, i => i * 10 + 1);
        Check(lengths, lowerBounds, i => i % 2 == 0);
        Check(lengths, lowerBounds, i => i == 1 ? null : (long?)i << 40);
        Check(lengths, lowerBounds, i => new GridCell { Kind = (byte)i, Id = i * 7L });
        Check(lengths, lowerBounds, i => i == 1 ? null : "s" + i);
        Check(lengths, lowerBounds, i => i == 1 ? null : new GridDog { Name = "d" + i });
    }

    [TestMethod]
    public void AnArrayOfASubtypeIsNotReadInto()
    {
        // A GridCat[,] is a GridAnimal[,] to the compiler, but must never hold a dog.
        GridAnimal dog = new GridDog { Name = "rex" };
        ReadOver<GridAnimal[,]>(new[,] { { dog } }, new GridCat[1, 1]);
        ReadOver<GridAnimal[,,]>(new[,,] { { { dog } } }, new GridCat[1, 1, 1]);
        ReadOver<GridAnimal[,,,]>(new[,,,] { { { { dog } } } }, new GridCat[1, 1, 1, 1]);
        ReadOver<GridAnimal[,,,,]>(new[,,,,] { { { { { dog } } } } }, new GridCat[1, 1, 1, 1, 1]);
        // Nor does one of the right type lose its place.
        var kept = new GridAnimal[1, 1];
        var target = kept;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new[,] { { dog } }), ref target);
        Assert.AreSame(kept, target);
    }

    private static void ReadOver<TArray>(TArray dogs, TArray cats)
    {
        var target = cats;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(dogs), ref target);
        Assert.AreEqual(typeof(TArray), target.GetType());
        Assert.AreEqual("rex", ((Array)(object)target).Cast<GridDog>().Single().Name);
        Assert.IsNull(((Array)(object)cats).Cast<GridCat>().Single());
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
            case 4: Check((T[,,,])shifted, (T[,,,])zeroBased); break;
            case 5: Check((T[,,,,])shifted, (T[,,,,])zeroBased); break;
            default: Check((T[,,,,,])shifted, (T[,,,,,])zeroBased); break;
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

        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize((TArray)(object)read));

        // Into an array of these lengths: its own lower bounds stay, and so does the array.
        var target = (TArray)((Array)(object)shifted).Clone();
        ((IList)target).Clear();
        var same = target;
        NinoDeserializer.Deserialize(expected, ref target);
        Assert.AreSame((object)same, target);
        CollectionAssert.AreEqual(expected, NinoSerializer.Serialize(target));
        for (int d = 0; d < original.Rank; d++)
            Assert.AreEqual(((Array)(object)shifted).GetLowerBound(d), ((Array)(object)target).GetLowerBound(d));
    }
}

/// <summary>Raw, with padding behind its first member.</summary>
[NinoType]
public partial struct GridCell
{
    public byte Kind;
    public long Id;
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
