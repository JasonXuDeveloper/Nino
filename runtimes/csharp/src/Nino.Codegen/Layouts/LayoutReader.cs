using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Nino.Codegen.Layouts
{
    /// <summary>The published layout of a <c>[NinoType]</c> (<c>NinoTypeLayoutAttribute</c>), with its type.</summary>
    internal sealed class TypeLayout
    {
        public Type Type = null!;
        /// <summary>0 positional, 1 version tolerant, 2 keyed (<c>NinoFormat</c>).</summary>
        public int Format;
        /// <summary>0 none (struct), 1 presence byte (sealed class), 2 type id (<c>NinoHeader</c>).</summary>
        public int Header;
        public bool TrackReferences;
        public bool Raw;
        public int Id;
        public string MembersText = "";
        /// <summary>
        /// Whether a body nested too deep is deferred (<c>Deferrable</c>, a named argument), or null for a layout
        /// from a generator that does not publish it.
        /// </summary>
        public bool? Deferrable;
        /// <summary>Set for a <c>[NinoType]</c> collection (its elements come before the members).</summary>
        public WireEncoding? Elements;
        public List<MemberLayout> Members = new();
        /// <summary>The raw encoding of a <see cref="Raw"/> type.</summary>
        public WireEncoding? RawEncoding;

        public const int Positional = 0, VersionTolerant = 1, Keyed = 2;
        public const int NoHeader = 0, PresenceHeader = 1, TypeIdHeader = 2;

        /// <summary>The layout as <c>NinoTypeLayoutAttribute.ToString()</c> writes it, part for part.</summary>
        public string Text =>
            $"format={FormatName(Format)}; header={HeaderName(Header)}; " +
            $"trackReferences={(TrackReferences ? "true" : "false")}; raw={(Raw ? "true" : "false")}; " +
            $"id=0x{Id:X8}; " + (Deferrable is { } d ? d ? "deferrable=true; " : "deferrable=false; " : "") +
            $"members={MembersText}";

        public static string FormatName(int format) => format switch
        {
            Positional => "Positional",
            VersionTolerant => "VersionTolerant",
            Keyed => "Keyed",
            _ => format.ToString(CultureInfo.InvariantCulture),
        };

        public static string HeaderName(int header) => header switch
        {
            NoHeader => "None",
            PresenceHeader => "Presence",
            TypeIdHeader => "TypeId",
            _ => header.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A member of a layout: <c>name:type:encoding[:key=0x..][:former=0x..,..]</c>.</summary>
    internal sealed class MemberLayout
    {
        public string Name = "";
        public string TypeName = "";
        public WireEncoding Encoding = null!;
        public int Key;
        public List<int> FormerKeys = new();
        /// <summary>The member's type, found on the type by name.</summary>
        public Type? Type;
        /// <summary>The type that declares the member.</summary>
        public Type? DeclaringType;
    }

    /// <summary>
    /// A formatter an assembly registers (<c>[assembly: NinoFormatter]</c>): the type it formats, which may name the
    /// formatter's own type parameters, and the types it is registered for when it formats any (a type parameter).
    /// </summary>
    internal sealed record RegisteredFormatter(Type Formatter, Type Formats, IReadOnlyList<Type> Targets);

    /// <summary>
    /// Reads the <c>[assembly: NinoTypeLayout]</c>s of an assembly without loading it (MetadataLoadContext), so the
    /// assembly's target framework does not matter.
    /// </summary>
    internal sealed class LayoutReader : IDisposable
    {
        internal const string LayoutAttribute = "Nino.Core.NinoTypeLayoutAttribute";
        internal const string DeferrableProperty = "Deferrable";
        private const string FormatterAttribute = "Nino.Core.NinoFormatterAttribute";
        private readonly MetadataLoadContext _context;

        public LayoutReader(string assemblyPath, IEnumerable<string> references)
        {
            // The references of the build, else the running runtime's assemblies (enough for metadata).
            var paths = new List<string> { Path.GetFullPath(assemblyPath) };
            paths.AddRange(references.Where(File.Exists).Select(Path.GetFullPath));
            if (paths.Count == 1)
                paths.AddRange(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
            string directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!;
            paths.AddRange(Directory.GetFiles(directory, "*.dll"));
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
                byName.TryAdd(Path.GetFileName(path), path);
            _context = new MetadataLoadContext(new PathAssemblyResolver(byName.Values));
            _path = Path.GetFullPath(assemblyPath);
            Assembly = _context.LoadFromAssemblyPath(_path);
        }

        private readonly string _path;

        public Assembly Assembly { get; }

        /// <summary>
        /// The formatters <see cref="ReadAll"/> met in other assemblies than Nino.Core, whose bytes only their code
        /// says.
        /// </summary>
        public List<RegisteredFormatter> Formatters { get; } = new();

        /// <summary>The closed generic types <see cref="Assembly"/>'s metadata names (<see cref="ClosedTypeScan"/>).</summary>
        public IReadOnlyCollection<Type> ClosedTypes() => ClosedTypeScan.Scan(_path, Assembly, name =>
        {
            try
            {
                return _context.LoadFromAssemblyName(name);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        });

        public void Dispose() => _context.Dispose();

        /// <summary>
        /// A type by its reflection name (<c>System.Collections.Generic.List`1</c>), in <see cref="Assembly"/>, the
        /// core library or an assembly it references; null when none has it.
        /// </summary>
        public Type? FindType(string fullName)
        {
            var found = Assembly.GetType(fullName) ?? _context.CoreAssembly?.GetType(fullName);
            if (found != null)
                return found;
            foreach (var reference in Assembly.GetReferencedAssemblies())
            {
                try
                {
                    found = _context.LoadFromAssemblyName(reference).GetType(fullName);
                }
                catch (FileNotFoundException)
                {
                }

                if (found != null)
                    return found;
            }

            return null;
        }

        /// <summary>
        /// The layouts of <see cref="Assembly"/> and of the referenced assemblies that have any, by type (a member
        /// may hold a <c>[NinoType]</c> of another assembly).
        /// </summary>
        public Dictionary<Type, TypeLayout> ReadAll()
        {
            var layouts = new Dictionary<Type, TypeLayout>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<Assembly>();
            pending.Enqueue(Assembly);
            while (pending.Count != 0)
            {
                var assembly = pending.Dequeue();
                if (!seen.Add(assembly.GetName().Name ?? ""))
                    continue;
                foreach (var layout in Read(assembly))
                    layouts[layout.Type] = layout;
                foreach (var reference in assembly.GetReferencedAssemblies())
                {
                    try
                    {
                        pending.Enqueue(_context.LoadFromAssemblyName(reference));
                    }
                    catch (FileNotFoundException)
                    {
                    }
                }
            }

            return layouts;
        }

        private IEnumerable<TypeLayout> Read(Assembly assembly)
        {
            IList<CustomAttributeData> attributes;
            try
            {
                attributes = assembly.GetCustomAttributesData();
            }
            catch (FileNotFoundException)
            {
                yield break;
            }

            if (assembly.GetName().Name != "Nino.Core")
                foreach (var attribute in attributes.Where(a => a.AttributeType.FullName == FormatterAttribute))
                    Formatters.AddRange(Registered(attribute));
            foreach (var attribute in attributes)
            {
                if (attribute.AttributeType.FullName != LayoutAttribute)
                    continue;
                var args = attribute.ConstructorArguments;
                var layout = new TypeLayout
                {
                    Type = (Type)args[0].Value!,
                    Format = Convert.ToInt32(args[1].Value, CultureInfo.InvariantCulture),
                    Header = Convert.ToInt32(args[2].Value, CultureInfo.InvariantCulture),
                    TrackReferences = (bool)args[3].Value!,
                    Raw = (bool)args[4].Value!,
                    Id = (int)args[5].Value!,
                    MembersText = (string)args[6].Value!,
                };
                foreach (var named in attribute.NamedArguments)
                {
                    if (named.MemberName == DeferrableProperty && named.TypedValue.Value is bool deferrable)
                        layout.Deferrable = deferrable;
                }

                Parse(layout);
                yield return layout;
            }
        }

        /// <summary>
        /// A registration, once for each type its formatter formats; none when they are in an assembly not found, whose
        /// types nothing here can hold.
        /// </summary>
        private static IReadOnlyList<RegisteredFormatter> Registered(CustomAttributeData attribute)
        {
            try
            {
                var formatter = (Type)attribute.ConstructorArguments[0].Value!;
                var targets = ((IEnumerable<CustomAttributeTypedArgument>)attribute.ConstructorArguments[1].Value!)
                    .Select(a => (Type)a.Value!).ToList();
                return formatter.GetInterfaces()
                    .Where(i => i.IsGenericType && i.GetGenericTypeDefinition().FullName == "Nino.Core.INinoFormatter`1")
                    .Select(i => new RegisteredFormatter(formatter, i.GetGenericArguments()[0], targets)).ToList();
            }
            catch (FileNotFoundException)
            {
                return Array.Empty<RegisteredFormatter>();
            }
        }

        private static void Parse(TypeLayout layout)
        {
            if (layout.Raw)
            {
                layout.RawEncoding = WireEncoding.Parse(layout.MembersText);
                return;
            }

            var members = MemberSources(layout.Type);
            var used = new HashSet<MemberInfo>();
            foreach (var entry in WireEncoding.SplitMembers(layout.MembersText))
            {
                if (entry.StartsWith("[elements]::", StringComparison.Ordinal))
                {
                    layout.Elements = WireEncoding.Parse(entry.Substring("[elements]::".Length));
                    continue;
                }

                int colon = entry.IndexOf(':');
                int typeEnd = TypeEnd(entry, colon + 1);
                int pos = typeEnd + 1;
                var member = new MemberLayout
                {
                    Name = entry.Substring(0, colon),
                    TypeName = entry.Substring(colon + 1, typeEnd - colon - 1),
                    Encoding = WireEncoding.ParseField(entry, ref pos),
                };
                while (pos < entry.Length)
                {
                    if (entry[pos] != ':')
                        throw WireEncoding.Unexpected(entry, pos);
                    int next = entry.IndexOf(':', pos + 1);
                    string suffix = entry.Substring(pos + 1, (next < 0 ? entry.Length : next) - pos - 1);
                    pos = next < 0 ? entry.Length : next;
                    if (suffix.StartsWith("key=", StringComparison.Ordinal))
                        member.Key = Hex(suffix.Substring(4));
                    else if (suffix.StartsWith("former=", StringComparison.Ordinal))
                        member.FormerKeys.AddRange(suffix.Substring(7).Split(',').Select(Hex));
                }

                // The first member of that name not taken yet, base types first: a member hidden with `new` is
                // written before the one hiding it.
                var source = members.FirstOrDefault(m => m.Name == member.Name && !used.Contains(m));
                if (source != null)
                {
                    used.Add(source);
                    member.Type = source is FieldInfo f ? f.FieldType : ((PropertyInfo)source).PropertyType;
                    member.DeclaringType = source.DeclaringType;
                }

                layout.Members.Add(member);
            }
        }

        private static int Hex(string text) =>
            unchecked((int)uint.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));

        /// <summary>The fields and properties of a type and its bases, base types first.</summary>
        private static List<MemberInfo> MemberSources(Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.DeclaredOnly;
            var chain = new List<Type>();
            for (var t = type; t != null; t = t.BaseType)
                chain.Insert(0, t);
            var members = new List<MemberInfo>();
            foreach (var t in chain)
            {
                members.AddRange(t.GetFields(flags).Where(f => !f.Name.StartsWith('<')));
                members.AddRange(t.GetProperties(flags));
            }

            // A [NinoType] interface's members are its implementations' members of the same name.
            if (type.IsInterface)
                members.AddRange(type.GetInterfaces().SelectMany(i => i.GetProperties()));
            return members;
        }

        /// <summary>The ':' that ends the member's type at <paramref name="pos"/> (outside generic brackets).</summary>
        private static int TypeEnd(string entry, int pos)
        {
            int depth = 0;
            for (int i = pos; i < entry.Length; i++)
            {
                char c = entry[i];
                if (c is '<' or '(' or '[')
                    depth++;
                else if (c is '>' or ')' or ']')
                    depth--;
                else if (c == ':' && depth == 0)
                    return i;
            }

            throw new FormatException($"Expected the member's encoding in \"{entry}\".");
        }
    }
}
