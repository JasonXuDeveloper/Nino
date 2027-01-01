// NinoSettings.Untrusted is newer than v4.0.0-rc.7: left out of A/B runs against older releases.
#if !NINO_BENCH_LEGACY
using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using MemoryPack;
#if !NINO_BENCH_V3
using Nino.Core;
using LuminPack;
#endif

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// On v4, reads in <c>NinoSettings.Untrusted</c> mode, which checks every value no constructor makes (a DateTime past
/// its maximum, a bool other than 0 or 1) before copying raw values: a list of 1,000 raw structs with such fields,
/// against MemoryPack's unchecked copy and LuminPack's default read. The setting is process-wide and frozen on first use, so it is set
/// in the static constructor, before this class touches Nino: BenchmarkDotNet runs each case in a process of its own
/// (its host, which only lists the cases, may have frozen it before). Under --verify and asm.py (one process for
/// every class) it is already frozen and the cases run in trusted mode.
/// </summary>
[NinoJob(payload: false)]
public class UntrustedTest
{
    private const int N = 1000;
    private static readonly List<CheckedSample> Samples;
    private static readonly byte[] NinoSamplesBytes;
    private static readonly byte[] MemoryPackSamplesBytes;
#if !NINO_BENCH_V3
    private static readonly byte[] LuminPackSamplesBytes;
#endif

    static UntrustedTest()
    {
#if !NINO_BENCH_V3
        // Frozen already where another class used Nino first in this process: under --verify, asm.py's warm-up and
        // BenchmarkDotNet's host, none of which times a case.
        try
        {
            NinoSettings.Untrusted = true;
        }
        catch (InvalidOperationException)
        {
        }
#endif

        Samples = Enumerable.Range(0, N).Select(i => new CheckedSample
        {
            At = BenchmarkRandom.Now.AddSeconds(i * 37), Value = i * 0.25, Id = i * 7, Valid = i % 3 != 0,
        }).ToList();
#if NINO_BENCH_V3
        NinoSamplesBytes = NinoGen.Serializer.Serialize(Samples);
#else
        NinoSamplesBytes = NinoSerializer.Serialize(Samples);
#endif
        MemoryPackSamplesBytes = MemoryPackSerializer.Serialize(Samples);
#if !NINO_BENCH_V3
        LuminPackSamplesBytes = LuminPackBuffers.Bytes(Samples, (value, writer) => LuminPackSerializer.Serialize(value, writer));
#endif
    }

    [Benchmark(Baseline = true), BenchmarkCategory("UntrustedListDeserialize")]
    public List<CheckedSample> NinoDeserializeUntrustedList()
    {
#if NINO_BENCH_V3
        NinoGen.Deserializer.Deserialize(NinoSamplesBytes, out List<CheckedSample> ret);
        return ret;
#else
        return NinoDeserializer.Deserialize<List<CheckedSample>>(NinoSamplesBytes);
#endif
    }

    [Benchmark, BenchmarkCategory("UntrustedListDeserialize")]
    public List<CheckedSample> MemoryPackDeserializeUntrustedList() =>
        MemoryPackSerializer.Deserialize<List<CheckedSample>>(MemoryPackSamplesBytes);
#if !NINO_BENCH_V3
    [Benchmark, BenchmarkCategory("UntrustedListDeserialize")]
    public List<CheckedSample> LuminPackDeserializeUntrustedList() =>
        LuminPackSerializer.Deserialize<List<CheckedSample>>(LuminPackSamplesBytes);
#endif

}
#endif
