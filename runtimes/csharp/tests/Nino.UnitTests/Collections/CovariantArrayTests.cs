using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

/// <summary>
/// A <c>Cat[]</c> is an <c>Animal[]</c> to the compiler, but must never hold a dog: a read into one makes an array of its
/// own instead, whatever the way in. Nothing else would notice: the elements are read behind a reference, without the
/// runtime's check of each store.
/// </summary>
[TestClass]
public class CovariantArrayTests
{
    [TestMethod]
    [DataRow(1, DisplayName = "of the same length")]
    [DataRow(3, DisplayName = "shorter")]
    [DataRow(0, DisplayName = "longer")]
    public void AnArrayIsNotReadInto(int length)
    {
        var cats = new GridCat[1];
        GridAnimal[] target = cats;
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(Dogs(length)), ref target);
        AssertDogs(target, length);
        Assert.IsNull(cats[0]);
    }

    [TestMethod]
    public void ItsObjectsAreNotReadIntoEither()
    {
        var cat = new GridCat { Lives = 9 };
        var cats = new[] { cat };
        GridAnimal[] target = cats;
        NinoDeserializer.Deserialize(
            NinoSerializer.Serialize(new GridAnimal[] { new GridCat { Lives = 3 } }), ref target);
        Assert.AreEqual(typeof(GridAnimal[]), target.GetType());
        Assert.AreEqual(3, ((GridCat)target[0]).Lives);
        Assert.AreSame(cat, cats[0]);
        Assert.AreEqual(9, cat.Lives);
    }

    [TestMethod]
    public void AMemberIsNotReadInto()
    {
        var cats = new GridCat[2];
        var home = new CovariantHome { Animals = cats, Rows = new GridAnimal[][] { cats } };
        NinoDeserializer.Deserialize(
            NinoSerializer.Serialize(new CovariantHome { Animals = Dogs(2), Rows = new[] { Dogs(2) } }), ref home);
        AssertDogs(home.Animals, 2);
        AssertDogs(home.Rows[0], 2);
        Assert.IsNull(cats[0]);
        Assert.IsNull(cats[1]);
    }

    [TestMethod]
    public void ASegmentIsNotReadInto()
    {
        var cats = new GridCat[2];
        var target = new ArraySegment<GridAnimal>(cats);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ArraySegment<GridAnimal>(Dogs(2))), ref target);
        AssertDogs(target.ToArray(), 2);
        Assert.IsNull(cats[0]);
    }

    [TestMethod]
    public void ArraysOfRank5AreNotReadInto()
    {
        var cats = new GridCat[1, 1, 1, 1, 1];
        GridAnimal[,,,,] target = cats;
        var dogs = new GridAnimal[1, 1, 1, 1, 1];
        dogs[0, 0, 0, 0, 0] = new GridDog { Name = "0" };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(dogs), ref target);
        Assert.AreEqual("0", ((GridDog)target[0, 0, 0, 0, 0]).Name);
        Assert.IsNull(cats[0, 0, 0, 0, 0]);
    }

    private static GridAnimal[] Dogs(int count)
    {
        var dogs = new GridAnimal[count];
        for (int i = 0; i < count; i++)
            dogs[i] = new GridDog { Name = i.ToString() };
        return dogs;
    }

    private static void AssertDogs(GridAnimal[] animals, int count)
    {
        Assert.AreEqual(typeof(GridAnimal[]), animals.GetType());
        Assert.AreEqual(count, animals.Length);
        for (int i = 0; i < count; i++)
            Assert.AreEqual(i.ToString(), ((GridDog)animals[i]).Name);
    }
}

[NinoType]
public partial class CovariantHome
{
    public GridAnimal[] Animals;
    public GridAnimal[][] Rows;
}
