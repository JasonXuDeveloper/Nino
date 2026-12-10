#!/usr/bin/env bash
# Shared build and export steps for the runtime benchmark input generators.
set -euo pipefail

bench=$(cd "$(dirname "$0")" && pwd -P)
csharp=$(cd "$bench/.." && pwd -P)

case ${1:-} in
  data)
    dir=${2:?usage: bench-inputs.sh data DIR}
    dotnet build -c Release "$bench/Nino.Benchmark" > /dev/null
    rm -rf "${dir:?}"
    dotnet "$bench/Nino.Benchmark/bin/Release/net11.0/Nino.Benchmark.dll" --write-data "$dir"
    ;;
  codegen)
    lang=${2:?usage: bench-inputs.sh codegen LANG OUT ARGS...}
    out=${3:?usage: bench-inputs.sh codegen LANG OUT ARGS...}
    shift 3
    dotnet build -c Release "$csharp/src/Nino.Codegen.Tool" > /dev/null
    dotnet build -c Release "$bench/Nino.Benchmark.Schema" > /dev/null
    dotnet "$csharp/src/Nino.Codegen.Tool/bin/Release/net8.0/nino-gen.dll" \
      --assembly "$bench/Nino.Benchmark.Schema/bin/Release/net11.0/Nino.Benchmark.Schema.dll" \
      --lang "$lang" --out "$out" "$@"
    ;;
  protos)
    dir=${2:?usage: bench-inputs.sh protos DIR}
    mkdir -p "$dir/cases" "$dir/workloads"
    cp "$bench/Nino.Benchmark/Fixtures/cases.proto" "$dir/cases/"
    cp -r "$bench/Nino.Benchmark/Fixtures/protobuf-net" "$dir/"
    cp "$bench/Nino.Benchmark/Workloads/workloads.proto" "$dir/workloads/"
    ;;
  *)
    echo "usage: bench-inputs.sh {data DIR | codegen LANG OUT ARGS... | protos DIR}" >&2
    exit 2
    ;;
esac
