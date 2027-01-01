using System;

namespace Nino.Benchmark;

/// <summary>
/// A benchmark case of the class: BenchGen (runtimes/csharp/tools/BenchGen) writes its timed methods into the class's
/// <c>.Cases.g.cs</c> file for each library in Adapters/ that can express it. The methods are named
/// <c>&lt;Library&gt;Serialize&lt;Name&gt;</c> and <c>&lt;Library&gt;Deserialize&lt;Name&gt;</c>, in the order of these
/// attributes. Each property is a format: <c>{Case}</c>, <c>{Library}</c>, <c>{Slot}</c> (the library's place in a
/// <c>Serialized&lt;Case&gt;</c> array) and the names of other properties are put in; one the case leaves out is the
/// class's (<see cref="BenchClassAttribute"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class BenchCaseAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>The static field that holds the value (the class's <see cref="BenchClassAttribute.Value"/>).</summary>
    public string? Value { get; set; }

    /// <summary>
    /// The value's message in the .proto the contracts generate (ProtoFile), which Google.Protobuf (through the
    /// namespace alias P) and the other platforms' Protocol Buffers libraries read: a contract class of this name in
    /// the class's namespace, or else a message of this name with the value as protobuf-net writes it. None: no rows of
    /// theirs, for a value protobuf-net cannot express.
    /// </summary>
    public string? Proto { get; set; }

    /// <summary>System.Text.Json's type info, a property of <see cref="JsonContext"/>; none: no System.Text.Json rows.</summary>
    public string? Json { get; set; }

    /// <summary>The source-generated System.Text.Json context of <see cref="Json"/> (the class's).</summary>
    public string? JsonContext { get; set; }

    /// <summary>
    /// The static field that holds the previous version of the value: the deserialize methods read its bytes
    /// (<see cref="BenchClassAttribute.OldBytes"/>), with <see cref="OldProto"/> and <see cref="OldJson"/>.
    /// </summary>
    public string? Old { get; set; }

    public string? OldProto { get; set; }

    public string? OldJson { get; set; }

    /// <summary>Deserialize into the object Setup read first, with each library that can (its DeserializeInto).</summary>
    public bool InPlace { get; set; }

    /// <summary>Prepare the payload without generating a timed serialize method or exporting the payload.</summary>
    public bool DeserializeOnly { get; set; }

    /// <summary>The v3 build's generated serializers (NinoGen; V3Versioned.NinoGen for a version-tolerant model).</summary>
    public string? NinoGen { get; set; }

    /// <summary>
    /// The field MemoryPack writes in place of <see cref="Value"/> (its <c>SafeNullable&lt;T&gt;</c> copy); every
    /// library has such a property, <c>&lt;Library&gt;Value</c>, and these are the ones the classes use.
    /// </summary>
    public string? MemoryPackValue { get; set; }

    /// <summary>The field protobuf-net writes in place of <see cref="Value"/> (a contract wrapping it).</summary>
    public string? ProtobufValue { get; set; }

    /// <summary>The wrapped member protobuf-net returns after reading the contract. Defaults to Items.</summary>
    public string? ProtobufMember { get; set; }

    /// <summary>The field Nino's <c>NinoNullable&lt;T&gt;</c> form writes (<see cref="NullableForms"/>).</summary>
    public string? NinoNullableValue { get; set; }

    /// <summary>The field MemoryPack's unsafe form writes, when it is not <see cref="Value"/> (a model of its own).</summary>
    public string? MemoryPackUnsafeValue { get; set; }

    /// <summary>
    /// Also time the other forms of a nullable value (Fixtures/NullableBenchmarkData.cs, NullableForms): the adapters
    /// whose When is NullableForms (NinoNullable, MemoryPackConverted, MemoryPackUnsafe).
    /// </summary>
    public bool NullableForms { get; set; }

    /// <summary>Only these libraries (names of Adapters/, space separated); none: every library that can.</summary>
    public string? Libraries { get; set; }

    /// <summary>Not these libraries (names of Adapters/, space separated): the case has no such collection there.</summary>
    public string? Without { get; set; }

    /// <summary>
    /// The libraries that break on the case, each <c>"&lt;Library&gt; &lt;kind&gt;: &lt;reason&gt;"</c>, separated by
    /// <c>;</c>. The kinds: <c>compile</c> (its generator cannot build the model), <c>throws</c>, <c>crash</c> (the
    /// process dies) and <c>wrong-read</c> (it reads back other values than it wrote). BenchGen writes no method for
    /// them, as for <see cref="Without"/>, and lists them in bench-cases.json: the charts show such a case as error with
    /// the reason (a case left out with Without is n/a, one the library has no form of).
    /// </summary>
    public string? Broken { get; set; }

    /// <summary>
    /// The case is in the quick subset: a pull request labeled <c>benchmark</c> runs its Nino and MemoryPack methods in
    /// quick mode (bench-cases.json, ci.yml); a release runs every case.
    /// </summary>
    public bool Quick { get; set; }

    /// <summary>MessagePack's options for the value (a static field), when its standard ones cannot write it.</summary>
    public string? MessagePackOptions { get; set; }

    /// <summary>Include the case's bytes in the inputs for other runtimes. Defaults to true.</summary>
    public bool Export { get; set; } = true;

    /// <summary>Only in these builds (v4, v3, space separated); none: both.</summary>
    public string? Builds { get; set; }

    /// <summary>The return type of the deserialize methods, when it is not the value's (object).</summary>
    public string? Returns { get; set; }

    /// <summary>The value is null: the baseline's deserialize method gets [ReadsNull] (Harness/Verify.cs).</summary>
    public bool ReadsNull { get; set; }
}

/// <summary>What every <see cref="BenchCaseAttribute"/> of the class reads unless it says otherwise.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class BenchClassAttribute : Attribute
{
    /// <summary>The capacity of each library's buffer, a C# expression (320 * 1024).</summary>
    public string? Buffer { get; set; }

    /// <summary>The static field of a case's value ({Case}).</summary>
    public string? Value { get; set; }

    /// <summary>
    /// Where each library's bytes of a case go: an array per case (Serialized{Case}[{Slot}]) or a field per library
    /// and case ({Library}{Case}Payload).
    /// </summary>
    public string? Bytes { get; set; }

    /// <summary>The field of a library's bytes of a case's previous version ({Library}{Case}OldBytes).</summary>
    public string? OldBytes { get; set; }

    /// <summary>The order of the methods: verb (every case's Serialize methods, then the Deserialize ones) or case.</summary>
    public string? Order { get; set; }

    /// <summary>System.Text.Json's source-generated context (CaseJson).</summary>
    public string? JsonContext { get; set; }

    /// <summary>
    /// What the serialize methods write to: buffer (each library's reused buffer, Setup's) or array (a new byte[] the
    /// API allocates at its own size, each library's SerializeToArray; a library without one has no serialize case).
    /// </summary>
    public string? Serialize { get; set; }

    /// <summary>
    /// A preprocessor condition around the generated file, the one around the class's own (!NINO_BENCH_LEGACY: a class
    /// older releases cannot build).
    /// </summary>
    public string? Condition { get; set; }

    /// <summary>The v3 build's generated serializers of every case (<see cref="BenchCaseAttribute.NinoGen"/>).</summary>
    public string? NinoGen { get; set; }

    /// <summary>The return type of every deserialize method (<see cref="BenchCaseAttribute.Returns"/>).</summary>
    public string? Returns { get; set; }
}
