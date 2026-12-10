// A BenchGen template: protobuf-net reads the concrete contract and returns its wrapped member.
namespace Nino.Benchmark.Adapters;

[BenchLibrary("Protobuf", Like = "Protobuf", When = "ProtobufValue")]
[BenchArg("TMember", "{MemberType:ProtobufValue:ProtobufMember}")]
[BenchArg(".Member", "{ProtobufMember}")]
internal static class ProtobufContractAdapter
{
    public static TMember Deserialize<T>(byte[] bytes) => Serializer.Deserialize<T>(new ReadOnlySpan<byte>(bytes)).Member;
}
