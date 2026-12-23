# The lumen benchmarks

The benchmark programs of the [lumen](https://github.com/lucid-softworks/lumen)
JavaScript engine (MIT, `LICENSE`; commit 94d5b174), run on V8Sharp and on
real V8. lumen itself is not built, run or compared with.

`scripts/` and `benches/` are lumen's `scripts/bench-*.js` and
`crates/lumen/benches/**/*.js`, unmodified. The third-party code they and the
published suites need is fetched, pinned and hash-checked:

```bash
tools/V8Sharp.Bench/lumen/fetch-lumen-inputs.sh       # -> dotnet/artifacts/lumen
tools/V8Sharp.Bench/bench-session.sh --suites lumen-warm,v8-v7 --engines v8:jit,v8sharp@artifacts/bench-r2r --runs 3
```

| suite | what it is in lumen |
|---|---|
| `lumen:<script>` | the scripts as upstream runs them: one pass in a fresh process, compilation included |
| `lumen-warm:<script>` | the same source called repeatedly in one realm; the score is the median of the passes after both engines finished compiling (the `v8sharp-benchmark` skill's warm-up rule) |
| `lumen-engine:<group>` | `engine.js`: the Rust benches with inline JavaScript (`engine.rs`, `collections.rs`, `array_elements.rs`, `jit_boundaries.rs`, `typed_array_stores.rs`, the parse stage of `internals.rs`), measured as `support/harness.rs` does |
| `v8-v7:<name>` | the V8 v7 suite of `reports/overnight` and `run-v8bench.sh` (Mozilla arewefastyet; the hashes are the ones the report records) |
| `v8-v7-warm:<name>` | the same after two unscored runs |
| `v8-v7-fork:<name>` | the ahaoboy/js-engine-benchmark copy that `bench-js-engine.mjs` uses (crypto, earley-boyer and regexp differ) |
| `ares6:<name>`, `ares6-warm:<name>` | ARES-6 (`run-ares6.sh`): first iteration, worst four, steady state; warm is the mean of 100 iterations after compiles finish |
| `web-tooling:<target>` | V8's Web Tooling Benchmark (`run-web-tooling.sh`), one target per process |
| `web-tooling-warm:<target>` | the target's function called in a loop: the median run after compiles finish (benchmark.js scores 20 single runs from a cold start, so `web-tooling` includes tiering) |
| `octane*` | `run-octane.sh`; V8Sharp.Bench already had it |

`lumen-all` is all of them except Octane. Without `:<name>` a suite runs all
its members; `V8Sharp.Bench list` prints them.

Scores are 1000 / milliseconds (operations per second for `lumen-engine`, the
suite's own score for v8-v7 and Web Tooling), so higher is better.
`Date.now()` is replaced in both engines by a clock with fractions, because
many of the timings are a few milliseconds on V8.

**Results are checked.** Nearly every script prints checksums of what it
computed. `compare` compares them with the first `v8:*` engine and lists
differences as `WRONG RESULT` (exit code 3), so these suites are also
correctness tests under load.

Not ported, because V8Sharp is an engine without a host runtime:

- the Vite build of `reports/overnight` and `bench-vite.mjs`: it needs Node
  (`fs`, `path`, `worker_threads`, native addons);
- `bench-zlib*`: Node's native zlib module;
- `crates/lumen-runtime/benches/runtime.rs`: MessageChannel, Worker,
  WebSocket, AbortSignal, `reportError`;
- `bench-aot.mjs` and the lexer, snapshot and start-up rows of the Rust
  benches: lumen's own ahead-of-time compiler and internals.
