#!/usr/bin/env python3
"""probe_hot.py <perf-PID.map> <listing with code bytes> <ips>: which instructions a sampled process spent its time in.

ips holds one sampled address a line (perf script -F ip). Prints the methods with 3 % of the samples or more and, in
each, the instructions with 0.6 % or more, two instructions around them."""
import bisect, collections, re, sys

maps, listing, ips = sys.argv[1:4]
code = []
for line in open(maps, errors="replace"):
    p = line.rstrip("\n").split(" ", 2)
    if len(p) == 3:
        code.append((int(p[0], 16), int(p[1], 16), p[2]))
code.sort()
starts = [c[0] for c in code]
hits, total = collections.defaultdict(collections.Counter), 0
for line in open(ips):
    line = line.strip()
    if not line:
        continue
    total += 1
    ip = int(line, 16)
    # Of two methods at one address (code that was freed and used again) the later line of the map is the live one.
    i = bisect.bisect_right(starts, ip) - 1
    if i >= 0 and ip < code[i][0] + code[i][1]:
        hits[code[i]][ip - code[i][0]] += 1

methods, name, body, at = [], None, [], 0
for line in open(listing, errors="replace"):
    m = re.match(r"; Assembly listing for method (.*) \((.*)\)$", line)
    if m:
        name, body, at = m[1], [], 0
    elif line.startswith("; Total bytes of code") and name:
        methods.append((name, int(line.split()[-1]), body))
        name = None
    elif name:
        m = re.match(r"G_M\w+:\s+;; offset=0x([0-9A-F]+)", line)
        if m:
            at = int(m[1], 16)
            continue
        m = re.match(r"\s{3,}([0-9A-F]{2,})\s+(\S.*)$", line)
        if m:
            body.append((at, m[2].rstrip()))
            at += len(m[1]) // 2

for (start, size, title), counts in sorted(hits.items(), key=lambda h: -sum(h[1].values())):
    share = sum(counts.values()) / total
    if share < 0.03:
        break
    print(f"METHOD {share:6.1%}  {title[:200]}")
    short = re.split(r"::", re.sub(r"\[[^\]]*\]$", "", title))[-1].split("(")[0]
    found = [m for m in methods if 0 <= size - m[1] < 32 and short in m[0]]
    if not found:
        print("   (no listing)", size, short)
        continue
    body = found[-1][2]
    offsets = [o for o, _ in body]
    per = collections.Counter()
    for offset, n in counts.items():
        per[bisect.bisect_right(offsets, offset) - 1] += n
    show = {j for i, n in per.items() if n / total >= 0.006 for j in range(i - 2, i + 2)}
    last = None
    for j in sorted(k for k in show if 0 <= k < len(body)):
        if last is not None and j != last + 1:
            print("          ...")
        last = j
        print(f"   {per[j] / total:6.1%}  {body[j][0]:5x}  {body[j][1][:110]}")
