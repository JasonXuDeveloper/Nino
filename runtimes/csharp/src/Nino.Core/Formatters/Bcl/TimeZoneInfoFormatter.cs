using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nino.Core.CompilerServices;
using Nino.Core.Internal;

namespace Nino.Core
{
    /// <summary>
    /// <c>TimeZoneInfo</c>: its id (null for null), then, for a zone that is not one of this machine's system zones
    /// (a custom zone), its serialized form (<c>ToSerializedString</c>), else null. A system zone reads back as the
    /// reader's system zone of that id (Windows and IANA ids are converted where the runtime can); a custom one from
    /// its serialized form. System zones are not read from their serialized form: the runtime cannot read back that
    /// of many IANA zones, whose adjustment rules overlap.
    /// </summary>
    [NinoFormatterTraits(FormatterTraits.PreservesReadContext)]
    public struct TimeZoneInfoFormatter : INinoFormatter<TimeZoneInfo>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Serialize(TimeZoneInfo value, ref Writer writer)
        {
            if (value == null)
            {
                writer.Write((string)null);
                return;
            }

            writer.Write(value.Id);
            writer.Write(IsSystemZone(value) ? null : value.ToSerializedString());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Deserialize(ref Reader reader, ref TimeZoneInfo value)
        {
#if NET8_0_OR_GREATER
            // UTC survives ClearCachedData. Its short Latin-1 header and three characters fit one
            // little-endian load. The rules byte must still be null, even for this exact id.
            const uint utc = 7u | (uint)'U' << 8 | (uint)'T' << 16 | (uint)'C' << 24;
            if (reader.Remaining >= 5 && NinoUnsafe.Read<uint>(ref reader.Peek()) == utc &&
                Unsafe.Add(ref reader.Peek(), 4) == NinoStrings.NullHeader)
            {
                reader.UnsafeAdvance(5);
                value = TimeZoneInfo.Utc;
                return;
            }

            // A custom zone can have a system id. Match the null rules header as well as the full id.
            if (NinoNameCache<TimeZoneInfo>.TryGet(ref reader, out var known, out int size, out int slot) &&
                size < reader.Remaining && Unsafe.Add(ref reader.Peek(), size) == NinoStrings.NullHeader &&
                ReferenceEquals(_local, TimeZoneInfo.Local))
            {
                reader.UnsafeAdvance(size + 1);
                value = known;
                return;
            }
#endif
            string id = reader.ReadStringUnshared();
            if (id == null)
            {
                value = null;
                return;
            }

            // Null for a system zone, the usual case, and long otherwise: decoded out of line, so that the two strings
            // inline do not spend the caller's inlining budget (which left Reader.Skip as a call and the reader in
            // memory).
            string rules = reader.ReadStringOutOfLine();
#if NET8_0_OR_GREATER
            value = Find(id, rules, slot);
#else
            value = Find(id, rules);
#endif
        }

#if NET8_0_OR_GREATER
        // ClearCachedData replaces the runtime's Local instance along with its system zone table.
        [ThreadStatic] private static TimeZoneInfo _local;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Remember(int slot, TimeZoneInfo zone, TimeZoneInfo local)
        {
            if (!ReferenceEquals(local, TimeZoneInfo.Local))
                return;
            if (!ReferenceEquals(_local, local))
            {
                NinoNameCache<TimeZoneInfo>.Clear();
                _local = local;
            }
            NinoNameCache<TimeZoneInfo>.Remember(slot, zone.Id, zone);
        }
#endif

        // A zone this machine does not have, or rules the runtime cannot parse, is invalid data.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static TimeZoneInfo Find(string id, string rules, int slot = -1)
        {
            try
            {
                if (rules != null)
                    return TimeZoneInfo.FromSerializedString(rules);
#if NET8_0_OR_GREATER
                // A clear can race the lookup. Only keep a result from the same table on both sides.
                TimeZoneInfo local = slot >= 0 ? TimeZoneInfo.Local : null;
                var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                if (local != null && id == zone.Id)
                    Remember(slot, zone, local);
                return zone;
#else
                return TimeZoneInfo.FindSystemTimeZoneById(id);
#endif
            }
            catch (Exception e) when (NamesNoZone(e) || e is System.Runtime.Serialization.SerializationException)
            {
                NinoThrow.InvalidValue(typeof(TimeZoneInfo), e);
                return null;
            }
        }

        // What the runtime throws for an id that is none of the machine's zones. On Unix an id is a path below the zone
        // files: "Europe", a folder there, is a SecurityException on .NET 8.
        private static bool NamesNoZone(Exception e) =>
            e is TimeZoneNotFoundException || e is InvalidTimeZoneException || e is ArgumentException ||
            e is System.IO.IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException;

        private static bool IsSystemZone(TimeZoneInfo zone)
        {
            if (ReferenceEquals(zone, TimeZoneInfo.Utc))
                return true;
            try
            {
                // Cached by the runtime: the same instance for a system zone, else one with the same rules.
                var system = TimeZoneInfo.FindSystemTimeZoneById(zone.Id);
                return ReferenceEquals(system, zone) ||
                       (system.BaseUtcOffset == zone.BaseUtcOffset && system.HasSameRules(zone));
            }
            catch (Exception e) when (NamesNoZone(e))
            {
                return false;
            }
        }
    }
}
