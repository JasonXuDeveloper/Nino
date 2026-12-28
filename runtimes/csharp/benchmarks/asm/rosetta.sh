#!/usr/bin/env bash
# Installs the x64 .NET 11 runtime for Rosetta on an Apple silicon Mac, beside the arm64 one and apart from it, and
# prints the path of its dotnet: programs run by it are compiled by the real x64 JIT, so DOTNET_JitDisasm lists the code
# an x64 machine runs, the dynamic PGO's and the Span methods' too, which the cross JIT (cross-jit.sh) leaves unoptimized.
#   X64=$(runtimes/csharp/benchmarks/asm/rosetta.sh)
#   ROSETTA_ADVERTISE_AVX=1 DOTNET_JitDisasm='Nino*:* NinoGen*:*' DOTNET_JitStdOutFile=out.asm "$X64" exec <app>.dll
# Without ROSETTA_ADVERTISE_AVX the process sees SSE4.2 only; with it AVX2, never AVX-512. Its timings mean nothing for
# x64: Rosetta translates the code to arm64.
# ROOT=~/.dotnet-x64 (where it goes). Rosetta itself, once: softwareupdate --install-rosetta
set -euo pipefail
[ "$(uname -s) $(uname -m)" = "Darwin arm64" ] || { echo "only for Macs with Apple silicon" >&2; exit 1; }
arch -x86_64 /usr/bin/true 2>/dev/null || { echo "no Rosetta: softwareupdate --install-rosetta" >&2; exit 1; }
root=${ROOT:-$HOME/.dotnet-x64}
version=$(dotnet --list-runtimes | awk '/^Microsoft.NETCore.App 11\./ { v = $2 } END { print v }')
[ -n "$version" ] || { echo "no .NET 11 runtime" >&2; exit 1; }
if [ ! -d "$root/shared/Microsoft.NETCore.App/$version" ]; then
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  url=https://builds.dotnet.microsoft.com/dotnet
  curl -fsSL -o "$tmp/runtime.tar.gz" "$url/Runtime/$version/dotnet-runtime-$version-osx-x64.tar.gz"
  # The hash Microsoft publishes for this file.
  curl -fsSL "$url/release-metadata/11.0/releases.json" | python3 -I -c '
import json, sys
print(next(f["hash"].lower() for r in json.load(sys.stdin)["releases"] if (r.get("runtime") or {}).get("version") == sys.argv[1]
    for f in r["runtime"]["files"] if f["name"] == "dotnet-runtime-osx-x64.tar.gz"), sys.argv[2], sep="  ")
' "$version" "$tmp/runtime.tar.gz" | shasum -a 512 -c - >&2
  mkdir -p "$root"
  tar -xzf "$tmp/runtime.tar.gz" -C "$root"
fi
echo "$root/dotnet"
