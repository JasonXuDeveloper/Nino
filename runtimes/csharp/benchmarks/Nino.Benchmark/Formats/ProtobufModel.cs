using System;
using System.IO;
using System.Numerics;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using ProtoBuf;
using ProtoBuf.Meta;

#nullable disable
namespace Nino.Benchmark;

/// <summary>
/// What protobuf-net needs beyond the attributes on the benchmark types, set up on its default model before the first
/// value is written: the fields of <see cref="Vector3"/> and <see cref="Vector4"/> (BCL types that carry no
/// attributes), a surrogate for <see cref="DateTimeOffset"/>, which protobuf-net has no serializer for (its
/// documented way for such a type), and the subtypes of each closed type of a generic base, which an attribute on it
/// cannot tell apart. A class whose data holds one of them reads <see cref="Ready"/> in its first static field, so the
/// model is set up before that class serializes anything.
/// </summary>
public static class ProtobufModel
{
    public static readonly bool Ready = Configure();

    private static bool Configure()
    {
        var model = RuntimeTypeModel.Default;
        model.Add(typeof(Vector3), false).Add(1, nameof(Vector3.X)).Add(2, nameof(Vector3.Y)).Add(3, nameof(Vector3.Z));
        model.Add(typeof(Vector4), false).Add(1, nameof(Vector4.X)).Add(2, nameof(Vector4.Y)).Add(3, nameof(Vector4.Z))
            .Add(4, nameof(Vector4.W));
        model.Add(typeof(DateTimeOffset), false).SetSurrogate(typeof(DateTimeOffsetSurrogate));
#if !NINO_BENCH_LEGACY
        Subtypes<ProbeBox<int>>(typeof(ProbeBoxA), typeof(ProbeBoxB), typeof(ProbeBoxC),
            typeof(ProbeBoxD), typeof(ProbeBoxE), typeof(ProbeBoxF), typeof(ProbeBoxG), typeof(ProbeBoxH));
        Subtypes<ProbeBox<(int, long)>>(typeof(ProbeTupA), typeof(ProbeTupB), typeof(ProbeTupC),
            typeof(ProbeTupD), typeof(ProbeTupE), typeof(ProbeTupF), typeof(ProbeTupG), typeof(ProbeTupH));
        Subtypes<ProbeBox<(int, string)>>(typeof(ProbeStrA), typeof(ProbeStrB), typeof(ProbeStrC),
            typeof(ProbeStrD), typeof(ProbeStrE), typeof(ProbeStrF), typeof(ProbeStrG), typeof(ProbeStrH));
        Subtypes<ProbeBox<(ProbeSealedItem, int)>>(typeof(ProbeScA), typeof(ProbeScB), typeof(ProbeScC),
            typeof(ProbeScD), typeof(ProbeScE), typeof(ProbeScF), typeof(ProbeScG), typeof(ProbeScH));
        Subtypes<ProbeBox<(ProbeOpenItem, int)>>(typeof(ProbeOcA), typeof(ProbeOcB), typeof(ProbeOcC),
            typeof(ProbeOcD), typeof(ProbeOcE), typeof(ProbeOcF), typeof(ProbeOcG), typeof(ProbeOcH));

        void Subtypes<TBase>(params Type[] subtypes)
        {
            for (int i = 0; i < subtypes.Length; i++)
                model[typeof(TBase)].AddSubType(10 + i, subtypes[i]);
        }
#endif
        return true;
    }

    /// <summary>The bytes protobuf-net writes for <paramref name="value"/>, through the stream API the benchmarks time.</summary>
    public static byte[] Serialize<T>(T value)
    {
        using var stream = new MemoryStream();
        Serializer.Serialize(stream, value);
        return stream.ToArray();
    }

    /// <summary>
    /// Reads a Google.Protobuf message through the matching protobuf-net contract, using the case's
    /// <paramref name="model"/> when there is no named contract. The message's subtype fields (each <c>oneof</c>) go first:
    /// protobuf-net reads the subtype's field before the base's, and Google.Protobuf writes fields in the order of
    /// their numbers, which put the base's first where a type numbers its subtypes after its own members, as the
    /// models here do.
    /// </summary>
    public static object ReadBack(object result, Type model)
    {
        if (result is not IMessage message) return result;

        const string protoNamespace = ".Proto";
        var messageType = message.GetType();
        var ns = messageType.Namespace;
        var contract = ns?.EndsWith(protoNamespace, StringComparison.Ordinal) == true
            ? typeof(ProtobufModel).Assembly.GetType(ns[..^protoNamespace.Length] + "." + message.Descriptor.Name)
            : null;
        using var data = new MemoryStream(SubtypesFirst(message.ToByteArray(), message.Descriptor));
        var value = Serializer.NonGeneric.Deserialize(contract ?? model, data);
        return value is IProtoWrapper wrapper ? wrapper.Content : value;
    }

    /// <summary>The fields of a message of type <paramref name="descriptor"/>, those of a <c>oneof</c> first, at every level.</summary>
    private static byte[] SubtypesFirst(byte[] bytes, MessageDescriptor descriptor)
    {
        var input = new CodedInputStream(bytes);
        using var first = new MemoryStream();
        using var rest = new MemoryStream();
        var firstOutput = new CodedOutputStream(first);
        var restOutput = new CodedOutputStream(rest);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = descriptor.FindFieldByNumber(WireFormat.GetTagFieldNumber(tag));
            var output = field?.RealContainingOneof != null ? firstOutput : restOutput;
            output.WriteTag(tag);
            switch (WireFormat.GetTagWireType(tag))
            {
                case WireFormat.WireType.Varint: output.WriteUInt64(input.ReadUInt64()); break;
                case WireFormat.WireType.Fixed32: output.WriteFixed32(input.ReadFixed32()); break;
                case WireFormat.WireType.Fixed64: output.WriteFixed64(input.ReadFixed64()); break;
                case WireFormat.WireType.LengthDelimited:
                    var value = input.ReadBytes();
                    // A message (a map's entries too) is reordered inside; strings and packed scalars are copied.
                    output.WriteBytes(field?.FieldType == FieldType.Message
                        ? ByteString.CopyFrom(SubtypesFirst(value.ToByteArray(), field.MessageType))
                        : value);
                    break;
                default: throw new InvalidDataException($"wire type {WireFormat.GetTagWireType(tag)} in {descriptor.Name}");
            }
        }

        firstOutput.Flush();
        restOutput.Flush();
        first.Write(rest.GetBuffer(), 0, (int)rest.Length);
        return first.ToArray();
    }
}

/// <summary>A protobuf-net contract that puts a case's value inside a message.</summary>
public interface IProtoWrapper
{
    object Content { get; }
}

/// <summary>
/// A .proto file Google.Protobuf's messages are compiled from (Grpc.Tools' protoc, at build time): what protobuf-net's
/// contracts of the models generate (<c>RuntimeTypeModel.GetSchema</c>, proto3), so both libraries write the same
/// messages and Google.Protobuf's data can be parsed from protobuf-net's bytes. Program.Main checks every file
/// before verification or benchmarking (<see cref="Check"/>); <c>Nino.Benchmark --write-proto</c>, run in runtimes/csharp/benchmarks/Nino.Benchmark,
/// rewrites every file (<see cref="Write"/>).
/// </summary>
public sealed class ProtoFile(string path, string package, string csharpNamespace, string models, Func<Type[]> contracts)
{
    /// <summary>The cases' models, with protobuf-net's default representation of DateTime and Guid (its bcl.proto, which
    /// Fixtures/protobuf-net/bcl.proto holds for protoc), and the nullable data's contracts (CaseFormats.cs;
    /// NullableFields and the collections at Level300, with google.protobuf's wrappers and Timestamp).</summary>
    public static readonly ProtoFile Cases = new("Fixtures/cases.proto", "nino.cases", "Nino.Benchmark.Proto",
        "case models", () => [.. ProtoContracts.All(), .. AppData.ProtoContracts.All()]);

    public static readonly ProtoFile Workloads = new("Workloads/workloads.proto", "nino.workloads",
        "Nino.Benchmark.Workloads.Proto", "workload models", Nino.Benchmark.Workloads.ProtoContracts.All);

    public static readonly ProtoFile[] All = [Cases, Workloads];

    /// <summary>The file's name, which is also its embedded resource's (Nino.Benchmark.csproj).</summary>
    private string Name => Path.GetFileName(path);

    /// <summary>
    /// The contract of the message <paramref name="name"/>: a <typeparamref name="T"/> at the top level. Collections
    /// that are the same message (an <c>int[]</c>, a <c>Queue&lt;int&gt;</c>) share its name (<see cref="Once"/>).
    /// </summary>
    internal static Type TopLevel<T>(string name)
    {
        RuntimeTypeModel.Default[typeof(TopLevelMessage<T>)].Name = name;
        return typeof(TopLevelMessage<T>);
    }

    /// <summary>The .proto protobuf-net writes for the models' contracts.</summary>
    public string Generate()
    {
        _ = ProtobufModel.Ready;
        var options = new SchemaGenerationOptions { Syntax = ProtoSyntax.Proto3, Package = package };
        foreach (var type in contracts())
            options.Types.Add(type);
        var schema = Repeated(Once(RuntimeTypeModel.Default.GetSchema(options).Replace("\r\n", "\n")));
        return $"// Generated by Nino.Benchmark --write-proto from the protobuf-net contracts of the {models}: do not edit.\n" +
               schema.Replace($"package {package};", $"package {package};\noption csharp_namespace = \"{csharpNamespace}\";");
    }

    /// <summary>
    /// <paramref name="schema"/> with each top-level message once: protobuf-net writes the message of a wrapped scalar
    /// (<c>Wrappedstring</c>) once for every kind of member that needs it (a <c>decimal?</c> at Level300, which is a
    /// string, and a null-wrapped <c>string</c>), and protoc rejects the second definition. The same text is the same
    /// message; a second one that differed would still fail the build.
    /// </summary>
    private static string Once(string schema)
    {
        var seen = new System.Collections.Generic.HashSet<string>();
        return System.Text.RegularExpressions.Regex.Replace(schema, @"^message \w+ \{\n(?:.*\n)*?\}\n",
            match => seen.Add(match.Value) ? match.Value : "", System.Text.RegularExpressions.RegexOptions.Multiline);
    }

    /// <summary>
    /// <paramref name="schema"/> with a list of ints in a <c>KeyValuePair</c> or a tuple as the repeated field
    /// protobuf-net writes: its schema names the list as a message (<c>List_Int32</c>), which it never defines.
    /// </summary>
    private static string Repeated(string schema) =>
        System.Text.RegularExpressions.Regex.Replace(schema, @"\bList_Int32 (\w+ = \d+);",
            "repeated int32 $1 [packed = false];");

    /// <summary>Throws while the compiled file is not what the contracts generate.</summary>
    public void Check()
    {
        using var stream = typeof(ProtoFile).Assembly.GetManifestResourceStream(Name)!;
        if (new StreamReader(stream).ReadToEnd().Replace("\r\n", "\n") != Generate())
            throw new InvalidOperationException($"{Name} is not what the {models}' protobuf-net contracts say: run Nino.Benchmark --write-proto");
    }

    public void Write() => File.WriteAllText(path, Generate());
}

/// <summary>A <see cref="DateTimeOffset"/> as protobuf-net writes it here: its clock time in ticks and its offset in minutes.</summary>
[ProtoContract]
public struct DateTimeOffsetSurrogate
{
    [ProtoMember(1)] public long Ticks;
    [ProtoMember(2)] public short OffsetMinutes;

    public static implicit operator DateTimeOffsetSurrogate(DateTimeOffset value) =>
        new() { Ticks = value.Ticks, OffsetMinutes = (short)(value.Offset.Ticks / TimeSpan.TicksPerMinute) };

    public static implicit operator DateTimeOffset(DateTimeOffsetSurrogate value) =>
        new(value.Ticks, TimeSpan.FromMinutes(value.OffsetMinutes));
}
