#!/usr/bin/env python3
"""Splits a `dotnet test --list-tests` listing (stdin) into N chunks of whole test classes, balanced by test count.
Prints one xUnit filter per line (`FullyQualifiedName~A|FullyQualifiedName~B`), so tools/regress.sh can run and record a long test project in short steps.
Every listed test lands in exactly one chunk; usage: test_chunks.py N < listing"""
import sys, re, collections
n = int(sys.argv[1])
count = collections.Counter()
for line in sys.stdin:
    m = re.match(r'^\s{4}([A-Za-z_][\w.]*)', line.rstrip('\n'))
    if m and '.' in m.group(1):
        count[m.group(1).rsplit('.', 1)[0]] += 1
chunks = [[0, []] for _ in range(n)]
for cls, c in sorted(count.items(), key=lambda kv: -kv[1]):
    k = min(range(n), key=lambda i: chunks[i][0]); chunks[k][0] += c; chunks[k][1].append(cls)
for total, classes in chunks:
    if classes: print('|'.join('FullyQualifiedName~' + c for c in sorted(classes)))
print(f'# {sum(count.values())} tests in {len(count)} classes', file=sys.stderr)
