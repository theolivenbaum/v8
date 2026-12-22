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
