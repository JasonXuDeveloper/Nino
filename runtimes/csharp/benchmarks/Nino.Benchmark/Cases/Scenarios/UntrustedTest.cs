// NinoSettings.Untrusted is newer than v4.0.0-rc.7: left out of A/B runs against older releases.
#if !NINO_BENCH_LEGACY
using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using MemoryPack;
using Nino.Core;

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// Reads in <see cref="NinoSettings.Untrusted"/> mode, which checks every value no constructor makes (a DateTime past
/// its maximum, a bool other than 0 or 1) before copying raw values: a list of 1,000 raw structs with such fields,
/// against MemoryPack, which copies them unchecked. The setting is process-wide and frozen on first use, so it is set
/// in the static constructor, before this class touches Nino: BenchmarkDotNet runs each case in a process of its own
/// (its host, which only lists the cases, may have frozen it before). Under --verify and asm.py (one process for
/// every class) it is already frozen and the cases run in trusted mode.
/// </summary>
[HideColumns("StdDev", "RatioSD", "Error")]
[MinColumn, MaxColumn]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[NinoJob]
[GcServer(true)]
[MemoryDiagnoser]
[MarkdownExporterAttribute.GitHub]
public class UntrustedTest
{
    private const int N = 1000;
    private static readonly List<CheckedSample> Samples;
    private static readonly byte[] NinoSamplesBytes;
    private static readonly byte[] MemoryPackSamplesBytes;
    private static readonly byte[] NinoLongsBytes;
    private static readonly byte[] NinoDecimalsBytes;

    static UntrustedTest()
    {
        // Frozen already where another class used Nino first in this process: under --verify, asm.py's warm-up and
        // BenchmarkDotNet's host, none of which times a case.
        try
        {
            NinoSettings.Untrusted = true;
        }
        catch (InvalidOperationException)
        {
        }

        Samples = Enumerable.Range(0, N).Select(i => new CheckedSample
        {
            At = BenchmarkRandom.Now.AddSeconds(i * 37), Value = i * 0.25, Id = i * 7, Valid = i % 3 != 0,
        }).ToList();
        NinoSamplesBytes = NinoSerializer.Serialize(Samples);
        NinoLongsBytes = NinoSerializer.Serialize(Enumerable.Range(0, N).Select(i => i % 5 == 0 ? null : (long?)(i * 7919L)).ToArray());
        NinoDecimalsBytes = NinoSerializer.Serialize(Enumerable.Range(0, N).Select(i => i % 5 == 0 ? null : (decimal?)(i * 1.25m)).ToArray());
        MemoryPackSamplesBytes = MemoryPackSerializer.Serialize(Samples);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("UntrustedListDeserialize")]
    public List<CheckedSample> NinoDeserializeUntrustedList() =>
        NinoDeserializer.Deserialize<List<CheckedSample>>(NinoSamplesBytes);

    [Benchmark, BenchmarkCategory("UntrustedListDeserialize")]
    public List<CheckedSample> MemoryPackDeserializeUntrustedList() =>
        MemoryPackSerializer.Deserialize<List<CheckedSample>>(MemoryPackSamplesBytes);

    // A/B only (#300): T? slots read in Untrusted mode.
    [Benchmark, BenchmarkCategory("UntrustedNullableLongsDeserialize")]
    public long?[] NinoDeserializeUntrustedNullableLongs() => NinoDeserializer.Deserialize<long?[]>(NinoLongsBytes);

    [Benchmark, BenchmarkCategory("UntrustedNullableDecimalsDeserialize")]
    public decimal?[] NinoDeserializeUntrustedNullableDecimals() => NinoDeserializer.Deserialize<decimal?[]>(NinoDecimalsBytes);
}
#endif
