# V8Sharp.Bench

Runs the same JavaScript workloads on V8Sharp and on the real V8 (the oracle,
V8 14.7 through ClearScript), one process per measurement, and prints scores
(higher is better) side by side.

```bash
tools/V8Sharp.Bench/fetch-octane.sh                      # Octane 2.0 -> dotnet/artifacts/octane
dotnet build -c Release tools/V8Sharp.Bench
dotnet tools/V8Sharp.Bench/bin/Release/net11.0/V8Sharp.Bench.dll list
dotnet tools/V8Sharp.Bench/bin/Release/net11.0/V8Sharp.Bench.dll compare \
    --suites octane:richards,perf:Operators --engines v8:jit,v8:jitless,v8sharp --runs 3
```

Engines: `v8:jit` (V8 as shipped), `v8:maglev` (`--no-turbofan`),
`v8:sparkplug` (`--no-maglev --no-turbofan`), `v8:jitless` (`--jitless`,
Ignition only), and V8Sharp in-process: `v8sharp` (its defaults),
`v8sharp:jitless` (the interpreter only), `v8sharp:sparkplug` (`--sparkplug
--no-maglev`: Ignition + baseline IL), `v8sharp:maglev` (`--sparkplug
--maglev`: + the optimizing tier), `v8sharp:maglev-only` (`--no-sparkplug
--maglev`) and `v8sharp:always-sparkplug`; the tier modes name the same
configuration as the oracle's whatever the defaults are. `V8SHARP_BENCH_FLAGS`
adds V8 flags to the v8sharp runs. Suites: `octane` (all), `octane:<name>`,
`perf:<dir>` for a directory of `test/js-perf-test`, and `micro:<name>` /
`micro:all` for the interpreter micro-benchmarks in `micro/` (property
access, calls, closures, construction, arrays, arithmetic, string
concatenation; calls per second). Raw results go to `dotnet/artifacts/bench/`.

`lumen`, `lumen-warm`, `lumen-engine`, `v8-v7`, `ares6` and `web-tooling` are
the benchmark programs of the lumen engine, with their results checked against
V8's: see `lumen/README.md`.

## Comparing builds, publishes and the shell

- `<engine>@<dir>` runs a measurement with the V8Sharp.Bench build in `<dir>`
  (an older revision's `bin/`, or a publish), so old and new builds are
  compared in one run: `--engines v8sharp@artifacts/old,v8sharp@artifacts/new,v8:jitless`.
  Runs are the outer loop, so the engines are interleaved and load changes
  on a shared machine hit every column alike. Copy a build out of `bin/`
  before rebuilding (a build found outside the tree locates `dotnet/` through
  `V8SHARP_BENCH_ROOT` or the working directory).
- `d8sharp[:mode]@<dir>` runs the `d8sharp` shell built or published in `<dir>`
  as its own process, with the files and the driver on its command line.
- `octane-cpu` / `octane-cpu:<name>`: Octane's deterministic mode with the
  iteration counts divided by `V8SHARP_BENCH_SCALE` (default 50), scored as
  1e6 / CPU milliseconds of the thread that runs the benchmark
  (`/proc/thread-self/schedstat`); `<name>.process` is the same for the whole
  process (start-up, the JIT's background threads, GC). On a loaded machine
  the thread's CPU time varies far less than Octane's wall-clock score; use it
  for A/B of V8Sharp builds, and the wall-clock `octane` suites against V8.

**Which engine.** `V8Sharp.Bench` is built with the native engine, the default, or with the managed one
(`-p:V8SharpEngine=managed`, output in `bin/managed`). Its `v8sharp` engine is the one it was built with. Measure the native engine
in the form it ships in, one program compiled ahead of time, through its shell:

```bash
dotnet publish -c Release src/V8Sharp.Native -r linux-x64 -p:PublishAot=true -o artifacts/aot
dotnet tools/V8Sharp.Bench/bin/Release/net11.0/V8Sharp.Bench.dll compare --suites octane \
    --engines d8sharp@artifacts/aot,v8:jit --runs 3
```

What follows about ReadyToRun and the tiers is about the managed engine.

**Measure start-up-sensitive runs against a publish, not `bin/`.** From
`bin/`, every engine method is compiled by the JIT at tier 0 on first use
(the bootstrapper, parser, interpreter), which is most of a short run: a
plain `d8sharp -e 'print(1)'` takes about 340 ms, 140 ms published with
ReadyToRun and 110 ms ReadyToRun composite self-contained. Both
`V8Sharp.D8` and `V8Sharp.Bench` publish ReadyToRun when given a runtime:

```bash
dotnet publish -c Release src/V8Sharp.D8 -r linux-x64 --self-contained false -o artifacts/d8-r2r
dotnet publish -c Release tools/V8Sharp.Bench -r linux-x64 --self-contained false -o artifacts/bench-r2r
dotnet tools/V8Sharp.Bench/bin/Release/net11.0/V8Sharp.Bench.dll compare --suites octane \
    --engines v8sharp@artifacts/bench-r2r,d8sharp@artifacts/d8-r2r,v8:jitless --runs 3
```

Measurements use a self-contained ReadyToRun composite publish, which removes
most tier-0 compiles of the engine's own 12000-15000 methods from a run (3-6.5 s
of compile time per CodeLoad or PdfJS process from `bin/`):

```bash
dotnet publish -c Release tools/V8Sharp.Bench -r linux-x64 --self-contained true -o artifacts/bench-r2r
dotnet publish -c Release src/V8Sharp.D8 -r linux-x64 --self-contained true -o artifacts/d8-r2r
```

**No runtime tuning.** The engine is measured as a normal application would
run it: .NET's default tiering and background server GC
(`Directory.Build.props`), no `DOTNET_*` variable, write-barrier choice or
large-object threshold. Numbers from sessions before this rule (tiered PGO off,
no call-counting delay, `DOTNET_GCWriteBarrier=3`, a 2 MB large-object
threshold) are not comparable. `V8SHARP_BENCH_GCTRACE=1` prints the
collections of the measured runs by generation, with pause, promoted bytes
and the gen-2 type/reason; every octane-steady child prints an `@gc` line.

The yardsticks: phase 1 (interpreter) is measured against `v8:jitless`,
the baseline IL tier against `v8:sparkplug`, the optimizing tier against
`v8:maglev` and `v8:jit`.

First oracle baseline (4-core container, one run):

| benchmark | v8:jit | v8:sparkplug | v8:jitless |
|---|---|---|---|
| Richards | 36185 | 1786 | 1340 |
| DeltaBlue | 73179 | 1798 | 1515 |
| Crypto | 35001 | 1716 | 1227 |

Known limitation: `--jitless` in the ClearScript build sometimes crashes
(SIGSEGV) on Octane richards/crypto; rerun, or use `--runs 3` and read the
successful runs.
