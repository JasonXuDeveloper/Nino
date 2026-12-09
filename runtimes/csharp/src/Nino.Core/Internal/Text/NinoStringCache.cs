using System;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using static Nino.Core.Internal.NinoSimd;
#endif

namespace Nino.Core.Internal
{
    /// <summary>A bounded, direct-mapped cache of short Latin-1 and ASCII strings for one deserialization.</summary>
    internal static class NinoStringCache
    {
        public const int MaxLength = 48;
        private const int SlotCount = 512;
        private const int SampleSize = 64;

        [ThreadStatic] private static string[] t_values;
        [ThreadStatic] private static int[] t_stamps;
        [ThreadStatic] private static int t_stamp;
        [ThreadStatic] private static int t_sampleStamp;
        [ThreadStatic] private static int t_remaining;
        [ThreadStatic] private static int t_hits;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Begin()
        {
            if (unchecked(++t_stamp) == 0)
                Restart();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Restart()
        {
            if (t_stamps != null)
                Array.Clear(t_stamps, 0, SlotCount);
            t_sampleStamp = 0;
            t_stamp = 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string Read(ref byte source, int length, bool utf8 = false)
        {
#if NET8_0_OR_GREATER
            if (utf8 && !NinoStrings.IsShortAscii(ref source, (uint)length))
                NinoThrow.InvalidData("invalid UTF-8 string.");
#endif
            if (length == 1)
            {
#if NET8_0_OR_GREATER
                if (utf8)
                    return NinoStrings.NewLatin1(ref source, length);
#endif
                return Decode(ref source, length, utf8);
            }

            int stamp = t_stamp;
            if (stamp == 0)
                return Decode(ref source, length, utf8);

            if (t_sampleStamp != stamp)
            {
                t_sampleStamp = stamp;
                t_remaining = SampleSize;
                t_hits = 0;
            }
            // Zero disables lookups, -1 keeps them enabled after a successful sample.
            if (t_remaining == 0)
                return Decode(ref source, length, utf8);

            var values = t_values ??= new string[SlotCount];
            var stamps = t_stamps ??= new int[SlotCount];
            int slot = Slot(ref source, length);
            string value = null;
            bool hit = stamps[slot] == stamp && (value = values[slot]).Length == length &&
#if NET8_0_OR_GREATER
                       SameShortLatin1(ref source, value);
#else
                       (utf8 ? NinoStrings.SameAscii(ref source, value) : NinoStrings.SameLatin1(ref source, value));
#endif

            if (t_remaining > 0)
            {
                t_hits += hit ? 1 : 0;
                if (--t_remaining == 0 && t_hits >= SampleSize / 4)
                    t_remaining = -1;
            }

            if (!hit)
            {
                value = Decode(ref source, length, utf8);
                values[slot] = value;
                stamps[slot] = stamp;
            }

            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string Decode(ref byte source, int length, bool utf8)
        {
#if !NET8_0_OR_GREATER
            // Keep the registered ASCII widening kernel and strict UTF-8 decoder on the miss path.
            if (utf8)
                return Reader.DecodeUtf8Body(ref source, length, length);
#endif
            return NinoStrings.AllocateLatin1(ref source, length);
        }

        // Overlapping loads keep the first and last words entirely within the validated body.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Slot(ref byte source, int length)
        {
            int width = length >= 8 ? 8 : length >= 4 ? 4 : 2;
            ref byte end = ref Unsafe.Add(ref source, length - width);
            ulong first = ReadWord(ref source, width);
            ulong last = ReadWord(ref end, width);
            ulong bits = first ^ ((last << 27) | (last >> 37));
            uint high = (uint)(bits >> 32);
            uint hash = unchecked((uint)bits ^ ((high << 13) | (high >> 19)) ^ ((uint)length * 0x9E37_79B9u));
            hash = unchecked((hash ^ (hash >> 16)) * 0x85EB_CA6Bu);
            return (int)((hash ^ (hash >> 16)) & (SlotCount - 1));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ReadWord(ref byte source, int width) => width == 8
            ? Unsafe.ReadUnaligned<ulong>(ref source)
            : width == 4 ? Unsafe.ReadUnaligned<uint>(ref source) : Unsafe.ReadUnaligned<ushort>(ref source);
    }
}
