# Keep the v3 libraries from a report's filters unless the shard only runs v4.
# Give a wildcard at the start of a method the two v3 library prefixes.
def v3_filters:
  [ .[] | capture("^(?<prefix>.*\\.)(?<method>[^.]*)$")
    | if (.method | startswith("*")) then .prefix + ("Nino", "MemoryPack") + .method
      elif (.method | test("^(Nino|MemoryPack)")) then .prefix + .method
      else empty end ] | unique;

[.report[] as $shard | ("x64", "arm64") as $arch
  | ($shard.filters | v3_filters) as $v3
  | {arch: $arch, shard: $shard.id, filters: $shard.filters}
    + (if $arch == "x64" and $shard.v3 != false and ($v3 | length) > 0
       then {v3: $v3} else {} end)]
