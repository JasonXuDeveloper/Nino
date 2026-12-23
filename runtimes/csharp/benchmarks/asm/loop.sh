#!/usr/bin/env bash
# Times and samples single benchmark methods of two commits on this machine (Linux with perf, root or
# perf_event_paranoid <= 1), one process per side, alternating: where BenchmarkDotNet's child processes hide the code.
#
#   runtimes/csharp/benchmarks/asm/loop.sh <base> <head> <Class.Method>...
#
# ROUNDS=3 (0: no timing), PERF=1 (0: no sampling), WORK=/tmp/nino-loop (worktrees and samples, kept between runs).
# PADS="0 8 16 24 32 40 48 56": time each side with its fixtures moved by that many bytes, to tell the data's place in
# a cache line from the code (default 0).
# Prints best and median per run, then each side's methods by share. Both sides build head's benchmark project.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
base=$(git rev-parse "$1^{commit}") head=$(git rev-parse "$2^{commit}"); shift 2
work=${WORK:-/tmp/nino-loop} project=runtimes/csharp/benchmarks/Nino.Benchmark
here=$PWD/runtimes/csharp/benchmarks/asm/loop
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
mkdir -p "$work"
quiet() { "$@" > "$work/build.log" 2>&1 || { tail -20 "$work/build.log"; exit 1; }; }
quiet dotnet build -c Release "$here" -o "$work/host" -nologo

if [ "$(cat "$work/built" 2>/dev/null)" != "$base $head" ]; then
  rm -f "$work/built"
  for side in base head; do
    git worktree remove --force "$work/$side" 2>/dev/null || true
    rm -rf "${work:?}/$side"; git worktree prune
    git worktree add -q --detach "$work/$side" "${!side}"
  done
  rm -rf "$work/base/$project"; cp -r "$work/head/$project" "$work/base/$project"
  for side in base head; do quiet dotnet build -c Release "$work/$side/$project" -v q -nologo; done
  echo "$base $head" > "$work/built"
fi

run() { # side class method seconds
  local dll; dll=$(ls "$work/$1/$project"/bin/Release/net*/Nino.Benchmark.dll | sort -V | tail -1)
  dotnet exec --additionalprobingpath ~/.nuget/packages "$work/host/loop.dll" "$dll" "$2" "$3" "$4"
}

for name in "$@"; do
  class=${name%%.*} method=${name#*.}; echo "##### $name"
  for ((i = 0; i < ${ROUNDS:-3}; i++)); do
    for pad in ${PADS:-0}; do
      for side in base head; do echo "$side $(PAD=$pad run $side "$class" "$method" 6 | tail -1)${PADS:+ pad $pad}"; done
    done
  done
  [ "${PERF:-1}" = 1 ] || continue
  for side in base head; do
    # Without W^X the JIT's code is anonymous memory, which perf resolves through /tmp/perf-<pid>.map; with it every
    # sample shows as a bare address.
    out=$work/$side-$method; : > "$out.txt"
    DOTNET_EnableWriteXorExecute=0 DOTNET_PerfMapEnabled=3 DOTNET_PerfMapShowOptimizationTiers=1 \
      run $side "$class" "$method" 14 > "$out.txt" 2>&1 &
    for ((i = 0; i < 100; i++)); do grep -q WARM "$out.txt" && break; sleep 0.2; done
    pid=$(awk '/WARM/{print $2}' "$out.txt")
    [ -n "$pid" ] || { cat "$out.txt"; wait; continue; }
    perf record -q -F 1999 -p "$pid" -o "$out.data" -- sleep 8 2>/dev/null
    echo "--- $side"
    perf report -q -i "$out.data" --sort symbol --percent-limit 1 --stdio 2>/dev/null | grep -v '^$' | head -20 | cut -c1-230
    wait; cp "/tmp/perf-$pid.map" "$out.map"
  done
done
