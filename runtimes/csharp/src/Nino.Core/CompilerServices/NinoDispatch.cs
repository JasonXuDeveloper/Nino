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

        /// <summary>Reads an id's body into its slot, or returns false without reading.</summary>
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
            WriteRun<TBase, TCases>(run, ref writer, entries, throughWriter: false);

        /// <summary>Writes a dense run whose cases each write a non-raw body through the writer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteBodies<TBase, TCases>(NinoRun run, ref Writer target)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase> =>
            WriteRun<TBase, TCases>(run, ref target, entries: false, throughWriter: true);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteRun<TBase, TCases>(NinoRun run, ref Writer writer, bool entries, bool throughWriter)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            ref byte entry = ref run.First;
            int stride = run.Stride;
            NinoWriteCursor cursor = default;
            if (!throughWriter)
                cursor = new NinoWriteCursor(ref writer);
            for (int left = run.Count; left > 0; left--, entry = ref NinoRun.Next(ref entry, stride))
            {
                if (entries)
                {
                    if (NinoRun.Skips(ref entry, run.InUse))
                        continue;
                    NinoWriteCursor.Key(ref entry, run.Key, ref cursor, ref writer);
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
                    NinoWriteCursor.Other(value, ref cursor, ref writer);
            }

            if (!throughWriter)
                cursor.Back(ref writer);
        }

        /// <summary>Reads a dense run of polymorphic values, reusing each slot in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadRun<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            if (NinoObject.UseX64ReadPaths && run.Stride > 0)
            {
                ReadThroughLast<TBase, TCases>(run, ref reader, prefixSize);
                return;
            }

            ref byte entry = ref run.First;
            int stride = run.Stride;
            for (int left = run.Count; left > 0; left--)
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref entry);
                // Import the advance before the cases can exhaust the JIT's locals budget.
                entry = ref NinoRun.Next(ref entry, stride);
                int id = ReadTypeId(ref reader, prefixSize, out bool prefixChecked);
                if (!NinoObject.IsDeep(ref reader) && default(TCases).TryRead(id, ref reader, ref value, prefixChecked))
                    continue;

                NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadThroughLast<TBase, TCases>(in NinoRun run, ref Reader reader, int prefixSize)
            where TBase : class
            where TCases : struct, INinoSubtypeCases<TBase>
        {
            int count = run.Count;
            if (count <= 0)
                return;

            ref byte entry = ref run.First;
            int stride = run.Stride;
            // A strided run can start inside an entry. Keep the last live slot, so this byref stays in storage.
            ref byte last = ref Unsafe.Add(ref entry, (nint)(count - 1) * stride);
            while (true)
            {
                ref TBase value = ref NinoRun.Slot<TBase>(ref entry);
                int id = ReadTypeId(ref reader, prefixSize, out bool prefixChecked);
                if (NinoObject.IsDeep(ref reader) || !default(TCases).TryRead(id, ref reader, ref value, prefixChecked))
                    NinoSubtypes<TBase>.DeserializeOther(id, ref reader, ref value);

                if (Unsafe.AreSame(ref entry, ref last))
                    return;
                entry = ref NinoRun.Next(ref entry, stride);
            }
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
