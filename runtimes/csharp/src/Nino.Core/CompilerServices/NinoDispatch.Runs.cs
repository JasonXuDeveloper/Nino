using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    public static partial class NinoDispatch
    {
        /// <summary>Writes a shallow run, optionally testing entries and outlining the unknown-subtype lookup.</summary>
        // The generated call supplies constants, keeping the key and in-use test out of the dense loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries, bool outlineUnknown = false)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases, EncodedKey>(default, run, ref writer, entries, outlineUnknown);

        private readonly struct EncodedKey { }

        /// <summary>Writes an entry run whose exact subtype bodies each have a fixed wire width.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRawBodyEntries<TBase, TCases>(NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (run.InUse == NinoRun.AllInUse)
            {
                int keySize = NinoRun.KeySize(run.Key);
                if (keySize == sizeof(int))
                {
                    WriteWordKeys<TBase, TCases, int>(run, ref writer);
                    return;
                }

                if (keySize == sizeof(long))
                {
                    WriteWordKeys<TBase, TCases, long>(run, ref writer);
                    return;
                }
            }

            WriteRun<TBase, TCases, EncodedKey>(default, run, ref writer, entries: true, outlineUnknown: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteWordKeys<TBase, TCases, TKey>(NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct =>
            WriteRun<TBase, TCases, TKey>(default, run, ref writer, entries: true, outlineUnknown: true);

        /// <summary>Writes a dense run whose cases each write a non-raw body through the writer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteBodies<TBase, TCases>(scoped ref byte first, int count, nint stride, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (count >= NinoPrefetch.LongRun &&
                NinoPrefetch.TryWriteCases<TBase, TCases>(NinoRun.Unscoped(new NinoRun(ref first, count, (int)stride, NinoRun.NoKey,
                    NinoRun.AllInUse)), ref writer, bodies: true))
                return;
            for (; count > 0; count--, first = ref Unsafe.Add(ref first, stride))
            {
                var value = NinoRun.Value<TBase>(ref first);
                if (value == null)
                    writer.UnsafeWrite(0);
                else if (!default(TCases).TryWriteBody(value, ref writer))
                    NinoWriteCursor.Other(value, ref writer);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRun<TBase, TCases, TKey>(TCases cases, NinoRun run, ref Writer writer, bool entries, bool outlineUnknown)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct
        {
            if (run.Count >= NinoPrefetch.LongRun &&
                NinoPrefetch.TryWriteCases<TBase, TCases>(in run, ref writer))
                return;
            ref byte entry = ref run.First;
            nint stride = run.Stride;
            nint keyOffset = run.Key >> 8;
            var cursor = new NinoWriteCursor(ref writer);
            for (int left = run.Count; left > 0; left--, entry = ref Unsafe.Add(ref entry, stride))
            {
                TBase value;
                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (entries)
                    {
                        if (NinoRun.Skips(ref entry, run.InUse))
                            continue;
                        NinoWriteCursor.Key(ref entry, run.Key, ref cursor, ref writer);
                    }
                    value = NinoRun.Value<TBase>(ref entry);
                }
                else
                {
                    value = NinoRun.Value<TBase>(ref entry);
                    ref byte key = ref Unsafe.Add(ref entry, keyOffset);
#if NET8_0_OR_GREATER
                    if (value != null && cases.TryWriteRawPair<TKey>(value, ref key, ref cursor, ref writer))
                        continue;
#endif

                    WriteWord<TKey>(ref key, ref cursor, ref writer);
                }

                WriteCase<TBase, TCases>(value,
#if NET8_0_OR_GREATER
                    typeof(TKey) != typeof(EncodedKey) && cases.HasRawPair,
#else
                    false,
#endif
                    ref cursor, ref writer, outlineUnknown);
            }

            cursor.Back(ref writer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteCase<TBase, TCases>(TBase value, bool registryOnly, ref NinoWriteCursor cursor,
            ref Writer writer, bool outlineUnknown)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (value == null)
                NinoWriteCursor.Null(ref cursor, ref writer);
            else if (registryOnly || !default(TCases).TryWrite(value, ref cursor, ref writer))
                NinoWriteCursor.Other(value, ref cursor, ref writer, outlineUnknown);
        }

        private readonly struct NoWalkKey { }
        private readonly struct ShallowNodes { }
        private readonly struct DeepNodes { }

        /// <summary>Feeds a node's value directly into the generated subtype cases.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteNodes<TBase, TCases, TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk
        {
            if (NinoObject.IsDeep(ref writer))
                return WriteDeepNodes<TBase, TCases, TWalk>(walk, count, key, ref writer);

            return NinoRun.KeySize(key) switch
            {
                0 => WriteNodes<TBase, TCases, TWalk, NoWalkKey, ShallowNodes>(walk, count, key, ref writer),
                4 => WriteWordNodes<TBase, TCases, TWalk, int>(walk, count, key, ref writer),
                8 => WriteWordNodes<TBase, TCases, TWalk, long>(walk, count, key, ref writer),
                _ => WriteWordNodes<TBase, TCases, TWalk, EncodedKey>(walk, count, key, ref writer)
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteWordNodes<TBase, TCases, TWalk, TKey>(TWalk walk, int count, int key, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk
            where TKey : struct =>
            WriteNodes<TBase, TCases, TWalk, TKey, ShallowNodes>(walk, count, key, ref writer);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteNodes<TBase, TCases, TWalk, TKey, TDepth>(TWalk walk, int count, int key,
            ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk
            where TKey : struct
            where TDepth : struct
        {
            int limit = count < 0 ? int.MaxValue : count;
            int left = limit;
            nint keyOffset = key >> 8;
            var cursor = new NinoWriteCursor(ref writer);
            for (; left != 0; left--)
            {
                ref byte slot = ref walk.TakeValue();
                if (Unsafe.IsNullRef(ref slot))
                    break;

                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (key != NinoRun.NoKey)
                        NinoWriteCursor.Key(ref walk.Key(ref slot, keyOffset), NinoRun.KeySize(key), ref cursor, ref writer);
                }
                else if (typeof(TKey) != typeof(NoWalkKey))
                {
                    WriteWord<TKey>(ref walk.Key(ref slot, keyOffset), ref cursor, ref writer);
                }

                TBase value = NinoRun.Value<TBase>(ref slot);
                WriteCase<TBase, TCases>(value, typeof(TDepth) == typeof(DeepNodes), ref cursor, ref writer, true);
            }
            cursor.Back(ref writer);
            if (count >= 0 ? left != 0 || !Unsafe.IsNullRef(ref walk.TakeValue())
                : left == 0 && !Unsafe.IsNullRef(ref walk.TakeValue()))
                NinoThrow.ModifiedDuringWrite();
            return limit - left;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteWord<TKey>(ref byte key, ref NinoWriteCursor cursor, ref Writer writer) where TKey : struct
        {
            int size = Unsafe.SizeOf<TKey>();
            Unsafe.WriteUnaligned(ref cursor.Room(size, ref writer), Unsafe.ReadUnaligned<TKey>(ref key));
            cursor.Advance(size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteDeepNodes<TBase, TCases, TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TWalk : struct, INinoNodeWalk =>
            WriteNodes<TBase, TCases, TWalk, EncodedKey, DeepNodes>(walk, count, key, ref writer);
    }
}
