# Plan: moving V8Sharp to its own heap

Status: approved, all stages. Stages 0 and 1 are done (by translation instead of by hand). Stages 2 and 3 meet their
speed conditions: the interpreter runs Octane 1.13x as fast as today's, and the Web Tooling programs run 2.4x as fast as on
today's engine once warm. mjsunit and test262 have no new failures under constant collection (every 5,000 and 20,000
allocations), and mjsunit none with optimization forced. Stage 4 is done. Stage 5 is under way. The checklist is in `todo.md`.

`experiments/V8Sharp.NativeHeap` showed that a JavaScript heap of our own, with x64 code generated
directly against it, runs acorn at the speed of V8's full JIT (3.4x V8Sharp today) and esprima about
15% slower than V8 (2.8x V8Sharp today), warm. This plan moves the engine to that design in stages.
Each stage ends with the test suites passing and can be the last one.

## The approach in short

1. **One source, two object layers.** The engine's code is first made independent of how values and
   objects are represented. Then a second implementation of the object layer is added behind a build
   switch. The existing engine stays the default, and stays green, until the new one is equal to it.
2. **No mixed heap.** An engine with some JavaScript objects in .NET and some in the native heap would
   need tracing across both in each direction, and would be slower than either until the last step.
3. **Data moves, metadata stays.** JavaScript data goes to the native heap. Descriptions of code and
   shapes stay C# objects, as in the experiment.

## Target design

| In the native heap | Stays managed |
|---|---|
| strings, symbols, BigInts, heap numbers, oddballs | bytecode, `ScopeInfo`, `SharedFunctionInfo`, `Script` |
| `FixedArray`, `FixedDoubleArray`, property arrays, dictionaries | descriptors and transitions of a `Map` (the map word itself is native) |
| `Context`, `Cell`, `PropertyCell` | feedback vectors, at first |
| every `JSReceiver` | the state of rare object kinds, as *companions* (below) |

- **Values** are 32 bits: a 31-bit Smi or a compressed pointer into a 4 GB cage. The cage is shared by
  all isolates of the process, as V8's is, so its base stays one `static readonly` that RyuJIT folds.
  Pages belong to one isolate. The 4 GB limit is for the process.
- **Object types** such as `JSArray` become small structs around a value. They keep the names and
  members they have today, so most code that uses them does not change.
- **Companions.** Promises, proxies, modules, generators, wasm and Temporal objects keep their fields in
  a C# object, found through an index in the native object. A companion has a `Trace` method and lives
  as long as its native owner. Cycles through it are collected, because marking goes through it.
- **Collector**: the experiment's. Conservative stack scanning, pinned pages kept young, a
  scavenger, non-moving mark-sweep.

## What the engine contains today

`src/V8Sharp` is about 193,000 lines. What matters for the move (lines matching a pattern, so approximate):

| Pattern | Count | What it becomes |
|---|---|---|
| uses of `JSValue` | about 7,500 lines | unchanged in most places |
| generic types over heap types (`Foo<JSObject>`) | 956 | checked one by one; many go |
| `ReferenceEquals` | 703 | value equality |
| nullable heap references (`Map?`) | 702 | a null value of the struct |
| `virtual`, `abstract`, `override` | 614, of which 333 in `Objects/` | switches on the instance type for native types |
| casts to heap types | 400 | checked conversions |
| `Unsafe.As` | 271 | unchecked conversions |
| `new` of a heap type | about 180 | factory methods |
| `is` / `as` on heap types | 98 | instance type checks |
| fields of C# objects that hold values | about 240, of which 158 in `Objects/` | native fields, companions or registered roots |
| `JSValue[]` | 245 | register stack, native arrays or registered roots |

By area: `Objects` 39k lines, `Builtins` 34k, `Maglev` 28k, `Interpreter` 28k, `Wasm` 10k, `Baseline`
8k, `Runtime` 6k, `AsmJs` 5k, `IC` 5k. The parser, the regular expression compiler, number conversion and
the wasm decoder (139k lines in other projects) hold no JavaScript values, apart from strings that they receive.

## The main risk: values the collector cannot see

The stack scan finds values in registers, locals and `stackalloc`. It does **not** find a value held only in:

- a field or element of a C# object (`List<JSValue>`, `JSValue[]`, a cache);
- a closure or a lambda's captured variable;
- an `async` or iterator state machine;
- an object owned by another thread, such as a compile job.

Such a value compiles and passes tests, and then corrupts memory when a collection happens at the
wrong moment. Reviewing for it by eye is not enough, so the plan relies on three things:

1. **An analyzer that fails the build** on a value-holding field in any type not marked as traced, on
   capturing one in a lambda, and on one that lives across `await` or `yield`.
2. **A stress mode** that collects on every Nth allocation, verifies the heap, and overwrites freed
   memory. The suites run in it, not only the unit tests.
3. **Registered roots** as the only other way to keep a value: disposable, per isolate, checked for leaks.

## Stages

The size of a stage is the code it touches, not an estimate of time.

### Stage 0: pilot

Test the assumption everything else rests on: that engine code can compile against the new object layer
nearly unchanged. Under `experiments/`, define the new layer for strings, arrays, plain objects, maps and
functions. Then build unmodified copies of `Builtins/` for `Array`, `String` and `Object` against it, with
what they need from `LookupIterator` and `Elements`.

- **Done when** those built-ins run their mjsunit directories on the new heap, under stress.
- **Measure** how many lines had to change, and array and string built-ins against today's engine.
- **Stop or rethink if** more than one line in ten had to change by hand, or those built-ins are slower
  than today.

**Result: passed, by a different route.** Instead of three built-ins,
`tools/V8Sharp.NativeTranslator` turns all of `src/V8Sharp` and the shell into code for the native heap, using
the compiler's own type information. Heap classes become 32-bit references with generated layouts,
constructors, type numbers and dispatch. The runtime under it (heap, collector, arrays, values) is written by
hand in `src/V8Sharp.Native`.

- **Hand work:** 195,000 lines translate without a compile error, with a handful of edits in the engine's source.
- **Values** are 32 bits; arrays, strings and objects are in the native heap.
- **Collector:** mark-sweep, non-moving, with conservative stack scanning. Marking and sweeping run on up to four
  threads. Roots in C# (statics, fields, lambdas) are found through generated tracing code and reflection.
- **Speed** of the interpreter on Octane: 1.13x today's, 47% of V8 `--jitless`. Slower only on number-heavy code (navier-stokes 0.56x).
- **Cycles** through both heaps (an object, its .NET part, and back) are found by full collections (`Cycles.cs`).

To build and test it: `dotnet build -c Release src/V8Sharp.Native`, then
`dotnet build -c Release tools/V8Sharp.TestRunner.Native -o <dir>` and run it with
`V8SHARP_TESTS_PER_WORKER=25`.

### Stage 1: make the engine independent of the representation

**Replaced by the translator.** Editing the engine by hand would be slower and less safe than translating it:
with structs, `ReferenceEquals(a, b)` is always false and `x is { } y` always true, without an error.
So the second layer is generated from the engine's source at build time. The engine's source changes
only where the translator has no rule, and today's engine keeps compiling from the same files. The analyzer's
job (values the collector cannot see) is done by the translator, which generates the tracing for every type
that can hold a value, and by the stress runs. The original text follows.

In the engine itself, with today's objects underneath. Factories instead of `new`, conversions instead of
casts, instance-type switches instead of virtual calls, no value-holding fields outside traced types. The
analyzer comes first, as warnings, and becomes errors folder by folder.

- **Touches** `Objects`, `Builtins`, `Runtime`, `IC`, `Json`, `Init`, in small commits that can be merged to main.
- **Done when** the analyzer is clean, all suites are unchanged, and Octane and Web Tooling are within noise.
- **Worth keeping alone?** Partly: the code is cleaner, but not faster.

### Stage 2: the second object layer, interpreter only

The native heap and object layer behind the build switch `V8SHARP_NATIVE_HEAP`. JIT tiers, wasm and
asm.js are compiled out of this configuration. The dispatch loop and the inline caches are written for
the new layout, because they depend on it directly.

- **Done when** mjsunit and test262 give today's results, apart from wasm and tests that need a JIT tier,
  also in stress mode at a collection every few hundred allocations.
- **Measure** against today's interpreter and V8 `--jitless`.
- **Stop if** it is not faster than today's interpreter. Objects and allocation are where the gain comes
  from, and it must show here before any compiler work.

### Stage 3: the compiler

The experiment's compiler, extended to the whole language and fed from the engine's real feedback:
try/catch in compiled code, on-stack replacement, generators, accessors, int32 and double values, polymorphic
inlining, compiling on a background thread. The graph building and optimizations of today's `Maglev/` are
reused where they do not assume IL.

- **Background compiling** needs the compiler to read the heap while JavaScript changes it. Everything it
  reads is copied on the main thread first, as V8's heap broker does.
- **Done when** the suites also pass with optimization forced, and the 18 Web Tooling programs and Octane run.
- **Expected** 60 to 80% of V8's full JIT, warm, on programs like acorn. Less where built-ins dominate.
- **Stop if** Web Tooling as a whole is below 2x today's engine.

**Where it stands.** `src/V8Sharp.Native/Machine` generates x64 and arm64 code from today's Maglev graphs, on a background thread,
with V8's stub cache, the small built-ins and the regular expressions in machine code too. There is no baseline
tier. The engine is meant to ship compiled ahead of time (`PublishAot`), with a recorded profile (`engine.mibc`).
All 18 Web Tooling programs, one round on Linux x64, geometric means:

| | against today's engine | against V8's full JIT |
|---|---|---|
| loading | 1.75x | 37% |
| first pass | 2.35x | 40% |
| first ten passes | 2.37x | 39% |
| warm, median pass | 2.43x | 41% |

Weakest against V8: chai (17%), lebab (20%), coffeescript (24%), babel-minify and source-map (30%).
Best: acorn and espree (75%), typescript (62%).

### Stage 4: the rest of the engine

WebAssembly and asm.js (memories stay managed; only references and the calls between JavaScript and wasm
change), `ArrayBuffer`, weak collections, `WeakRef` and `FinalizationRegistry` (today about 50 uses of
.NET weak references, all replaced by the collector's own), serialization, workers.

- **Done when** every suite that passes today passes on the new engine.

**Where it stands.** On the native engine pass: `V8Sharp.Tests` (without the tests listed, with reasons, in
`tests/V8Sharp.Native.Tests/not-applicable.txt`), `V8Sharp.Wasm.Tests`, `V8Sharp.AsmJs.Tests`, `V8Sharp.Conformance.Tests`, `V8Sharp.Lumen.Tests`,
and the `message`, `webkit` and `mjsunit` suites, apart from five mjsunit tests that assert the baseline tier. Several
isolates run at once, each on its thread, and give everything back on `Deinit`. The program compiled
ahead of time passes `mjsunit`, `message`, `webkit` and `test262` too. It can't make IL, so there WebAssembly and asm.js become
machine code directly (`src/V8Sharp.Native/Machine/Wasm`). Functions with references, SIMD, exception handlers, tail calls,
atomics or other memories than one of 32 bits stay interpreted in it.

### Stage 5: hosts and platforms

- **Host API.** A C# program cannot keep a raw value, because the collector would not see it. It gets a
  handle, scoped or persistent. This breaks existing host code. The shell, the test runner and the
  benchmark tool move first and show what the API needs.
- **Platforms.** Full test runs and tuning on every target below. The portable design itself is not left to
  this stage (see "Platforms").
- **Done when** each supported platform passes the suites.

**Where it stands.** The host API is `src/V8Sharp/Hosting` (`docs/hosting.md`): handles, no engine types, the same code on both
engines. There was none before; the test runner and the shell reach into the engine and are compiled with it. The unit tests
pass on all six platforms. mjsunit, message, webkit (on .NET's JIT and compiled ahead of time) and test262 pass on Linux and
Windows, on x64 and arm64, and on macOS on arm64. On macOS on x64, test262 and mjsunit pass on .NET's compiler (two slow tests need a longer time limit there). Open: the ahead-of-time program there, which Apple's linker refused ("unaligned pointer(s)", from a packed structure in .NET's own library; `-no_fixup_chains` in Directory.Build.props is the fix to confirm).

### Stage 6: switch

The new engine becomes the default. The old object layer, the IL tiers and the build switch are removed
after one release in which both can be selected.

**Where it stands.** It is the default on this branch. `dotnet build src/V8Sharp.Native` generates and builds it, the solution
includes it, and programs reference `$(V8SharpEngineProject)`, which `-p:V8SharpEngine=managed` points at today's engine.
`V8Sharp.Bench` is such a program. What is left is the release itself, and after it the removal. The unit tests are compiled
against the engine's source, so `dotnet test` stays on today's engine until then, and `run.sh` translates them for the new one.

## Platforms

Decided: Linux, Windows and macOS, each on x64 and arm64. What that asks of the earlier stages:

| Part | Needed per platform | From stage |
|---|---|---|
| Reserving the cage, committing and releasing pages | `mmap` or `VirtualAlloc`; page size from the OS (16 KB on Apple silicon) | 0 |
| Stack bounds of the current thread | pthread calls, or `GetCurrentThreadStackLimits` | 0 |
| Spilling registers for the stack scan | a few instructions each for x64 System V, x64 Windows and arm64 | 0 |
| Executable memory | `MAP_JIT` and per-thread write protection on Apple silicon; instruction cache flush on arm64 | 2 |
| Compiler backend | x64 (both calling conventions) and arm64, behind one macro-assembler interface | 3 |

- The interpreter is C# and runs everywhere. A platform without a finished compiler backend uses it.
- Sharing values with a compiler thread uses acquire and release operations. Code that only works because
  of x64's memory order is a bug.
- `V8Sharp.Codegen/Platform.cs` has the first four rows for all six targets.
- `.github/workflows/v8sharp-platforms.yml` runs the experiment, scripts under constant collection, the compiler, maglev and
  regexp directories of mjsunit, and the unit tests of both engines, on all six targets, on every push to this branch.
  On Windows, tests that compare with real V8 are left out, because ClearScript's Windows library cannot set V8's flags and
  has none for arm64.
- The first run found two bugs in today's engine, both fixed: compiled code on arm64 gave 2147483647
  where a sum had to wrap around (`.NET` conversions saturate there), and a call through thousands of
  nested bound functions overflowed the native stack on Windows.

## Rules for every stage

- The default build is today's engine until stage 6, and main stays releasable.
- No stage starts before the one before it meets its "done when". A missed stop condition is reported, not
  worked around.
- Work is merged to main in small pull requests, not kept on a long-lived branch.
- Every bug found by stress or by a new program gets a test, as `js/values.js` and `js/exits.js` did.
- Speed is measured as in the `v8sharp-benchmark` skill, V8 and both engines in one session.

## What changes for the project

- **Safe C# ends in the core.** Rule 5 in `CLAUDE.md` becomes: unsafe code only in the heap, the object
  layer and the code generator, all of it behind the struct types. A bug there can corrupt memory instead
  of throwing an exception. Scripts from untrusted sources get a larger attack surface than today.
- **Two object layers** have to be maintained from stage 2 to stage 6. Each engine fix is checked on both.
- **Memory** is limited to 4 GB of JavaScript objects per process. Array buffers and wasm memories do not count.

## Decisions

All stages were approved together, which accepts unsafe code in the core and two object layers until stage 6.
The platforms are decided (above). Still open, before stage 5: who uses the host API today?

## What is not known yet

- Both full programs tried so far are parsers. Stage 0 adds built-ins. Stage 3 is the first real test of the rest.
- Conservative scanning can keep dead objects alive. In the experiment pages were pinned often, without
  visible harm, but no long-running program has been tried.
- The first pass is slow in the experiment (1.0 s for acorn), because it compiles on the main thread and its
  own C# is not precompiled. Background compiling should help. By how much is unmeasured.
