using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Nino.Core.CompilerServices
{
    /// <summary>The exact types and type ids a generated run dispatch handles without the registry.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoSubtypeCases<TBase> where TBase : class
    {
        /// <summary>Writes a known exact type at the cursor, or returns false without writing.</summary>
        bool TryWrite(TBase value, ref NinoWriteCursor cursor, ref Writer writer);

        /// <summary>Writes a known exact type through the writer alone, for dense runs of non-raw bodies.</summary>
        bool TryWriteBody(TBase value, ref Writer writer) => false;

        /// <summary>Reads a known type id's body into its slot, or returns false without reading.</summary>
        bool TryRead(int id, ref Reader reader, ref TBase value, bool prefixChecked);
    }

    /// <summary>Run dispatch over a generated base's exact subtype cases.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoDispatch
    {
        /// <summary>Writes a shallow run, testing keys and free entries when <paramref name="entries"/> is true.</summary>
        // The generated call supplies a constant, keeping the key and in-use test out of the dense loop.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases>(run, ref writer, entries, outlineUnknown: false);

        /// <summary>Writes a shallow run with an optional outlined registry lookup for unknown subtypes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries, bool outlineUnknown)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases, EncodedKey>(run, ref writer, entries, throughWriter: false, outlineUnknown);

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

            WriteRun<TBase, TCases, EncodedKey>(run, ref writer, entries: true, throughWriter: false, outlineUnknown: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void WriteWordKeys<TBase, TCases, TKey>(NinoRun run, ref Writer writer)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct =>
            WriteRun<TBase, TCases, TKey>(run, ref writer, entries: true, throughWriter: false, outlineUnknown: true);

        /// <summary>Writes a dense run whose cases each write a non-raw body through the writer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteBodies<TBase, TCases>(NinoRun run, ref Writer target)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases, EncodedKey>(run, ref target, entries: false, throughWriter: true, outlineUnknown: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRun<TBase, TCases, TKey>(NinoRun run, ref Writer writer, bool entries, bool throughWriter,
            bool outlineUnknown)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
            where TKey : struct
        {
            ref byte entry = ref run.First;
            nint stride = run.Stride;
            nint keyOffset = run.Key >> 8;
            NinoWriteCursor cursor = default;
            if (!throughWriter)
                cursor = new NinoWriteCursor(ref writer);
            for (int left = run.Count; left > 0; left--, entry = ref Unsafe.Add(ref entry, stride))
            {
                if (typeof(TKey) == typeof(EncodedKey))
                {
                    if (entries)
                    {
                        if (NinoRun.Skips(ref entry, run.InUse))
                            continue;
                        NinoWriteCursor.Key(ref entry, run.Key, ref cursor, ref writer);
                    }
                }
                else
                {
                    int size = Unsafe.SizeOf<TKey>();
                    ref byte destination = ref cursor.Room(size, ref writer);
                    Unsafe.WriteUnaligned(ref destination,
                        Unsafe.ReadUnaligned<TKey>(ref Unsafe.Add(ref entry, keyOffset)));
                    cursor.Advance(size);
                }

                var value = NinoRun.Value<TBase>(ref entry);
                if (throughWriter)
                {
                    if (value == null)
                        writer.UnsafeWrite(0);
                    else if (!default(TCases).TryWriteBody(value, ref writer))
                        NinoWriteCursor.Other(value, ref writer);
                }
                else if (value == null)
                    NinoWriteCursor.Null(ref cursor, ref writer);
                else if (!default(TCases).TryWrite(value, ref cursor, ref writer))
                    NinoWriteCursor.Other(value, ref cursor, ref writer, outlineUnknown);
            }

            if (!throughWriter)
                cursor.Back(ref writer);
        }

        private readonly struct DenseRead { }
        private readonly struct Int32KeyRead { }

        /// <summary>Reads a dense run of polymorphic values, reusing each slot in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (run.Key != NinoRun.NoKey)
                ReadKeyedRun<TBase, TCases>(in run, ref reader, prefixSize);
            else
                ReadRun<TBase, TCases, DenseRead>(in run, ref reader, prefixSize);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadKeyedRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            ReadRun<TBase, TCases, Int32KeyRead>(in run, ref reader, prefixSize);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadRun<TBase, TCases, TLayout>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref byte entry = ref run.First;
            int stride = run.Stride;
            int key = run.Key;
            // A successful subtype body returns at the depth at which it was entered.
            bool shallow = !NinoObject.IsDeep(ref reader);
            for (int left = run.Count; left > 0; left--)
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref entry);
                ref byte current = ref entry;
                // Import the advance before the cases can exhaust the JIT's locals budget.
                entry = ref NinoRun.Next(ref entry, stride);
                int id;
                bool prefixChecked;
                if (typeof(TLayout) == typeof(Int32KeyRead))
                    id = ReadKeyAndTypeId(ref current, key, ref reader, prefixSize, out prefixChecked);
                else
                    id = ReadTypeId(ref reader, prefixSize, out prefixChecked);
                if (shallow && default(TCases).TryRead(id, ref reader, ref value, prefixChecked))
                    continue;

                NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadKeyAndTypeId(ref byte entry, int key, ref Reader reader, int prefixSize,
            out bool prefixChecked)
        {
            prefixChecked = prefixSize != 0 && HasDispatchPrefix(ref reader, prefixSize + sizeof(int));
            ref byte pair = ref reader.ReadDispatchPrefix(2 * sizeof(int), prefixChecked);
            Unsafe.WriteUnaligned(ref NinoRun.KeyAddress(ref entry, key), Unsafe.ReadUnaligned<int>(ref pair));
            return NinoUnsafe.Read<int>(ref Unsafe.Add(ref pair, sizeof(int)));
        }

        /// <summary>Reads the id and reports whether the generated switch's largest fixed prefix is also in bounds.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadTypeId(ref Reader reader, int prefixSize, out bool prefixChecked)
        {
            prefixChecked = prefixSize != 0 && HasDispatchPrefix(ref reader, prefixSize);
            return prefixChecked ? ReadTypeIdUnchecked(ref reader) : reader.UnsafeRead<int>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasDispatchPrefix(ref Reader reader, int prefixSize) =>
            (uint)reader.Remaining >= (ulong)(uint)prefixSize + sizeof(int);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadTypeIdUnchecked(ref Reader reader) =>
            NinoUnsafe.Read<int>(ref reader.UnsafeAdvance(sizeof(int)));
    }
}
