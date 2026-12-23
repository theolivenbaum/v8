# The JavaScript of lumen's tests

[lumen](https://github.com/lucid-softworks/lumen) is a JavaScript engine in Rust. Its test
suite is about 1,560 Rust functions, most of which hand JavaScript to the engine. This
project runs that JavaScript through V8Sharp and through real V8 (`V8Sharp.Oracle`) and
compares the two. V8 decides; the value a lumen test expects is only a cross-check.
Lumen itself is neither built nor run.

- `corpus/corpus.jsonl`: one entry per session (one engine instance: scripts and modules run
  one after another in one realm). `id` is `crate/file::test#index`, `line` the line of the
  test function, `from` how it was read: `evaluated` (what the Rust body hands to the engine),
  `literal` (a string of the test the evaluator found no use for) or `restated` (a test
  written against a Rust interface, put in JavaScript by hand in `extract/manual.py`).
  A step is a `script`, a `module` or a `regexp`; `expected` is lumen's expectation where the
  test states one. `{"file":"x"}` inside a source stands for `corpus/files/x`.
- `corpus/coverage.tsv`: every `#[test]` of lumen, with what became of it.
- `corpus/files/`: libraries lumen's tests download (V8 benchmark suite 7, BSD).
- Source: commit `94d5b174edd56d145715792f61698bd920989981`, MIT, `corpus/LICENSE-LUMEN`.

Regenerate with `python3 -I extract/extract.py --lumen <checkout>`; it prints the table:

| crate | taken | restated by hand | internals only | host API | total |
|---|---|---|---|---|---|
| lumen (the engine) | 1383 | 0 | 179 | 0 | 1562 |
| lumen-cli | 22 | 0 | 0 | 155 | 177 |
| lumen-runtime | 5 | 0 | 0 | 349 | 354 |
| lumen-web | 0 | 4 | 0 | 29 | 33 |
| lumen-fs, -host, -node, -repl, -timers, -tls, -typescript | 0 | 0 | 0 | 114 | 114 |
| total | 1410 | 4 | 179 | 647 | 2240 |

"Internals only" tests build Rust data structures and contain no JavaScript. "Host API"
tests are about Node, Bun, web, command-line or TypeScript features, which V8 does not have.

## Running it

`dotnet test -c Release tests/V8Sharp.Lumen.Tests` runs every session in one of the five
configurations (they take turns: default, `--jitless`, `--always-sparkplug`, and Maglev
after 4 calls with the IL and with the native backend), lumen's `scripts/check-js-*` output
comparisons (`corpus/scripts/`), the regression programs and 50 generated ones.

- `V8SHARP_LUMEN_FULL=1`: every session in every configuration, the long pipelines, 2000 programs.
- `V8SHARP_LUMEN_JOBS`: sessions at a time (default: half of the processors).
- `V8SHARP_FUZZ_SEED`, `V8SHARP_FUZZ_COUNT`: which generated programs.

What is compared: the completion value or the thrown error (serialized, with name and
message), `print`/`console.log` output, and unhandled rejections. `corpus/expectations.tsv`
lists the sessions known to differ from the oracle, each with the reason. For those the
configurations must still agree with each other, and a session that agrees with V8 again
fails until its line is removed.

`tools/V8Sharp.Diff` is the same from the command line:

```bash
dotnet run -c Release --project tools/V8Sharp.Diff -- corpus tests/V8Sharp.Lumen.Tests/corpus --filter for_in
dotnet run -c Release --project tools/V8Sharp.Diff -- fuzz --minutes 10 --seed 1000 --save /tmp/found
dotnet run -c Release --project tools/V8Sharp.Diff -- run file.js
```

It also prints where V8 disagrees with the value a lumen test expects.

The generator (`ProgramGenerator.cs`) is a port of lumen's `crates/lumen-difftest`, seed for
seed. Its programs call each function a few times at top level; the second shape,
`Function`, is ours: the same program as a function body that is called repeatedly, so that
it reaches the optimizing tier. `regressions/` holds minimized programs that once differed.
