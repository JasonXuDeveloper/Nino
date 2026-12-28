// EXPERIMENT (bench/ab only): one Arm64 copy loop with both sides aligned, its shift and its padding mask one table lookup.
#if NET8_0_OR_GREATER && !NINO_BENCH_LEGACY
using System; using System.Runtime.CompilerServices; using System.Runtime.InteropServices; using System.Runtime.Intrinsics; using System.Runtime.Intrinsics.Arm;
using BenchmarkDotNet.Attributes;
using V = System.Runtime.Intrinsics.Vector128<byte>;

namespace Nino.Benchmark;

[NinoJob]
public unsafe class JoinProbe
{
    [Params(256, 512, 1000, 2000, 8000, 32000)]
    public int Bytes = 1000;

    private static readonly byte* S = (byte*)NativeMemory.AlignedAlloc(1 << 17, 4096);
    private static readonly byte* D = (byte*)NativeMemory.AlignedAlloc(1 << 17, 4096) + 2560;
    private static readonly byte* M = Mask();

    private static byte* Mask()
    {
        new Random(1).NextBytes(new Span<byte>(S, 1 << 17));
        byte* m = (byte*)NativeMemory.AlignedAlloc(256, 64);
        for (int i = 0; i < 256; i++) m[i] = (byte)((i & 7) == 5 ? 0 : 255);
        return m;
    }

    // Eight placements: the source as an array's data lies, the destination behind a length.
    [Benchmark(Baseline = true, OperationsPerInvoke = 8)] public int NinoMaskLoads() { for (int i = 0; i < 8; i++) K.MaskLoads(D + At(i), S + From(i), Bytes, M); return 0; }
    [Benchmark(OperationsPerInvoke = 8)] public int NinoMaskStores() { for (int i = 0; i < 8; i++) K.MaskStores(D + At(i), S + From(i), Bytes, M); return 0; }
    [Benchmark(OperationsPerInvoke = 8)] public int NinoMaskJoin() { for (int i = 0; i < 8; i++) K.MaskJoin(D + At(i), S + From(i), Bytes, M); return 0; }
    [Benchmark(OperationsPerInvoke = 8)] public int NinoMaskJoinTwo() { for (int i = 0; i < 8; i++) K.MaskJoin2(D + At(i), S + From(i), Bytes, M); return 0; }
    [Benchmark(OperationsPerInvoke = 8)] public int NinoPlainLoads() { for (int i = 0; i < 8; i++) K.PlainLoads(D + At(i), S + From(i), Bytes); return 0; }
    [Benchmark(OperationsPerInvoke = 8)] public int NinoPlainStores() { for (int i = 0; i < 8; i++) K.PlainStores(D + At(i), S + From(i), Bytes); return 0; }
    [Benchmark(OperationsPerInvoke = 8)] public int NinoPlainMemmove() { for (int i = 0; i < 8; i++) Buffer.MemoryCopy(S + From(i), D + At(i), Bytes, Bytes); return 0; }

    private static int At(int i) => 4 + (i & 1) * 8 + (i >> 1) * 16;
    private static int From(int i) => (i >> 1 & 1) * 8 + (i >> 2) * 32;

    private static class K
    {
  const MethodImplOptions O = MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization;
  [MethodImpl(MethodImplOptions.AggressiveInlining)] static void Round4(byte* d, byte* s, V a, V b, V c, V e) {
    var x = Vector128.Load(s) & a; var y = Vector128.Load(s + 16) & b; x.Store(d); y.Store(d + 16);
    var z = Vector128.Load(s + 32) & c; var w = Vector128.Load(s + 48) & e; z.Store(d + 32); w.Store(d + 48); }

  // today: the first vector as it lies, then one side aligned, the last round overlapping
  [MethodImpl(MethodImplOptions.AggressiveInlining)] static void And(byte* d, byte* s, nint n, byte* m, bool stores) {
    (Vector128.Load(s) & Vector128.Load(m)).Store(d);
    nint i = 16 - (nint)((nuint)(stores ? d : s) & 15);
    V a = Vector128.Load(m + i), b = Vector128.Load(m + i + 16), c = Vector128.Load(m + i + 32), e = Vector128.Load(m + i + 48);
    byte* f = s + i, t = d + i, stop = s + n - 64;
    do { Round4(t, f, a, b, c, e); f += 64; t += 64; } while (f < stop);
    Round4(d + n - 64, stop, Vector128.Load(m), Vector128.Load(m + 16), Vector128.Load(m + 32), Vector128.Load(m + 48));
  }
  [MethodImpl(O)] public static void MaskLoads(byte* d, byte* s, nint n, byte* m) => And(d, s, n, m, false);
  [MethodImpl(O)] public static void MaskStores(byte* d, byte* s, nint n, byte* m) => And(d, s, n, m, true);

  // both sides aligned: one lookup in two neighbouring source vectors shifts and clears
  [MethodImpl(O)] public static void MaskJoin(byte* d, byte* s, nint n, byte* m) {
    (Vector128.Load(s) & Vector128.Load(m)).Store(d);
    nint i = 16 - (nint)((nuint)d & 15);
    byte* f = s + i, t = d + i; nint shift = (nint)((nuint)f & 15); f -= shift;
    var at = Vector128<byte>.Indices + Vector128.Create((byte)shift);
    V a = at | ~Vector128.Load(m + i), b = at | ~Vector128.Load(m + i + 16), c = at | ~Vector128.Load(m + i + 32), e = at | ~Vector128.Load(m + i + 48);
    byte* stop = s + n - 80 - 15; V p = Vector128.LoadAligned(f);
    while (f < stop) {
      V x = Vector128.LoadAligned(f + 16), y = Vector128.LoadAligned(f + 32), z = Vector128.LoadAligned(f + 48), w = Vector128.LoadAligned(f + 64);
      V r0 = AdvSimd.Arm64.VectorTableLookup((p, x), a), r1 = AdvSimd.Arm64.VectorTableLookup((x, y), b);
      r0.StoreAligned(t); r1.StoreAligned(t + 16);
      V r2 = AdvSimd.Arm64.VectorTableLookup((y, z), c), r3 = AdvSimd.Arm64.VectorTableLookup((z, w), e);
      r2.StoreAligned(t + 32); r3.StoreAligned(t + 48);
      p = w; f += 64; t += 64;
    }
    V M0 = Vector128.Load(m), M1 = Vector128.Load(m + 16), M2 = Vector128.Load(m + 32), M3 = Vector128.Load(m + 48);
    if (t < d + n - 64) Round4(d + n - 128, s + n - 128, M0, M1, M2, M3);
    Round4(d + n - 64, s + n - 64, M0, M1, M2, M3);
  }
  // the same, the carried vector loaded again instead of moved (no register copy, one more load)
  [MethodImpl(O)] public static void MaskJoin5(byte* d, byte* s, nint n, byte* m) {
    (Vector128.Load(s) & Vector128.Load(m)).Store(d);
    nint i = 16 - (nint)((nuint)d & 15);
    byte* f = s + i, t = d + i; nint shift = (nint)((nuint)f & 15); f -= shift;
    var at = Vector128<byte>.Indices + Vector128.Create((byte)shift);
    V a = at | ~Vector128.Load(m + i), b = at | ~Vector128.Load(m + i + 16), c = at | ~Vector128.Load(m + i + 32), e = at | ~Vector128.Load(m + i + 48);
    byte* stop = s + n - 80 - 15;
    while (f < stop) {
      V p = Vector128.LoadAligned(f), x = Vector128.LoadAligned(f + 16), y = Vector128.LoadAligned(f + 32), z = Vector128.LoadAligned(f + 48), w = Vector128.LoadAligned(f + 64);
      V r0 = AdvSimd.Arm64.VectorTableLookup((p, x), a), r1 = AdvSimd.Arm64.VectorTableLookup((x, y), b);
      r0.StoreAligned(t); r1.StoreAligned(t + 16);
      V r2 = AdvSimd.Arm64.VectorTableLookup((y, z), c), r3 = AdvSimd.Arm64.VectorTableLookup((z, w), e);
      r2.StoreAligned(t + 32); r3.StoreAligned(t + 48);
      f += 64; t += 64;
    }
    V M0 = Vector128.Load(m), M1 = Vector128.Load(m + 16), M2 = Vector128.Load(m + 32), M3 = Vector128.Load(m + 48);
    if (t < d + n - 64) Round4(d + n - 128, s + n - 128, M0, M1, M2, M3);
    Round4(d + n - 64, s + n - 64, M0, M1, M2, M3);
  }

  // two steps a turn: the carried vector is moved once in 128 bytes
  [MethodImpl(O)] public static void MaskJoin2(byte* d, byte* s, nint n, byte* m) {
    (Vector128.Load(s) & Vector128.Load(m)).Store(d);
    nint i = 16 - (nint)((nuint)d & 15);
    byte* f = s + i, t = d + i; nint shift = (nint)((nuint)f & 15); f -= shift;
    var at = Vector128<byte>.Indices + Vector128.Create((byte)shift);
    V a = at | ~Vector128.Load(m + i), b = at | ~Vector128.Load(m + i + 16), c = at | ~Vector128.Load(m + i + 32), e = at | ~Vector128.Load(m + i + 48);
    byte* stop = s + n - 80 - 15, stop2 = stop - 64; V p = Vector128.LoadAligned(f);
    while (f < stop2) {
      V x = Vector128.LoadAligned(f + 16), y = Vector128.LoadAligned(f + 32), z = Vector128.LoadAligned(f + 48), w = Vector128.LoadAligned(f + 64);
      V r0 = AdvSimd.Arm64.VectorTableLookup((p, x), a), r1 = AdvSimd.Arm64.VectorTableLookup((x, y), b);
      r0.StoreAligned(t); r1.StoreAligned(t + 16);
      V r2 = AdvSimd.Arm64.VectorTableLookup((y, z), c), r3 = AdvSimd.Arm64.VectorTableLookup((z, w), e);
      r2.StoreAligned(t + 32); r3.StoreAligned(t + 48);
      V x2 = Vector128.LoadAligned(f + 80), y2 = Vector128.LoadAligned(f + 96), z2 = Vector128.LoadAligned(f + 112), w2 = Vector128.LoadAligned(f + 128);
      V q0 = AdvSimd.Arm64.VectorTableLookup((w, x2), a), q1 = AdvSimd.Arm64.VectorTableLookup((x2, y2), b);
      q0.StoreAligned(t + 64); q1.StoreAligned(t + 80);
      V q2 = AdvSimd.Arm64.VectorTableLookup((y2, z2), c), q3 = AdvSimd.Arm64.VectorTableLookup((z2, w2), e);
      q2.StoreAligned(t + 96); q3.StoreAligned(t + 112);
      p = w2; f += 128; t += 128;
    }
    V M0 = Vector128.Load(m), M1 = Vector128.Load(m + 16), M2 = Vector128.Load(m + 32), M3 = Vector128.Load(m + 48);
    if (t < d + n - 128) Round4(d + n - 192, s + n - 192, M0, M1, M2, M3);
    if (t < d + n - 64) Round4(d + n - 128, s + n - 128, M0, M1, M2, M3);
    Round4(d + n - 64, s + n - 64, M0, M1, M2, M3);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)] static void Round(byte* d, byte* s) {
    V x = Vector128.Load(s), y = Vector128.Load(s + 16), z = Vector128.Load(s + 32), w = Vector128.Load(s + 48);
    x.Store(d); y.Store(d + 16); z.Store(d + 32); w.Store(d + 48); }
  [MethodImpl(MethodImplOptions.AggressiveInlining)] static void Plain(byte* d, byte* s, nint n, bool stores) {
    Vector128.Load(s).Store(d); nint i = 16 - (nint)((nuint)(stores ? d : s) & 15);
    byte* f = s + i, t = d + i, stop = s + n - 64;
    do { Round(t, f); f += 64; t += 64; } while (f < stop);
    Round(d + n - 64, stop); }
  [MethodImpl(O)] public static void PlainLoads(byte* d, byte* s, nint n) => Plain(d, s, n, false);
  [MethodImpl(O)] public static void PlainStores(byte* d, byte* s, nint n) => Plain(d, s, n, true);
    }
}
#endif
