using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nino.Core.Internal;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// What a block (<see cref="NinoBlockAt{TMember,TCheck}"/>) checks in its bytes before a read copies them
    /// (generated code, #444): the bools in it, each 0 or 1, at constant offsets. Nothing is copied before the check, so a
    /// rejected read leaves the element as it was.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface INinoBlockCheck
    {
        /// <summary>Throws <see cref="NinoDataException"/> where the block's bytes at <paramref name="source"/> hold a
        /// value Nino never writes.</summary>
        void Check(ref byte source);
    }

    /// <summary>The check of a block that holds no bool: nothing.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoUnchecked : INinoBlockCheck
    {
        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Check(ref byte source)
        {
        }
    }

    /// <summary>The pieces of a generated <see cref="INinoBlockCheck"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NinoBlockCheck
    {
        /// <summary>An instance of <typeparamref name="T"/> whose fields can be measured, or null.</summary>
        public static T Probe<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors |
                                                       DynamicallyAccessedMemberTypes.NonPublicConstructors)] T>()
            where T : class
        {
            try
            {
                // Allocating even an uninitialized instance registers its finalizer.
                if (ObjectTypes.HasFinalizer(typeof(T)))
                    return null;
                return RuntimeHelpers.GetUninitializedObject(typeof(T)) as T;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Whether <paramref name="field"/> lies <paramref name="offset"/> bytes after <paramref name="first"/>, the
        /// first field of the block, and its memory is its <paramref name="bytes"/> bytes on the wire.
        /// </summary>
        public static bool IsAt<TFirst, TField>(in TFirst first, in TField field, int offset, int bytes) =>
            Unsafe.ByteOffset(ref Unsafe.As<TFirst, byte>(ref Unsafe.AsRef(in first)),
                ref Unsafe.As<TField, byte>(ref Unsafe.AsRef(in field))) == (IntPtr)offset &&
            Unsafe.SizeOf<TField>() == bytes && NinoLayout<TField>.IsCanonical && !NinoLayout<TField>.HasPadding;

        /// <summary>
        /// Whether values of <typeparamref name="T"/> are read as their bytes (canonical, nothing Untrusted mode checks):
        /// then a block read may copy them into the object with the other fields.
        /// </summary>
        public static bool ReadsAsIs<T>() => NinoLayout<T>.CopiesAsIs;

        /// <summary>The byte at <paramref name="offset"/> of the block at <paramref name="source"/> (a bool's).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Flag(ref byte source, int offset) => Unsafe.Add(ref source, offset);

        /// <summary>Throws unless every bool or-ed into <paramref name="flags"/> is 0 or 1: one test for all of a
        /// block's bools.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Bools(int flags)
        {
            if ((flags & ~1) != 0)
                NinoThrow.InvalidBool(flags);
        }
    }

    /// <summary>
    /// Consecutive members from <typeparamref name="TMember"/> on whose memory is their bytes on the wire (primitives,
    /// bools, raw structs without padding: #444), laid out in the composite as on the wire: one copy of
    /// <see cref="INinoSize.Size"/> bytes, the chain's raw item, read after <typeparamref name="TCheck"/> checked its
    /// bytes (the bools in it). Only where a startup check proved the layout, and for reads only where Untrusted mode
    /// checks nothing in it. A part of a generated chain (<see cref="NinoGroup{T1,T2}"/>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly struct NinoBlockAt<TMember, TCheck> : INinoItem, INinoFixedFlatBlock
        where TMember : struct, INinoMember
        where TCheck : struct, INinoBlockCheck
    {
        public bool SupportsCursorWrite
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => true;
        }

        public int MaxCursorSize
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RequiredWriteSpace;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteCursor(scoped ref byte item, scoped ref NinoWriteCursor cursor, ref Writer writer)
        {
            int size = RequiredWriteSpace;
            ref byte destination = ref cursor.Room(size, ref writer);
            cursor.Advance(WriteAt(ref destination, size, ref item));
        }

        /// <inheritdoc/>
        public bool Leaves
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => false;
        }

        private readonly TMember _member;

        /// <summary>The block at <paramref name="member"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NinoBlockAt(TMember member) => _member = member;

        /// <inheritdoc/>
        public int RequiredWriteSpace
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _member.Size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long MaxSize(ref byte item) => _member.Size;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, int available, ref byte item) =>
            WriteAt(ref destination, ref item);

        /// <summary>Copies a raw body block for the generated formatter, which already reserved the block's size.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int WriteAt(ref byte destination, ref byte item)
        {
            NinoUnsafe.Copy(ref destination, ref _member.Ref(ref item), (uint)_member.Size);
            return _member.Size;
        }

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadAt(ref byte source, int available, ref byte item, bool fresh)
        {
            int size = _member.Size;
            if ((uint)available < (uint)size)
                NinoThrow.EndOfData();
            Read(ref source, ref item);
            return size;
        }

        /// <summary>
        /// Copies a raw body block for the generated formatter, which already took the block's bytes from the reader:
        /// no bound, no locals of its own. The cases of a run loop over many subtypes each read one such block, and the
        /// four-argument form's locals made the JIT stop inlining them ("too many locals", #477). Static: no
        /// instance, and no defensive copy of the member, to keep in a local. The size is a constant to the JIT, which
        /// unrolls a block copy of it into moves with no locals; NinoUnsafe.Copy's parts, each inlined with locals of
        /// its own before its branches fold, were most of what a case cost.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(ref byte source, ref byte item)
        {
            default(TCheck).Check(ref source);
            Unsafe.CopyBlockUnaligned(ref default(TMember).Ref(ref item), ref source, (uint)default(TMember).Size);
        }

        /// <summary>A closed generic class's proven block, written in address order on x64 for small bodies.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public readonly struct Ordered : INinoItem
        {
            /// <inheritdoc/>
            public bool Leaves
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => false;
            }

            /// <inheritdoc/>
            public int RequiredWriteSpace
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => default(TMember).Size;
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public long MaxSize(ref byte item) => RequiredWriteSpace;

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int WriteAt(ref byte destination, int available, ref byte item)
            {
#if NET8_0_OR_GREATER
                if (System.Runtime.Intrinsics.X86.X86Base.X64.IsSupported)
                {
                    int size = default(TMember).Size;
                    // Use at most eight word stores. Larger bodies keep the shared copy's wider kernels.
                    if ((uint)(size - 8) <= 56)
                    {
                        CopyWords(ref destination, ref default(TMember).Ref(ref item), size);
                        return size;
                    }
                }
#endif
                return default(NinoBlockAt<TMember, TCheck>).WriteAt(ref destination, ref item);
            }

            /// <inheritdoc/>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ReadAt(ref byte source, int available, ref byte item, bool fresh) =>
                default(NinoBlockAt<TMember, TCheck>).ReadAt(ref source, available, ref item, fresh);

#if NET8_0_OR_GREATER
            // The size folds per generated member. The final word ends at the end of the body.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void CopyWords(ref byte destination, ref byte source, int size)
            {
                if (size > 8) CopyWordAt(ref destination, ref source, 0);
                if (size > 16) CopyWordAt(ref destination, ref source, 8);
                if (size > 24) CopyWordAt(ref destination, ref source, 16);
                if (size > 32) CopyWordAt(ref destination, ref source, 24);
                if (size > 40) CopyWordAt(ref destination, ref source, 32);
                if (size > 48) CopyWordAt(ref destination, ref source, 40);
                if (size > 56) CopyWordAt(ref destination, ref source, 48);
                CopyWordAt(ref destination, ref source, size - 8);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void CopyWordAt(ref byte destination, ref byte source, int offset) =>
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, offset),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, offset)));
#endif
        }
    }
}
