using System;
using System.Runtime.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    public static partial class NinoDispatch
    {
        // Values without keys, all in use: an array's, a list's.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsRow(scoped in NinoRun run) => (run.Key | (run.InUse ^ NinoRun.AllInUse)) == 0;

        /// <summary>
        /// Writes a base's values in <paramref name="run"/>, each after its key where the run has keys. Compared
        /// before: the bodies a value opens with the inline depth (<see cref="NinoObject.IsDeep(ref Writer, int)"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TCases>(TCases cases, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            if (!IsRow(in run))
                WriteEntries(cases, run, ref writer);
            else if (run.Count != 0)
                WriteRow(cases, ref run.First, run.Count, counted: false, run.Stride, ref writer);
        }

        /// <summary>
        /// Writes <paramref name="count"/> values (at least one), one every <paramref name="stride"/> bytes, after that
        /// count where <paramref name="counted"/>. In registers: a <see cref="NinoRun"/> copied right after its fields
        /// were stored made a run of three values take twice as long.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRow<TCases>(TCases cases, scoped ref byte first, int count, bool counted, nint stride,
            ref Writer writer) where TCases : struct, INinoWriteCases
        {
            var item = new Values<TCases>(cases);
            if (stride == IntPtr.Size && cases.IsSmall)
                NinoItemRuns.WriteInline(default(NinoItemRuns.Packed<nint>), item, ref first, count, counted, ref writer);
            else if (stride == IntPtr.Size)
                NinoItemRuns.Write(default(NinoItemRuns.Packed<nint>), item, ref first, count, counted, ref writer);
            else
                NinoItemRuns.Write(new NinoItemRuns.Spaced(stride), item, ref first, count, counted, ref writer);
        }

        /// <summary>Writes one value, not null. Compared before, as for <see cref="WriteNodes"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteOne<TCases>(TCases cases, object value, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            writer.Ensure(cases.WriteSpace);
            var cursor = new NinoWriteCursor(ref writer);
            cursor.Advance(cases.Write(value, ref cursor, 0, ref writer));
            cursor.Back(ref writer);
        }

        /// <summary>The largest of <paramref name="spaces"/>: <see cref="INinoWriteCases.WriteSpace"/> of a base, which
        /// it computes once. In its loop the sums of all its cases came first in what the JIT inlines there.</summary>
        public static int MaxSpace(params int[] spaces)
        {
            int most = sizeof(int);
            foreach (int space in spaces)
                most = Math.Max(most, space);
            return most;
        }

        // The entries of a set or a dictionary.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteEntries<TCases>(TCases cases, in NinoRun run, ref Writer writer)
            where TCases : struct, INinoWriteCases
        {
            switch (NinoRun.KeySize(run.Key))
            {
                case 0:
                    NinoItemRuns.Write(in run, new Values<TCases>(cases), ref writer);
                    break;
                case sizeof(int):
                    NinoItemRuns.Write(in run, new WordKeyed<int, TCases>(cases, run.Key), ref writer);
                    break;
                case sizeof(long):
                    NinoItemRuns.Write(in run, new WordKeyed<long, TCases>(cases, run.Key), ref writer);
                    break;
                default:
                    NinoItemRuns.Write(in run, new EncodedKeyed<TCases>(cases, run.Key), ref writer);
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int WriteNull(ref NinoWriteCursor cursor, int at)
        {
            NinoUnsafe.Write(ref cursor.At(at), NinoWire.NullTypeId);
            return at + sizeof(int);
        }

        // A base's value: alone, or behind its key in the entries below. No method between its loop and the cases: where
        // nothing is optimized, each is a frame for every level of a tree.
        private readonly struct Values<TCases> : INinoWriteItem where TCases : struct, INinoWriteCases
        {
            private readonly TCases _cases;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Values(TCases cases) => _cases = cases;

            public NinoLeaves Leaves => NinoLeaves.Write;

            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _cases.WriteSpace;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
                ref Writer writer)
            {
                object value = NinoRun.Value<object>(ref item);
                return value == null
                    ? WriteNull(ref cursor, at)
                    : _cases.Write(value, ref cursor, at, ref writer);
            }
        }

        // A dictionary's entry with a key of four or eight raw bytes, in one room with its value's case.
        private readonly struct WordKeyed<TKey, TCases> : INinoWriteItem
            where TKey : struct
            where TCases : struct, INinoWriteCases
        {
            private readonly TCases _cases;
            private readonly nint _offset;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public WordKeyed(TCases cases, int key)
            {
                _cases = cases;
                _offset = key >> 8;
            }

            public NinoLeaves Leaves => NinoLeaves.Write;

            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Unsafe.SizeOf<TKey>() + _cases.WriteSpace;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
                ref Writer writer)
            {
                Unsafe.WriteUnaligned(ref cursor.At(at), Unsafe.ReadUnaligned<TKey>(ref Unsafe.Add(ref item, _offset)));
                return new Values<TCases>(_cases).UnsafeWrite(ref item, ref cursor, at + Unsafe.SizeOf<TKey>(), 0, 0, ref writer);
            }
        }

        // An entry with any other key.
        private readonly struct EncodedKeyed<TCases> : INinoWriteItem where TCases : struct, INinoWriteCases
        {
            private readonly TCases _cases;
            private readonly int _key;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public EncodedKeyed(TCases cases, int key)
            {
                _cases = cases;
                _key = key;
            }

            public NinoLeaves Leaves => NinoLeaves.Write;

            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _cases.WriteSpace;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int UnsafeWrite(ref byte item, ref NinoWriteCursor cursor, int at, int space, int open,
                ref Writer writer)
            {
                WriteKey(ref item, _key, ref cursor.At(at), cursor.Available - at, space, ref writer);
                cursor.Take(ref writer);
                return new Values<TCases>(_cases).UnsafeWrite(ref item, ref cursor, 0, 0, 0, ref writer);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteKey(ref byte entry, int key, ref byte cursor, int available, int space,
            ref Writer writer)
        {
            writer.UnsafeSetCursor(ref cursor, available);
            NinoRun.WriteKey(ref entry, key, ref writer);
            writer.Ensure(space);
        }

        /// <summary>A case: a value, exactly a <typeparamref name="TSub"/>, whose body has a fixed size.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteRaw<TSub, TFormatter>(object value, int id, ref NinoWriteCursor cursor, int at)
            where TSub : class
            where TFormatter : struct, INinoRawBodyFormatter<TSub>
        {
            ref byte block = ref cursor.At(at);
            NinoUnsafe.Write(ref block, id);
            default(TFormatter).WriteRawBody(Unsafe.As<TSub>(value), ref block, sizeof(int));
            return at + sizeof(int) + default(TFormatter).BodySize;
        }

        /// <summary>A case: a value, exactly a <typeparamref name="TSub"/>, whose body its formatter writes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteBody<TSub, TFormatter>(object value, int id, ref NinoWriteCursor cursor, int at,
            ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            NinoUnsafe.Write(ref cursor.At(at), id);
            cursor.Advance(at + sizeof(int));
            cursor.Back(ref writer);
            NinoObject.WriteShallowBody<TSub, TFormatter>(value, ref writer);
            cursor.Take(ref writer);
            return 0;
        }

        /// <summary>
        /// A case whose window (a generated <c>__WriteWindow</c>) is longer than the room left: the type id and the
        /// body through the writer. Returns the -1 <see cref="NinoWriteCursor.Pass"/> takes for it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int WriteOutOfRoom<TSub, TFormatter>(object value, int id, ref byte cursor, int available,
            ref Writer writer)
            where TSub : class
            where TFormatter : struct, INinoBodyFormatter<TSub>
        {
            writer.UnsafeSetCursor(ref cursor, available);
            writer.UnsafeWrite(id);
            NinoObject.WriteShallowBody<TSub, TFormatter>(value, ref writer);
            return -1;
        }

        /// <summary>A case: a value of a subtype the generated cases do not know, through the registry of
        /// <typeparamref name="TBase"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteOther<TBase>(object value, ref NinoWriteCursor cursor, int at, ref Writer writer)
            where TBase : class
        {
            WriteOther<TBase>(value, ref cursor.At(at), cursor.Available - at, ref writer);
            cursor.Take(ref writer);
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteOther<TBase>(object value, ref byte cursor, int available, ref Writer writer)
            where TBase : class
        {
            writer.UnsafeSetCursor(ref cursor, available);
            NinoSubtypes<TBase>.Serialize(Unsafe.As<TBase>(value), ref writer);
        }

        // Below the depth its bodies are written in place at, each value is the registry's: its formatter defers the
        // body.
        private readonly struct DeepCases<TCases> : INinoWriteCases where TCases : struct, INinoWriteCases
        {
            private readonly TCases _cases;

            public DeepCases(TCases cases) => _cases = cases;

            public int WriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => sizeof(int);
            }

            public bool IsSmall => false;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Write(object value, ref NinoWriteCursor cursor, int at, ref Writer writer) =>
                WriteOther(value, ref cursor, at, ref writer);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteOther(object value, ref NinoWriteCursor cursor, int at, ref Writer writer) =>
                _cases.WriteOther(value, ref cursor, at, ref writer);
        }

        private readonly struct EncodedKey { }

        /// <summary>
        /// Writes the values of a collection of nodes, each after its key, and returns how many there were. The walk
        /// ends itself and finds each key, so nodes are not a run. <paramref name="depth"/> as in
        /// <see cref="NinoObject.IsDeep(ref Writer, int)"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int WriteNodes<TCases, TWalk>(TCases cases, TWalk walk, int count, int key, int depth,
            ref Writer writer)
            where TCases : struct, INinoWriteCases
            where TWalk : struct, INinoNodeWalk
        {
            if (NinoObject.IsDeep(ref writer, depth))
                return WriteNodes<DeepCases<TCases>, TWalk, EncodedKey>(new(cases), walk, count, key, ref writer);

            return NinoRun.KeySize(key) switch
            {
                0 => WriteNodes<TCases, TWalk, NoKeys>(cases, walk, count, key, ref writer),
                sizeof(int) => WriteNodes<TCases, TWalk, int>(cases, walk, count, key, ref writer),
                sizeof(long) => WriteNodes<TCases, TWalk, long>(cases, walk, count, key, ref writer),
                _ => WriteNodes<TCases, TWalk, EncodedKey>(cases, walk, count, key, ref writer)
            };
        }

        // The compiled method itself, one for each kind of key, as NinoItemRuns.WriteItems.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int WriteNodes<TCases, TWalk, TKey>(TCases cases, TWalk walk, int count, int key,
            ref Writer writer)
            where TCases : struct, INinoWriteCases
            where TWalk : struct, INinoNodeWalk
            where TKey : struct
        {
            int limit = count < 0 ? int.MaxValue : count;
            int left = limit;
            nint keyOffset = key >> 8;
            int space = sizeof(long) + cases.WriteSpace;
            var cursor = new NinoWriteCursor(ref writer);
            for (; left != 0; left--)
            {
                ref byte slot = ref walk.TakeValue();
                if (Unsafe.IsNullRef(ref slot))
                    break;

                cursor.Room(space, ref writer);
                int at = 0;
                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (key != NinoRun.NoKey)
                    {
                        WriteKey(ref walk.Key(ref slot, keyOffset), NinoRun.KeySize(key), ref cursor.At(0),
                            cursor.Available, space, ref writer);
                        cursor.Take(ref writer);
                    }
                }
                else if (typeof(TKey) != typeof(NoKeys))
                {
                    Unsafe.WriteUnaligned(ref cursor.At(0),
                        Unsafe.ReadUnaligned<TKey>(ref walk.Key(ref slot, keyOffset)));
                    at = Unsafe.SizeOf<TKey>();
                }

                cursor.Advance(new Values<TCases>(cases).UnsafeWrite(ref slot, ref cursor, at, 0, 0, ref writer));
            }

            cursor.Back(ref writer);
            if (count >= 0 ? left != 0 || !Unsafe.IsNullRef(ref walk.TakeValue())
                : left == 0 && !Unsafe.IsNullRef(ref walk.TakeValue()))
                NinoThrow.ModifiedDuringWrite();
            return limit - left;
        }
    }
}
