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
  known maps and fields, polymorphic access, inlining, and deoptimization through frame tables (`Jit.cs`).
  Every call site has a table entry for the frame after the call. Exceptions unwind through it, and
  when an assumption changes, frames on the stack are deoptimized lazily by replacing their return addresses.
- **Stubs** (`Stubs.cs`): machine code for megamorphic loads and stores, `===`, `slice`, `charCodeAt`
  and `RegExp.prototype.test`, which call into C# only when the fast path does not apply.
- **Regular expressions** (`RegExpAssembler.cs`): V8Sharp's irregexp compiler with an x64 backend.

## Run

    dotnet run -c Release -- --jit --runs 200 js/tree.js

`--stress N` collects on every Nth allocation and verifies the heap after each run, `--major`
makes one in eight of those a full collection, `--nursery MB` sets the nursery size, `--trace`
logs compiles and deopts (and appends code addresses to `nh.map`). Building with
`-p:DefineConstants=COUNT` prints how often compiled code calls into C#.

## Programs

- `js/tree.js`, `js/tokens.js`: the first two programs, a syntax tree and acorn's tokenizer (with its
  keyword regular expression replaced by a table).
- acorn and esprima, unmodified, doing what the Web Tooling Benchmark does with them. They are not in
  the repository: `js/make-acorn.py` and `js/make-esprima.py` build them from a checkout of it.
- `js/exits.js` (exceptions, lazy deoptimization, stack overflow), `js/values.js` (equality, constants,
  growing objects): tests whose results were checked against Node. `js/endless.js` is for `--terminate MS`.

## Result

Median ms per run over the second half of the runs (50 for acorn and esprima, 200 for the others),
two rounds, one session, V8 14.7:

| | V8 full JIT | V8Sharp today | this | vs V8Sharp |
|---|---|---|---|---|
| acorn | 63.8, 66.0 | 215, 210 | 61.4, 63.4 | 3.4x |
| esprima | 78.8, 66.1 | 227, 233 | 83.1, 83.1 | 2.8x |
| `tree.js` | 4.47, 3.93 | 11.9, 11.0 | 1.71, 1.79 | 6.5x |
| `tokens.js` | 1.40, 1.54 | 6.85, 6.88 | 2.36, 2.21 | 3.0x |

The first pass is slow: about 1.0 s for acorn and 0.75 s for esprima.

All programs give V8's results, also with a collection on every allocation (the small ones), on every
37th (acorn, esprima) and with frequent full collections.

## What it leaves out

These make it faster than a full engine would be, or hide work that remains:

- No getters, setters, proxies, generators, property attributes or wrapper objects, and only the
  built-ins these programs use. Anything else throws `NotSupportedException`.
- Catch blocks run in the interpreter; there is no on-stack replacement.
- Single-threaded and blocking: compiling happens on the main thread, so a first pass is slow.
- x64 on Linux only.

These make it slower than it could be: values are always tagged (no int32 or double
representations), polymorphic calls are not inlined, and the scavenger promotes every survivor.

Both full programs are parsers. Other kinds of program have not been tried.
