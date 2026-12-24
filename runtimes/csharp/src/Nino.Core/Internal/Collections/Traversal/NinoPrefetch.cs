using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Nino.Core.Internal
{
    /// <summary>
    /// Long, scattered runs warm their objects two chunks ahead and their reference members one chunk ahead.
    /// The caller still owns the collection header, depth, writer and reader. No pointer survives a GC.
    /// </summary>
    internal static class NinoPrefetch
    {
        /// <summary>The elements of a run, one call of <see cref="Ahead"/> each.</summary>
        public const int Run = 16;

        /// <summary>
        /// The fewest elements a collection prefetches: those that fit in a quarter of the smallest L2, which a
        /// collection likely has in the cache whatever the machine.
        /// </summary>
        private const int MinElements = 1024;

        /// <summary>
        /// The share of the last-level cache a collection's elements may take without prefetching: a quarter. Objects
        /// scattered over a set that fits the cache still miss it (and the TLB), as other data competes for it.
        /// </summary>
        private const int CacheShare = 4;

        /// <summary>
        /// The largest distance between consecutive objects of the sample <see cref="Scattered"/> takes for objects in
        /// allocation order, which the hardware prefetcher follows.
        /// </summary>
        private const int OrderedStride = 1024;

        /// <summary>The elements <see cref="Scattered"/> samples.</summary>
        private const int Sample = 17;

        /// <summary>
        /// What the loads of <see cref="At"/> on Arm64 add up to, stored once per run so the JIT keeps them. Never read.
        /// </summary>
        public static int Sink;

        // The dispatch table stages 32 candidates at a time. Both paths need a long enough run
        // to amortize sampling. The cache estimate also applies to software prefetch.
        internal const int LongRun = 4096;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Long<TFormatter>(int length) where TFormatter : struct, INinoFormatter =>
            length > NinoKind<TFormatter>.PrefetchThreshold;

        internal static bool Takes<T, TFormatter>(ReadOnlySpan<T> values, bool reverseIsLocal = false)
            where TFormatter : struct, INinoFormatter<T> =>
            Long<TFormatter>(values.Length) && !typeof(T).IsValueType &&
            Scattered(ref Unsafe.As<T, object>(ref MemoryMarshal.GetReference(values)), reverseIsLocal);

        // The run has passed its cache threshold. Gathered buffers may be smaller than
        // the collection, so sample only the filled prefix. Sparse entries stay on the
        // ordinary path, which checks the in-use bit before reading the reference.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool Start<TFormatter>(in NinoRun run, bool read)
            where TFormatter : struct, INinoFormatter =>
            run.Count >= 3 * Run && run.InUse == NinoRun.AllInUse &&
            Scattered(ref run.First, run.Stride, read && NinoKind<TFormatter>.ReverseReadIsLocal);

        internal ref struct Chunks<TFormatter> where TFormatter : struct, INinoFormatter
        {
            private readonly NinoRun run;
            private readonly int memberOffset;
            private int offset;

            public Chunks(in NinoRun run, int memberOffset = 0)
            {
                this.run = run;
                this.memberOffset = memberOffset;
                offset = 0;
            }

            public bool Next(out NinoRun chunk)
            {
                int left = run.Count - offset;
                if (left == 0)
                {
                    chunk = default;
                    return false;
                }

                ref byte first = ref Unsafe.Add(ref run.First, (nint)offset * run.Stride);
                int count = Math.Min(left, Run);
                Ahead<TFormatter>(ref Unsafe.Add(ref first, memberOffset), run.Stride, left);
                chunk = new NinoRun(ref first, count, run.Stride, run.Key, run.InUse);
                offset += count;
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryWrite<T, TFormatter>(scoped in NinoRun run, ref Writer writer, bool flat = false)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (typeof(T).IsValueType || !Start<TFormatter>(in run, read: false))
                return false;

            var chunks = new Chunks<TFormatter>(in run);
            while (chunks.Next(out var chunk))
            {
                if (flat || (!NinoKind<TFormatter>.Runs && NinoKind<TFormatter>.Flat))
                    default(TFormatter).WriteFlat(NinoRun.Unscoped(chunk), ref writer);
                else if (NinoKind<TFormatter>.Runs)
                    default(TFormatter).WriteRun(NinoRun.Unscoped(chunk), ref writer);
                else
                    NinoRuns.WriteLoop<T, TFormatter>(ref chunk.First, chunk.Count, chunk.Stride, chunk.Key, chunk.InUse,
                        ref writer);
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryRead<T, TFormatter>(scoped in NinoRun run, ref Reader reader)
            where TFormatter : struct, INinoFormatter<T>
        {
            if (NinoLimits.Untrusted || typeof(T).IsValueType || !Start<TFormatter>(in run, read: true))
                return false;

            var chunks = new Chunks<TFormatter>(in run);
            while (chunks.Next(out var chunk))
                NinoRuns.ReadClassElements<T, TFormatter>(ref Unsafe.As<byte, T>(ref chunk.First), chunk.Count, ref reader);
            return true;
        }

        // A generated case set has no member accessor. The smallest reference object gives
        // a conservative threshold for dispatch through such a base.
        private readonly struct Dispatch : INinoFormatter
        {
            public int PrefetchBytes => 24;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryWriteCases<TBase, TCases>(scoped in NinoRun run, ref Writer writer,
            NinoDispatch.WriteMap.Table table = default, bool mapped = false, bool bodies = false)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (!Long<Dispatch>(run.Count) || !Start<Dispatch>(in run, read: false))
                return false;

            var chunks = new Chunks<Dispatch>(in run);
            while (chunks.Next(out var chunk))
            {
                if (bodies)
                    NinoDispatch.WriteBodies<TBase, TCases>(ref chunk.First, chunk.Count, chunk.Stride, ref writer);
                else if (mapped)
                    NinoDispatch.WriteMappedRun<TBase, TCases>(table, NinoRun.Unscoped(chunk), ref writer);
#if NET8_0_OR_GREATER
                else if (run.Key != NinoRun.NoKey && default(TCases).HasRawPair)
                    NinoDispatch.WriteRawBodyEntries<TBase, TCases>(NinoRun.Unscoped(chunk), ref writer);
#endif
                else
                    NinoDispatch.WriteRun<TBase, TCases>(NinoRun.Unscoped(chunk), ref writer,
                        entries: run.Key != NinoRun.NoKey, outlineUnknown: true);
            }
            return true;
        }

        // Read only reference slots within the run. A short tail need not supply two more chunks.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Ahead<TFormatter>(ref byte first, int stride, int left)
            where TFormatter : struct, INinoFormatter
        {
            int sum = 0;
            int far = Math.Min(left - 2 * Run, Run);
            for (int i = 0; i < far; i++)
                sum += At(Unsafe.As<byte, object>(ref Unsafe.Add(ref first, (nint)(2 * Run + i) * stride)));
            if (NinoKind<TFormatter>.PrefetchMembers)
            {
                int near = Math.Min(left - Run, Run);
                for (int i = 0; i < near; i++)
                {
                    object value = Unsafe.As<byte, object>(ref Unsafe.Add(ref first, (nint)(Run + i) * stride));
                    if (value != null)
                        sum += default(TFormatter).PrefetchMembers(value);
                }
            }
#if NET8_0_OR_GREATER
            if (!Sse.IsSupported)
#endif
                Sink = sum;
        }

        /// <summary>
        /// Whether the first <see cref="Sample"/> objects at <paramref name="first"/> are not in allocation order. In
        /// allocation order, most consecutive objects follow each other in memory less than
        /// <see cref="OrderedStride"/> bytes apart, which the hardware prefetcher already follows (a prefetch per
        /// element there only adds work: 1,000,000 shapes in allocation order were written 8 % slower on EPYC 9V74
        /// with one); most, not all, as a thread allocates in chunks (8 KB), and the next chunk may lie anywhere: the
        /// first shape of the benchmark's array lay 132 KB after the second. Shuffled, a step that short is
        /// improbable. A null among them (a new array being read) is not prefetched either.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool Scattered(ref object first) => Scattered(ref first, reverseIsLocal: false);

        private static bool Scattered(ref object first, bool reverseIsLocal) =>
            Scattered(ref Unsafe.As<object, byte>(ref first), IntPtr.Size, reverseIsLocal);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Scattered(ref byte first, int stride, bool reverseIsLocal)
        {
            nint previous = Address(Unsafe.As<byte, object>(ref first));
            if (previous == 0)
                return false;
            const int localThreshold = (Sample - 1) / 2;
            int ordered = reverseIsLocal ? localThreshold : 0;
            for (int i = 1; i < Sample; i++)
            {
                nint next = Address(Unsafe.As<byte, object>(ref Unsafe.Add(ref first, (nint)i * stride)));
                if (next == 0)
                    return false;
                nint distance = next - previous;
                if (reverseIsLocal
                        ? unchecked((nuint)(distance + OrderedStride)) <= 2 * OrderedStride
                        : distance > 0 && distance <= OrderedStride)
                {
                    if (!reverseIsLocal)
                        ordered++;
                    else if (--ordered == 0)
                        return false;
                }
                previous = next;
            }

            return reverseIsLocal || ordered < localThreshold;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint Address(object value) => Unsafe.As<object, nint>(ref value);

        /// <summary>
        /// Prefetches <paramref name="value"/>'s object unless it is null: prefetcht0 on x64, which never faults (the GC
        /// moving the object only makes it useless), or on Arm64 a load of its first byte (through the reference, which
        /// the GC updates), returned for <see cref="Sink"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe int At(object value)
        {
            if (value == null)
                return 0;
#if NET8_0_OR_GREATER
            if (Sse.IsSupported)
            {
                Sse.Prefetch0((void*)Address(value));
                return 0;
            }

            if (!AdvSimd.Arm64.IsSupported)
                return 0;
#else
            if (!Supported)
                return 0;
#endif
            return ObjectFields.At<byte>(value, 0);
        }

        /// <summary>
        /// The most elements a collection holds without prefetching. The budget is a quarter of
        /// the last-level cache when a hint or a second stage can hide misses. A demand load
        /// of a small object alone must compete with the body's first load, so wait until the
        /// objects exceed the cache. A zero estimate disables the path.
        /// </summary>
        internal static int Threshold(int bytes, bool members)
        {
            if (!Supported || bytes <= 0)
                return int.MaxValue;

            bool demandLoad =
#if NET8_0_OR_GREATER
                AdvSimd.Arm64.IsSupported;
#else
                true;
#endif
            int share = demandLoad && !members ? 1 : CacheShare;
            return (int)Math.Min(int.MaxValue - 1, Math.Max(MinElements, CacheBytes / share / bytes));
        }

        /// <summary>
        /// Whether a reverse walk of a read into existing objects of <paramref name="bytes"/> each needs no prefetch
        /// (<see cref="NinoKind{TFormatter}.ReverseReadIsLocal"/>): on Arm64, loading ahead of a reverse walk helped
        /// writes but cost reuse reads of small objects.
        /// </summary>
        internal static bool ReverseReadIsLocal(int bytes, bool members) =>
#if NET8_0_OR_GREATER
            AdvSimd.Arm64.IsSupported && !members && bytes is > 0 and <= 32;
#else
            Supported && !members && bytes is > 0 and <= 32;
#endif

#if NET8_0_OR_GREATER
        /// <summary>Whether this runtime can use the x64 hint or a managed Arm64 load.</summary>
        public static bool Supported => Sse.IsSupported || AdvSimd.Arm64.IsSupported;
#else
        // Query the player once. No Burst define or native entry point is required.
        public static readonly bool Supported =
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
            !RuntimeInformation.IsOSPlatform(OSPlatform.Create("BROWSER"));
#endif

        /// <summary>
        /// The bytes of this machine's last-level cache, read once: the largest cache level of the first CPU in /sys
        /// on Linux and Android, GetLogicalProcessorInformationEx on Windows (.NET 8+); <see cref="DefaultCacheBytes"/>
        /// where neither answers. On a CPU of several cache groups (AMD's CCXs) it is one group's.
        /// </summary>
        public static readonly long CacheBytes = LastLevelCache();

        /// <summary>
        /// The cache assumed where none is read: 32 MiB, as large as most desktop and server L3s (an AMD EPYC 7763
        /// CCX), so that a machine whose cache is unknown prefetches only collections that likely miss it.
        /// </summary>
        private const long DefaultCacheBytes = 32L << 20;

        private static long LastLevelCache() => LastLevelCache(SysCache);

        internal static long LastLevelCache(string path)
        {
            long bytes = 0;
            try
            {
#if NET8_0_OR_GREATER
                if (path == SysCache && OperatingSystem.IsWindows())
                    bytes = WindowsCache();
                else
#endif
                if (Directory.Exists(path))
                    bytes = LinuxCache(path);
            }
            catch (Exception)
            {
                // No access, an unexpected format: the default.
            }

            return bytes > 0 ? bytes : DefaultCacheBytes;
        }

        private const string SysCache = "/sys/devices/system/cpu/cpu0/cache";

        /// <summary>The size of the highest level among /sys/devices/system/cpu/cpu0/cache/index*/ ("32768K").</summary>
        private static long LinuxCache(string path)
        {
            int top = 0;
            long bytes = 0;
            foreach (var index in Directory.GetDirectories(path, "index*"))
            {
                string levelFile = Path.Combine(index, "level"), sizeFile = Path.Combine(index, "size");
                if (!File.Exists(levelFile) || !File.Exists(sizeFile) ||
                    !int.TryParse(File.ReadAllText(levelFile).Trim(), out int level) || level < top)
                    continue;
                string size = File.ReadAllText(sizeFile).Trim();
                long scale = 1;
                if (size.EndsWith("K", StringComparison.OrdinalIgnoreCase))
                    scale = 1L << 10;
                else if (size.EndsWith("M", StringComparison.OrdinalIgnoreCase))
                    scale = 1L << 20;
                if (scale != 1)
                    size = size.Substring(0, size.Length - 1);
                if (!long.TryParse(size, out long value) || value <= 0 || value > long.MaxValue / scale)
                    continue;
                if (level > top || value * scale > bytes)
                    bytes = value * scale;
                top = level;
            }

            return bytes;
        }

#if NET8_0_OR_GREATER
        // .NET 8+ only: the netstandard2.1 build runs under IL2CPP too, where a P/Invoke of a library the player does not
        // have can fail its build (WebGL).
        [DllImport("kernel32", SetLastError = true)]
        private static extern unsafe bool GetLogicalProcessorInformationEx(int relationship, byte* buffer,
            ref uint length);

        /// <summary>
        /// The largest cache among the SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX records of RelationCache (2): each
        /// record its relationship and size, then CACHE_RELATIONSHIP (level at 8, size at 12).
        /// </summary>
        private static unsafe long WindowsCache()
        {
            const int relationCache = 2;
            uint length = 0;
            GetLogicalProcessorInformationEx(relationCache, null, ref length);
            if (length == 0 || length > 1 << 20)
                return 0;
            byte[] buffer = new byte[length];
            long bytes = 0;
            int top = 0;
            fixed (byte* start = buffer)
            {
                if (!GetLogicalProcessorInformationEx(relationCache, start, ref length))
                    return 0;
                for (uint at = 0; at + 16 <= length;)
                {
                    uint size = *(uint*)(start + at + 4);
                    if (size < 16 || at + size > length)
                        break;
                    if (*(int*)(start + at) == relationCache)
                    {
                        int level = start[at + 8];
                        long cache = *(uint*)(start + at + 12);
                        if (level > top || level == top && cache > bytes)
                            (top, bytes) = (level, cache);
                    }

                    at += size;
                }
            }

            return bytes;
        }
#endif
    }
}
