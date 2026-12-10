using System;
#if !NINO_BENCH_V3
using P = Nino.Benchmark.Workloads.Proto;
#endif

#nullable disable
namespace Nino.Benchmark.Workloads;

/// <summary>
/// Twelve payloads shaped like real workloads (Common.cs, StandardModels.cs, ServiceModels.cs, GameModels.cs), each
/// serialized to a reused buffer and deserialized, by Nino, MemoryPack, MessagePack, protobuf-net, Google.Protobuf
/// (its own messages, workloads.proto, made from protobuf-net's bytes of the same values) and System.Text.Json
/// (source generated, UTF-8). The versioned workloads write the current model and read bytes the previous release
/// wrote; the in-place ones read into the instance a program holds where the library can (Nino, MemoryPack) and into
/// a new one where it cannot. The timed methods are WorkloadTest.Cases.g.cs, generated from the cases below and the
/// adapters (Adapters/, runtimes/csharp/tools/BenchGen); the v3 build times Nino 3.3.13 and MemoryPack on the same
/// values, through its own features: v3's polymorphism and generics, its version tolerance in the project of its own
/// (V3/Versioned, whose serializers the versioned workloads call), copies of shared objects (no reference tracking),
/// and a new object where v4 reads in place (no overload reads into an existing [NinoType] object).
/// </summary>
[BenchClass(Buffer = "1 << 20", Value = "{Case}Value", Bytes = "{Library}{Case}Payload", Order = "case", JsonContext = "WorkloadJson")]
[BenchCase("MediaContent", Quick = true, Proto = "MediaContent", Json = "MediaContent")]
[BenchCase("StackOverflowPage", Quick = true, Proto = "StackOverflowPage", Json = "StackOverflowPage")]
[BenchCase("RpcCall", Proto = "RpcCall", Json = "RpcCall")]
[BenchCase("ProfileCache", Proto = "ProfileV2", Json = "ProfileV2",
    Old = "ProfileCacheOld", OldProto = "ProfileV1", OldJson = "ProfileV1", NinoGen = "V3Versioned.NinoGen")]
[BenchCase("EventStream", Proto = "EventStream", Json = "EventStream")]
[BenchCase("LogBatch", Quick = true, Proto = "LogBatch", Json = "LogBatch")]
[BenchCase("StateSnapshot", Quick = true, Proto = "StateSnapshot", Json = "StateSnapshot", InPlace = true)]
[BenchCase("LockstepFrames", Proto = "LockstepFrames", Json = "LockstepFrames")]
[BenchCase("AoiUpdate", Proto = "AoiUpdate", Json = "AoiUpdate")]
[BenchCase("WorldRegion", Proto = "WorldRegion", Json = "WorldRegion", JsonContext = "WorkloadReferenceJson")]
[BenchCase("CardBattleLog", Proto = "CardBattleLog", Json = "CardBattleLog", JsonContext = "WorkloadReferenceJson")]
[BenchCase("IdleSave", Proto = "IdleSaveV2", Json = "IdleSaveV2",
    Old = "IdleSaveOld", OldProto = "IdleSaveV1", OldJson = "IdleSaveV1", InPlace = true, NinoGen = "V3Versioned.NinoGen")]
[NinoJob]
public partial class WorkloadTest
{
    // The workload values, including the previous versions read by the versioned cases.
    // BenchGen prepares Google.Protobuf's messages alongside the serialized data.
    private static readonly MediaContent MediaContentValue = MediaContent.Create(new Random(1));
    private static readonly StackOverflowPage StackOverflowPageValue = StackOverflowPage.Create(new Random(2));
    private static readonly RpcCall RpcCallValue = RpcCall.Create(new Random(3));
    private static readonly ProfileV2 ProfileCacheValue = ProfileV2.From(ProfileV1.Create(new Random(4)));
    private static readonly ProfileV1 ProfileCacheOld = ProfileV1.Create(new Random(4));
    private static readonly EventStream EventStreamValue = EventStream.Create(new Random(5));
    private static readonly LogBatch LogBatchValue = LogBatch.Create(new Random(6));
    private static readonly StateSnapshot StateSnapshotValue = StateSnapshot.Create(new Random(7));
    private static readonly LockstepFrames LockstepFramesValue = LockstepFrames.Create(new Random(8));
    private static readonly AoiUpdate AoiUpdateValue = AoiUpdate.Create(new Random(9));
    private static readonly WorldRegion WorldRegionValue = WorldRegion.Create(new Random(10));
    private static readonly CardBattleLog CardBattleLogValue = CardBattleLog.Create(new Random(11));
    private static readonly IdleSaveV2 IdleSaveValue = IdleSaveV2.From(IdleSaveV1.Create(new Random(12)));
    private static readonly IdleSaveV1 IdleSaveOld = IdleSaveV1.Create(new Random(12));
}
