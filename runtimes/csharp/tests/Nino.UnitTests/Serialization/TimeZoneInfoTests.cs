using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nino.Core;

#nullable disable
namespace Nino.UnitTests;

/// <summary>Zones and cultures a read remembers per thread: what it may return without a lookup.</summary>
[TestClass]
public class TimeZoneInfoTests
{
    private static T RoundTrip<T>(T value) => NinoDeserializer.Deserialize<T>(NinoSerializer.Serialize(value));

    [TestMethod]
    public void RepeatedZonesReadAsTheRuntimesOwn()
    {
        for (int round = 0; round < 3; round++)
        {
            foreach (string id in new[] { "UTC", "Europe/Berlin", "Asia/Tokyo", "America/New_York", "Asia/Shanghai" })
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                var read = RoundTrip(zone);
                Assert.AreEqual(zone.Id, read.Id);
                Assert.IsTrue(zone.HasSameRules(read), id);
            }
        }
    }

    [TestMethod]
    public void ACustomZoneWithASystemIdKeepsItsRules()
    {
        foreach (string id in new[] { "UTC", "Europe/Berlin" })
        {
            var system = TimeZoneInfo.FindSystemTimeZoneById(id);
            var custom = TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(5), "mine", "mine");
            // The system zone first, so that it is the remembered one.
            Assert.IsTrue(system.HasSameRules(RoundTrip(system)));
            Assert.AreEqual(TimeSpan.FromHours(5), RoundTrip(custom).BaseUtcOffset, id);
            Assert.AreEqual(system.BaseUtcOffset, RoundTrip(system).BaseUtcOffset, id);
        }
    }

    /// <summary>Ids that name a folder of the system's zone files, or no file it can open.</summary>
    [TestMethod]
    public void ACustomZoneWithAnUnreadableIdRoundTrips()
    {
        foreach (string id in new[] { "Europe", "America/Argentina", "../zoneinfo", "Europe/Berlin/x" })
        {
            var custom = TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(3), "mine", "mine");
            var read = RoundTrip(custom);
            Assert.AreEqual(id, read.Id);
            Assert.AreEqual(TimeSpan.FromHours(3), read.BaseUtcOffset, id);
        }
    }

    [TestMethod, DoNotParallelize]
    public void ClearCachedDataDropsRememberedZones()
    {
        var before = RoundTrip(TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        TimeZoneInfo.ClearCachedData();
        var current = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var after = RoundTrip(current);
        Assert.AreNotSame(before, after);
        Assert.AreSame(current, after);
    }

    [TestMethod]
    public void TruncatedZonesAreInvalid()
    {
        var bytes = NinoSerializer.Serialize(TimeZoneInfo.Utc);
        for (int length = 0; length < bytes.Length; length++)
        {
            var part = bytes.AsSpan(0, length).ToArray();
            Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<TimeZoneInfo>(part));
        }
    }

    [TestMethod]
    public void AlternatingCulturesReadAsTheRuntimesOwn()
    {
        for (int round = 0; round < 3; round++)
            foreach (string name in new[] { "", "en-US", "zh-CN", "de-DE", "ja-JP" })
                Assert.AreEqual(name, RoundTrip(CultureInfo.GetCultureInfo(name)).Name);
    }
}
