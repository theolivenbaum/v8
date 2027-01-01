# Native heap experiment

A standalone slice of one question: how much faster would V8Sharp be if JavaScript
objects lived in a heap of our own, laid out like V8's, with machine code generated
directly against it, instead of in .NET objects compiled through IL?

It is not part of the engine and nothing references it. It uses V8Sharp's parser,
bytecode generator and x64 assembler. This project alone turns on unsafe code.

## Design

- **Heap** (`Heap.cs`): a 4 GB cage, 32-bit tagged values (31-bit Smis), 256 KB pages,
  bump allocation in a 16 MB nursery, remembered-slot bitmaps, a scavenger that promotes
  all survivors, and a non-moving mark-sweep old space.
- **Roots**: the stack is scanned conservatively. An object found there is pinned. Its page
  is set aside and stays young (V8's quarantined pages), so neither C# nor generated code
  needs handles or stack maps.
- **Interpreter** (`Interpreter.cs`): Ignition bytecode, collecting feedback.
- **Compiler** (`Graph.cs`, `RegisterAllocator.cs`, `CodeGenerator.cs`): a small Maglev. It has
  known maps and fields, inlining, and deoptimization through frame tables (`Jit.cs`).

## Run

    dotnet run -c Release -- --jit --runs 200 js/tree.js

`--stress N` collects on every Nth allocation and verifies the heap after each run, `--major`
makes one in eight of those a full collection, `--nursery MB` sets the nursery size, `--trace`
logs compiles and deopts (and appends code addresses to `nh.map`). Building with
`-p:DefineConstants=COUNT` prints how often compiled code calls into C#.

## Result

The bar set beforehand: at least 2.5x faster than V8Sharp today on both programs, with equal
results, and correct while collecting constantly. It was met.

Median ms per run over the last 100 of 200 runs, two rounds, one session, V8 14.7:

| | V8 full JIT | V8Sharp today | this | vs V8Sharp |
|---|---|---|---|---|
| `tree.js`: build a syntax tree and walk it | 3.99, 4.16 | 12.84, 13.09 | 2.19, 2.11 | about 6x |
| `tokens.js`: acorn's tokenizer | 1.45, 1.51 | 7.38, 7.06 | 2.43, 2.47 | about 2.9x |

This prints the median over all runs, warm-up included; the other two columns take the last 100.

Results stay correct with a collection on every allocation (`--stress 1`, also with a 1 MB
nursery) and with frequent full collections (`--stress 101 --major`).

## What it leaves out

These make it faster than a full engine would be, or hide work that remains:

- No regular expressions: `tokens.js` replaces acorn's keyword regex with a table lookup.
- No try/catch, getters, proxies, generators, interrupts or stack-overflow checks in compiled code.
- No lazy deoptimization: changing a folded assumption while compiled code is on the stack
  throws `NotSupportedException`.
- Single-threaded and blocking: compiling happens on the main thread.
- x64 on Linux only.

These make it slower than it could be: values are always tagged (no int32 or double
representations), and polymorphic calls are not inlined.

Two small programs are not the Web Tooling suite. They show that the design works and where it
can get to on allocation-heavy parser code, not what a whole program would gain.
