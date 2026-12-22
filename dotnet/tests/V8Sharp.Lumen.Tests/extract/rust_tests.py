"""A small Rust reader: enough to find every #[test] in a source tree and to
evaluate the string expressions inside it (plain, raw, byte, escaped and
line-continued literals, concat!, include_str!)."""
import pathlib
import re
from dataclasses import dataclass, field

TOKEN = re.compile(
    r'''(?sx)
    (?P<comment>//[^\n]*|/\*.*?\*/)
  | (?P<raw>b?c?r(?P<hash>\#*)"(?P<rawbody>.*?)"(?P=hash))
  | (?P<str>b?c?"(?P<body>(?:\\.|[^"\\])*)")
  | (?P<char>b?'(?:\\(?:u\{[^}]*\}|x..|.)|[^'\\])')
  | (?P<life>'[A-Za-z_]\w*)
  | (?P<ident>[A-Za-z_]\w*)
  | (?P<num>\d[\w]*(?:\.\d[\w]*)?)
  | (?P<ws>\s+)
  | (?P<punct>.)''')

# Files the tests include that are downloads, not part of lumen's tree (v8-v7), by corpus file name.
LIBRARIES = {}

SIMPLE = {'n': '\n', 'r': '\r', 't': '\t', '0': '\0', '\\': '\\', '"': '"', "'": "'"}


def unescape(body):
    """The value of an escaped Rust string literal's body."""
    out, i = [], 0
    while i < len(body):
        c = body[i]
        if c != '\\':
            out.append(c)
            i += 1
            continue
        e = body[i + 1]
        if e == '\n':  # line continuation: skips the newline and all leading white space
            i += 2
            while i < len(body) and body[i] in ' \t\n\r':
                i += 1
        elif e == 'x':
            out.append(chr(int(body[i + 2:i + 4], 16)))
            i += 4
        elif e == 'u':
            end = body.index('}', i)
            out.append(chr(int(body[i + 3:end].replace('_', ''), 16)))
            i = end + 1
        else:
            out.append(SIMPLE[e])
            i += 2
    return ''.join(out)


@dataclass
class Token:
    kind: str   # 'str', 'ident' or 'punct' (characters, numbers and lifetimes are 'punct')
    text: str
    value: str | None
    pos: int


def tokenize(source):
    out = []
    for m in TOKEN.finditer(source):
        kind = m.lastgroup
        if kind in ('hash', 'rawbody', 'body'):
            kind = 'raw' if m.group('raw') else 'str'
        if m.group('comment') or m.group('ws'):
            continue
        if m.group('raw') is not None:
            out.append(Token('str', m.group(0), m.group('rawbody'), m.start()))
        elif m.group('str') is not None:
            out.append(Token('str', m.group(0), unescape(m.group('body')), m.start()))
        elif m.group('ident') is not None:
            out.append(Token('ident', m.group(0), None, m.start()))
        else:
            out.append(Token('punct', m.group(0), None, m.start()))
    return out


@dataclass
class RustTest:
    file: str               # relative to the crate
    name: str
    line: int
    attributes: str         # the other attributes (cfg, ignore)
    literals: list = field(default_factory=list)  # (value, enclosing call, argument index)
    includes: list = field(default_factory=list)  # files pulled in by include_str!
    body: tuple = (0, 0)


def balanced(tokens, i):
    """The index of the token closing the bracket at i."""
    depth = 0
    while True:
        t = tokens[i]
        if t.kind == 'punct':
            if t.text in '([{':
                depth += 1
            elif t.text in ')]}':
                depth -= 1
                if depth == 0:
                    return i
        i += 1


def read_literals(tokens, start, end, path):
    """Every string in tokens[start:end] with its enclosing call, resolving
    concat! and include_str!."""
    literals, includes = [], []
    stack = []
    i = start
    while i < end:
        t = tokens[i]
        if t.kind == 'ident' and t.text in ('concat', 'include_str') and tokens[i + 1].text == '!':
            close = balanced(tokens, i + 2)
            parts, inner = [], i + 3
            if t.text == 'include_str':
                target = tokens[inner].value
                if target is not None:
                    include = (path.parent / target).resolve()
                    includes.append(str(target))
                    parts.append(include.read_text() if include.exists() else '')
            else:
                nested, nested_includes = read_literals(tokens, inner, close, path)
                parts += [n[0] for n in nested]
                includes += nested_includes
            call = stack[-1] if stack else ['', 0]
            literals.append((''.join(parts), call[0], call[1]))
            i = close + 1
            continue
        if t.kind == 'punct' and t.text in '([{':
            previous = tokens[i - 1]
            name = ''
            if previous.kind == 'ident':
                name = previous.text
            elif previous.text == '!':
                name = tokens[i - 2].text + '!'
            stack.append([name, 0])
        elif t.kind == 'punct' and t.text in ')]}':
            if stack:
                stack.pop()
        elif t.text == ',' and stack:
            stack[-1][1] += 1
        elif t.kind == 'str':
            call = stack[-1] if stack else ['', 0]
            literals.append((t.value, call[0], call[1]))
        i += 1
    return literals, includes


def find_tests(crate, path):
    source = path.read_text()
    tokens = tokenize(source)
    found = []
    i = 0
    while i < len(tokens) - 3:
        if tokens[i].text != '#' or tokens[i + 1].text != '[':
            i += 1
            continue
        # A run of attributes: is one of them #[test] or #[tokio::test]?
        attributes, is_test, first = [], False, i
        while tokens[i].text == '#' and tokens[i + 1].text == '[':
            close = balanced(tokens, i + 1)
            inner = [t.text for t in tokens[i + 2:close]]
            if inner in (['test'], ['tokio', ':', ':', 'test']):
                is_test = True
            else:
                attributes.append(''.join(inner))
            i = close + 1
        if not is_test:
            continue
        while tokens[i].text != 'fn':
            i += 1
        name = tokens[i + 1].text
        while tokens[i].text != '{':
            i += 1
        close = balanced(tokens, i)
        literals, includes = read_literals(tokens, i, close, path)
        found.append(RustTest(str(path.relative_to(crate)), name, source.count('\n', 0, tokens[first].pos) + 1,
                              ' '.join(attributes), literals, includes, (tokens[i].pos, tokens[close].pos)))
        i = close + 1
    return found


def all_tests(crate):
    crate = pathlib.Path(crate)
    out = []
    for path in sorted(crate.rglob('*.rs')):
        out += find_tests(crate, path)
    return out
