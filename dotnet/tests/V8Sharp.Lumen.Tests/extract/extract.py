#!/usr/bin/env python3
"""Builds the corpus in ../corpus from a lumen checkout.

    python3 -I extract.py --lumen DIR [--v8-v7 DIR]

Everything is read from the Rust sources; lumen is neither built nor run.
rust_tests.py finds every #[test] of every crate, so the coverage table can not
miss one. rust_eval.py then evaluates the body of each engine test far enough
to know which JavaScript it hands to the engine, including what format!, loops
and helper functions build, grouped into sessions (one engine instance: a
sequence of scripts in one realm). A JavaScript literal of a test that ends up
in none of its sessions becomes an entry of its own ("from":"literal"), so an
expression the evaluator does not understand loses no source.
"""
import argparse
import collections
import json
import pathlib
import re
import sys

sys.dont_write_bytecode = True
HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import rust_eval  # noqa: E402
import rust_tests  # noqa: E402
import manual  # noqa: E402

CORPUS = HERE.parent / 'corpus'


class Session:
    def __init__(self, steps=(), modules=()):
        self.steps, self.modules = list(steps), list(modules)

    def key(self):
        return json.dumps([self.steps, self.modules], sort_keys=True)


def script(source):
    return {'kind': 'script', 'src': source}


def distinct(sessions):
    """Drops repeats: lumen runs the same session once per tier."""
    sessions = [Session(s.steps, s.modules) for s in sessions if s.steps]
    return list({s.key(): s for s in sessions}.values())


ASSERT = "function assert(v){if(!v)throw new Error('assertion');}"


def looks_like_javascript(text):
    return len(text) > 12 and re.search(r'[;={(]', text) is not None and \
        re.search(r'\b(function|var|let|const|return|new|typeof|class|for|if|throw|async)\b|=>|\(\)|;', text) is not None


def leftover_literals(test, sessions):
    """The JavaScript literals of a test that no session contains, each once."""
    # Text as the engine sees it; a literal that is a format string is compared by its longest fixed part.
    known = ['\n'.join(step['src'] for s in sessions for step in s.steps + s.modules if 'src' in step)]
    known += [step.get('pattern', '') for s in sessions for step in s.steps]
    known += [str(step.get('expected', '')) for s in sessions for step in s.steps]
    out = []
    for value, call, argument in test.literals:
        # What an assertion compares with or reports is not a source.
        in_message = call in ('panic!', 'expect', 'unreachable!', 'println!', 'eprintln!', 'contains', 'starts_with') or \
            argument >= 1 and call in ('assert_eq!', 'assert_ne!', 'assert!')
        text = value.replace('{{', '{').replace('}}', '}')
        if not looks_like_javascript(value) or in_message or any(value in k or text in k for k in known):
            continue
        if call == 'format!':
            fixed = max(re.split(r'\{[A-Za-z_0-9:?.#]*\}', value.replace('{{', '\1').replace('}}', '\2')), key=len)
            if any(fixed.replace('\1', '{').replace('\2', '}') in k for k in known):
                continue
        if text not in out:
            out.append(text)
    return out


def engine_sessions(evaluator, test):
    sessions = distinct(evaluator.run_test(test))
    return [(s, 'evaluated') for s in sessions] + \
        [(Session([script(ASSERT + '\n' + t if re.search(r'\bassert\(', t) else t)]), 'literal')
         for t in leftover_literals(test, sessions)]


def host_module_session(test):
    """The ("name.mjs", source) pairs of a test of the module loader."""
    values = [v for v, _, _ in test.literals]
    sources = {}
    for name, source in zip(values, values[1:]):
        if name.endswith(('.mjs', '.cjs')) and not source.endswith('.mjs') and name not in sources:
            sources[name] = source
    entry = values[0]
    modules = [{'specifier': './' + name, 'referrer': '*', 'key': '/' + name, 'src': src}
               for name, src in sources.items() if name != entry]
    if entry.endswith('.cjs'):
        return Session([script(sources[entry])])
    return Session([{'kind': 'module', 'key': '/' + entry, 'src': sources[entry]}], modules)


# --- output ---

def entry(crate, test, index, session, origin, files):
    out = {'id': f'{crate}/{test.file}::{test.name}#{index}', 'line': test.line, 'from': origin}
    out['steps'] = [dict(s) for s in session.steps]
    if session.modules:
        out['modules'] = [dict(m) for m in session.modules]
    for step in out['steps'] + out.get('modules', []):
        if 'src' in step:
            step['src'] = split_files(step['src'], files)
    return out


def split_files(text, files):
    """Replaces a large library in a source by a reference to ../corpus/files."""
    parts = [text]
    for name, content in files.items():
        split = []
        for part in parts:
            if isinstance(part, str) and content in part:
                before, after = part.split(content, 1)
                split += [p for p in (before, {'file': name}, after) if p != '']
            else:
                split.append(part)
        parts = split
    return parts if len(parts) > 1 or not isinstance(parts[0], str) else text


def main():
    args = argparse.ArgumentParser()
    args.add_argument('--lumen', required=True, type=pathlib.Path)
    args.add_argument('--v8-v7', type=pathlib.Path,
                      help='directory with the base.js and richards.js lumen downloads for its tests')
    args = args.parse_args()
    crates = args.lumen / 'crates'
    sys.setrecursionlimit(20000)

    files_dir = CORPUS / 'files'
    files_dir.mkdir(parents=True, exist_ok=True)
    if args.v8_v7:
        for name in ('base.js', 'richards.js'):
            (files_dir / f'v8-v7-{name}').write_text((args.v8_v7 / name).read_text())
    files = {p.name: p.read_text() for p in sorted(files_dir.glob('*.js'))}
    rust_tests.LIBRARIES.update(files)

    entries, rows, evaluators = [], [], {}
    for crate in sorted(p.name for p in crates.iterdir() if p.is_dir()):
        for test in rust_tests.all_tests(crates / crate):
            name = f'{crate}/{test.file}::{test.name}'
            sessions, note = [], ''
            if name in manual.SESSIONS:
                classification = 'taken-restated'
                sessions = [(Session(map(script, steps)), 'restated') for steps in manual.SESSIONS[name]]
            elif name in manual.MODULE_TESTS_IN_HOST_CRATES:
                classification = 'taken'
                sessions = [(host_module_session(test), 'evaluated')]
            elif name in manual.ENGINE_TESTS_IN_HOST_CRATES:
                classification = 'taken'
                sessions = [(Session([script(v)]), 'evaluated') for v, _, _ in test.literals if looks_like_javascript(v)]
            elif crate == 'lumen':
                if test.file not in evaluators:
                    evaluators[test.file] = rust_eval.Evaluator(crates / crate / test.file)
                evaluator = evaluators[test.file]
                sessions = engine_sessions(evaluator, test)
                classification = 'taken' if sessions else 'internals-only'
                if evaluator.unresolved:
                    note = manual.UNRESOLVED[name]
                if not sessions and not note:
                    note = manual.INTERNAL.get(name, 'no JavaScript in the test')
            else:
                classification = 'host-api'
                apis = manual.host_apis(test)
                note = 'uses ' + ', '.join(apis[:6]) if apis else manual.CRATE_REASONS[crate]
            entries += [entry(crate, test, k, s, origin, files) for k, (s, origin) in enumerate(sessions)]
            rows.append((name, test.line, classification, len(sessions), note))

    with (CORPUS / 'corpus.jsonl').open('w', encoding='utf-8') as f:
        for e in entries:
            f.write(json.dumps(e, ensure_ascii=True, separators=(',', ':')) + '\n')
    with (CORPUS / 'coverage.tsv').open('w', encoding='utf-8') as f:
        f.write('test\tline\tclassification\tentries\tnote\n')
        for row in rows:
            f.write('\t'.join(map(str, row)) + '\n')

    table = collections.Counter((r[0].split('/')[0], r[2]) for r in rows)
    columns = sorted({c for _, c in table})
    print('crate'.ljust(18) + ''.join(c.rjust(18) for c in columns) + 'total'.rjust(8))
    for crate in sorted({c for c, _ in table}):
        counts = [table[(crate, c)] for c in columns]
        print(crate.ljust(18) + ''.join(str(n).rjust(18) for n in counts) + str(sum(counts)).rjust(8))
    totals = [sum(table[(cr, c)] for cr in {c for c, _ in table}) for c in columns]
    print('total'.ljust(18) + ''.join(str(n).rjust(18) for n in totals) + str(sum(totals)).rjust(8))
    print(f'{len(entries)} entries, {sum(len(e["steps"]) for e in entries)} steps')


if __name__ == '__main__':
    main()
