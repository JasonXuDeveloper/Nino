using System;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    public static partial class NinoDispatch
    {
        /// <summary>
        /// Writes <paramref name="count"/> values, one every <paramref name="stride"/> bytes from
        /// <paramref name="first"/>, all in use and without keys, in the base's one method for it. Its caller passes these
        /// in registers where a <see cref="NinoRun"/> is copied right after its fields were stored, which made a run of
        /// three values take twice as long.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRow<TCases>(scoped ref byte first, int count, nint stride, ref Writer writer)
            where TCases : struct, INinoWriteCases =>
            WriteEntries<TCases, NoKeys>(ref first, count, stride, NinoRun.NoKey, NinoRun.AllInUse, ref writer);

        /// <summary>
        /// As <see cref="WriteRow{TCases}"/>, inside the collection's write: the loop of a small hierarchy, whose short
        /// runs would pay for the call.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRowInline<TCases>(scoped ref byte first, int count, nint stride, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            var cursor = new NinoWriteCursor(ref writer);
            for (; count > 0; count--, first = ref Unsafe.Add(ref first, stride))
            {
                object value = NinoRun.Value<object>(ref first);
                if (value == null || !default(TCases).TryWrite(value, ref cursor, ref writer))
                    WriteOther<TCases>(value, ref cursor, ref writer);
            }
            cursor.Back(ref writer);
        }

        /// <summary>Writes a dense run whose cases each write a non-raw body through the writer.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteBodies<TCases>(scoped ref byte first, int count, nint stride, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            for (; count > 0; count--, first = ref Unsafe.Add(ref first, stride))
            {
                object value = NinoRun.Value<object>(ref first);
                if (value == null)
                    writer.UnsafeWrite(0);
                else if (!default(TCases).TryWriteBody(value, ref writer))
                    default(TCases).WriteOther(value, ref writer);
            }
        }

        private readonly struct EncodedKey { }

        /// <summary>Writes the entries in use of a set's or a dictionary's run, each value after its key.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteEntries<TCases>(NinoRun run, ref Writer writer) where TCases : struct, INinoWriteCases
        {
            int keySize = run.InUse == NinoRun.AllInUse ? NinoRun.KeySize(run.Key) : 0;
            if (keySize == sizeof(int))
                WriteEntries<TCases, int>(ref run.First, run.Count, run.Stride, run.Key, run.InUse, ref writer);
            else if (keySize == sizeof(long))
                WriteEntries<TCases, long>(ref run.First, run.Count, run.Stride, run.Key, run.InUse, ref writer);
            else
                WriteEntries<TCases, EncodedKey>(ref run.First, run.Count, run.Stride, run.Key, run.InUse, ref writer);
        }

        // Each kind of key has a method, and so a profile, of its own: inlined beside the calls for the others, the loop
        // of a set with free entries was cold code after a dictionary with int keys had made this path hot (850 values
        // of 8 subtypes: 5,500 to 12,100 cycles, Apple M4).
        // The loop calls the generated cases itself: over its budget the JIT inlines only what the compiled method
        // calls, and the budget follows that method's size. Behind a method that only called this loop, a chain of 32
        // types (16 on .NET 8) stayed a call for each element, with the cursor in memory.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEntries<TCases, TKey>(scoped ref byte entry, int left, nint stride, int key, int inUse,
            ref Writer writer)
            where TCases : struct, INinoWriteCases
            where TKey : struct
        {
            nint keyOffset = key >> 8;
            var cursor = new NinoWriteCursor(ref writer);
            for (; left > 0; left--, entry = ref Unsafe.Add(ref entry, stride))
            {
                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (NinoRun.Skips(ref entry, inUse))
                        continue;
                    NinoWriteCursor.Key(ref entry, key, ref cursor, ref writer);
                }
                else if (typeof(TKey) != typeof(NoKeys))
                {
                    WriteWord<TKey>(ref Unsafe.Add(ref entry, keyOffset), ref cursor, ref writer);
                }

                object value = NinoRun.Value<object>(ref entry);
                if (value == null || !default(TCases).TryWrite(value, ref cursor, ref writer))
                    WriteOther<TCases>(value, ref cursor, ref writer);
            }

            cursor.Back(ref writer);
        }

        // What the cases leave: null, and a value of a subtype they do not know.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteOther<TCases>(object value, ref NinoWriteCursor cursor, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            if (value == null)
            {
                NinoWriteCursor.Null(ref cursor, ref writer);
                return;
            }

            cursor.Back(ref writer);
            default(TCases).WriteOther(value, ref writer);
            cursor.Take(ref writer);
        }

        /// <summary>Writes a value of a subtype the generated cases do not know, through the registry of
        /// <typeparamref name="TBase"/>.</summary>
        public static void WriteOther<TBase>(object value, ref Writer writer) where TBase : class =>
            NinoSubtypes<TBase>.SerializeDeep(Unsafe.As<TBase>(value), ref writer);

        private readonly struct ShallowNodes { }
        private readonly struct DeepNodes { }

        /// <summary>Feeds a node's value directly into the generated subtype cases.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteNodes<TCases, TWalk>(TWalk walk, int count, int key, ref Writer writer)
            where TCases : struct, INinoWriteCases
            where TWalk : struct, INinoNodeWalk
        {
            if (NinoObject.IsDeep(ref writer))
                return WriteNodes<TCases, TWalk, EncodedKey, DeepNodes>(walk, count, key, ref writer);

            return NinoRun.KeySize(key) switch
            {
                0 => WriteNodes<TCases, TWalk, NoKeys, ShallowNodes>(walk, count, key, ref writer),
                4 => WriteNodes<TCases, TWalk, int, ShallowNodes>(walk, count, key, ref writer),
                8 => WriteNodes<TCases, TWalk, long, ShallowNodes>(walk, count, key, ref writer),
                _ => WriteNodes<TCases, TWalk, EncodedKey, ShallowNodes>(walk, count, key, ref writer)
            };
        }

        // A method for each kind of key, as WriteEntries.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteNodes<TCases, TWalk, TKey, TDepth>(TWalk walk, int count, int key, ref Writer writer)
            where TCases : struct, INinoWriteCases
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
                else if (typeof(TKey) != typeof(NoKeys))
                {
                    WriteWord<TKey>(ref walk.Key(ref slot, keyOffset), ref cursor, ref writer);
                }

                object value = NinoRun.Value<object>(ref slot);
                if (typeof(TDepth) == typeof(DeepNodes) || value == null ||
                    !default(TCases).TryWrite(value, ref cursor, ref writer))
                    WriteOther<TCases>(value, ref cursor, ref writer);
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
    }
}
