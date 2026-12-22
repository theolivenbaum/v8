"""Evaluates the body of a Rust test function far enough to know which
JavaScript it hands to lumen's engine, without compiling or running Rust.

It is an abstract interpreter over a small Rust subset: strings, integers,
arrays, tuples, closures, the test file's own helper functions, format!,
loops over known lists, and an Engine whose eval calls are collected into
sessions (one realm: a sequence of scripts). Anything else evaluates to
UNKNOWN: an unknown condition takes both branches, an unknown loop runs once.
Whatever this misses is still caught by extract.py, which adds the JavaScript
literals of a test that no session contains.
"""
import json
import re

import rust_tests

OPERATORS = ('..=', '<<=', '>>=', '::', '->', '=>', '==', '!=', '<=', '>=', '&&', '||', '..', '+=', '-=', '*=', '/=',
             '|=', '&=', '^=', '%=', '<<', '>>')
PRECEDENCE = {'||': 1, '&&': 2, '==': 3, '!=': 3, '<': 3, '>': 3, '<=': 3, '>=': 3, '|': 4, '^': 5, '&': 6,
              '<<': 7, '>>': 7, '+': 8, '-': 8, '*': 9, '/': 9, '%': 9}
ASSIGN = {'=', '+=', '-=', '*=', '/=', '|=', '&=', '^=', '%=', '<<=', '>>='}


class Unknown:
    def __repr__(self):
        return 'UNKNOWN'


UNKNOWN = Unknown()
NONE = ('none',)


class Variant(str):
    """An enum variant or associated constant (Tier::Jit), by its last segment."""


class ParseFailure(Exception):
    pass


class Limit(Exception):
    pass


class Return(Exception):
    def __init__(self, value):
        self.value = value


class LoopExit(Exception):
    pass


# --- parser ---

class Tok:
    __slots__ = ('kind', 'text', 'value', 'pos')

    def __init__(self, kind, text, value=None, pos=0):
        self.kind, self.text, self.value, self.pos = kind, text, value, pos


def lex(source):
    raw = rust_tests.tokenize(source)
    out, i = [], 0
    while i < len(raw):
        t = raw[i]
        if t.kind == 'punct' and len(t.text) == 1 and not t.text.isdigit():
            op = next((op for op in OPERATORS if source.startswith(op, t.pos)), t.text)
            out.append(Tok('punct', op, None, t.pos))
            i += len(op)
            continue
        kind = t.kind
        if t.text[0].isdigit():
            kind = 'num'
        elif t.kind == 'punct':
            kind = 'char' if t.text.endswith("'") else 'life'
        out.append(Tok(kind, t.text, t.value, t.pos))
        i += 1
    out.append(Tok('eof', ''))
    return out


class Parser:
    def __init__(self, tokens, pos=0):
        self.t, self.i = tokens, pos

    def tok(self, k=0):
        return self.t[min(self.i + k, len(self.t) - 1)]

    def peek(self, k=0):
        t = self.tok(k)
        return '<str>' if t.kind == 'str' else t.text

    def next(self):
        if self.tok().kind == 'eof':
            raise ParseFailure('eof')
        self.i += 1
        return self.t[self.i - 1]

    def accept(self, text):
        if self.peek() == text:
            self.i += 1
            return True
        return False

    def expect(self, text):
        if not self.accept(text):
            raise ParseFailure(f'expected {text}, got {self.peek()} at {self.i}')

    def skip_group(self):
        depth = 0
        while True:
            p = self.peek()
            self.next()
            if p in ('(', '[', '{'):
                depth += 1
            elif p in (')', ']', '}'):
                depth -= 1
                if depth == 0:
                    return

    def skip_generics(self):
        depth = 0
        while True:
            p = self.peek()
            if p in ('(', '[', '{'):
                self.skip_group()
                continue
            self.next()
            depth += {'<': 1, '<<': 2, '>': -1, '>>': -2}.get(p, 0)
            if depth <= 0:
                return

    def skip_until(self, stops):
        """Skips a type: everything up to one of `stops` outside brackets."""
        while self.peek() not in stops:
            if self.peek() == '<':
                self.skip_generics()
            elif self.peek() in ('(', '[', '{'):
                self.skip_group()
            else:
                self.next()

    def skip_cast(self):
        while self.peek() in ('&', '*', 'const', 'mut', 'dyn', 'unsafe', 'extern') or self.tok().kind == 'life':
            self.next()
        if self.peek() in ('(', '['):
            self.skip_group()
            return
        while True:
            self.next()
            if self.peek() == '<' and self.t[self.i - 1].text[0].isupper():
                self.skip_generics()
            if not self.accept('::'):
                return

    def pattern(self, stops):
        """A pattern, up to one of `stops` at depth 0: ('tuple', [...]),
        ('bind', name), ('lit', value) or ('other', names, text)."""
        while self.peek() in ('&', '&&', 'mut', 'ref'):
            self.next()
        start = self.i
        if self.peek() in ('(', '['):
            close = ')' if self.peek() == '(' else ']'
            self.next()
            parts = []
            while self.peek() != close:
                parts.append(self.pattern((',', close)))
                self.accept(',')
            self.next()
            if self.peek() in stops:
                return ('tuple', parts)
            self.i = start
        t = self.tok()
        if self.peek(1) in stops:
            if t.kind == 'ident' and (t.text[0].islower() or t.text[0] == '_'):
                self.next()
                return ('bind', t.text)
            if t.kind == 'str':
                self.next()
                return ('lit', t.value)
        names, text, depth = [], [], 0
        while depth or self.peek() not in stops:
            p = self.peek()
            if p in ('(', '[', '{'):
                depth += 1
            elif p in (')', ']', '}'):
                depth -= 1
            tk = self.next()
            text.append(tk.value if tk.kind == 'str' else tk.text)
            if tk.kind == 'ident' and tk.text not in ('mut', 'ref', 'box', 'true', 'false') and \
                    (tk.text[0].islower() or tk.text[0] == '_') and self.peek() not in ('::', '(', '{') and \
                    not (self.peek() == ':' and depth):
                names.append(tk.text)
        return ('other', names, ' '.join(text))

    def block(self):
        self.expect('{')
        out = []
        while not self.accept('}'):
            start = self.i
            try:
                self.statement(out)
            except ParseFailure:
                # Resume after the statement's ; or before the block's }.
                self.i = start
                while self.peek() not in (';', '}'):
                    if self.peek() in ('(', '[', '{'):
                        self.skip_group()
                    else:
                        self.next()
                self.accept(';')
        return ('block', out)

    def attributes(self):
        while self.peek() == '#':
            self.next()
            self.accept('!')
            self.skip_group()

    def statement(self, out):
        self.attributes()
        if self.accept(';'):
            return
        if self.accept('pub') and self.peek() == '(':
            self.skip_group()
        if self.peek() == 'unsafe' and self.peek(1) in ('fn', 'extern'):
            self.next()
        p = self.peek()
        if p == 'let':
            self.next()
            pattern = self.pattern(('=', ':', ';'))
            text = False
            if self.accept(':'):
                text = self.peek() == 'String'
                self.skip_until(('=', ';'))
            value = None
            if self.accept('='):
                value = self.expr()
                if text and value[0] == 'method' and value[2] == 'collect':
                    value = ('method', value[1], 'concat', [])
                if self.accept('else'):
                    self.block()
            self.expect(';')
            out.append(('let', pattern, value))
        elif p in ('const', 'static') and self.peek(1) not in ('{', '||', '|'):
            self.next()
            self.accept('mut')
            name = self.next().text
            self.skip_until(('=', ';'))
            if self.accept(';'):
                return
            self.next()
            value = self.expr()
            self.expect(';')
            out.append(('const', name, value))
        elif p == 'fn':
            out.append(self.function())
        elif p in ('use', 'type', 'mod', 'struct', 'enum', 'impl', 'trait', 'macro_rules', 'extern'):
            while self.peek() not in (';', '{', '('):
                self.next()
            if self.peek() != ';':
                self.skip_group()
            self.accept(';')
        else:
            e = self.expr(statement=True)
            if self.accept(';'):
                out.append(('expr', e))
            else:
                out.append(('tail' if self.peek() == '}' else 'expr', e))

    def function(self):
        self.expect('fn')
        name = self.next().text
        if self.peek() == '<':
            self.skip_generics()
        self.expect('(')
        params = self.parameters(')')
        while self.peek() not in ('{', ';'):
            if self.peek() in ('(', '['):
                self.skip_group()
            else:
                self.next()
        return ('fn', name, params, self.block())

    def parameters(self, close):
        params = []
        while not self.accept(close):
            self.attributes()
            params.append(self.pattern((':', ',', close)))
            if self.accept(':'):
                self.skip_until((',', close))
            self.accept(',')
        return params

    def condition(self):
        """An if/while condition, with let chains."""
        parts = []
        while True:
            if self.accept('let'):
                pattern = self.pattern(('=',))
                self.expect('=')
                parts.append(('let', pattern, self.expr(3, nostruct=True)))
            else:
                parts.append(('test', self.expr(3, nostruct=True)))
            if self.peek() not in ('&&', '||'):
                return parts
            self.next()

    def expr(self, min_bp=0, nostruct=False, statement=False):
        self.attributes()
        p = self.peek()
        if p in ('&', '&&', '*'):
            self.next()
            if self.peek() == 'raw' and self.peek(1) in ('const', 'mut'):
                self.i += 2
            self.accept('mut')
            left = self.expr(10, nostruct)
        elif p in ('-', '!'):
            self.next()
            left = ('unary', p, self.expr(10, nostruct))
        elif p in ('|', '||', 'move'):
            self.accept('move')
            params = []
            if not self.accept('||'):
                self.expect('|')
                params = self.parameters('|')
            if self.accept('->'):
                self.skip_until(('{',))
            return ('closure', params, self.expr(0, nostruct))
        elif p in ('return', 'break', 'continue'):
            self.next()
            if self.tok().kind == 'life':
                self.next()
            return (p, None if self.peek() in (';', '}', ',', ')') else self.expr(0, nostruct))
        elif p in ('..', '..='):
            self.next()
            if self.peek() not in (')', ']', '}', ',', ';'):
                self.expr(4, nostruct)
            return ('unknown',)
        else:
            left, blocky = self.primary(nostruct)
            if statement and blocky and self.peek() not in ('.', '?'):
                return left
            left = self.postfix(left)
        return self.infix(left, min_bp, nostruct)

    def infix(self, left, min_bp, nostruct):
        while True:
            p = self.peek()
            if p == 'as':
                self.next()
                self.skip_cast()
            elif p in ('..', '..=') and min_bp == 0:
                self.next()
                right = None
                if self.peek() not in (')', ']', '}', ',', ';', '{', '=>'):
                    right = self.expr(4, nostruct)
                left = ('range', left, right, p == '..=')
            elif p in ASSIGN and min_bp == 0:
                self.next()
                return ('assign', p, left, self.expr(0, nostruct))
            elif PRECEDENCE.get(p, -1) >= max(min_bp, 1):
                self.next()
                left = ('binary', p, left, self.expr(PRECEDENCE[p] + 1, nostruct))
            else:
                return left

    def args(self, close):
        out = []
        while not self.accept(close):
            out.append(self.expr())
            if not self.accept(','):
                self.expect(close)
                break
        return out

    def postfix(self, left):
        while True:
            if self.accept('?'):
                continue
            if self.accept('.'):
                name = self.next().text
                if self.accept('::'):
                    start = self.i
                    self.skip_generics()
                    if name == 'collect' and any(t.text == 'String' for t in self.t[start:start + 2]):
                        name = 'concat'
                left = ('method', left, name, self.args(')')) if self.accept('(') else ('field', left, name)
            elif self.accept('('):
                left = ('call', left, self.args(')'))
            elif self.accept('['):
                left = ('index', left, self.expr())
                self.expect(']')
            else:
                return left

    def primary(self, nostruct):
        t, p = self.tok(), self.peek()
        if t.kind in ('str', 'num', 'char'):
            self.next()
            value = t.value if t.kind == 'str' else number(t.text) if t.kind == 'num' else \
                rust_tests.unescape(t.text[t.text.index("'") + 1:-1])
            return ('value', value), False
        if t.kind == 'life':
            self.next()
            self.expect(':')
            return self.primary(nostruct)
        if p == '(':
            self.next()
            items, comma = [], False
            while not self.accept(')'):
                items.append(self.expr())
                comma = self.accept(',') or comma
            return (items[0] if len(items) == 1 and not comma else ('tuple', items)), False
        if p == '[':
            self.next()
            items = []
            while not self.accept(']'):
                items.append(self.expr())
                if self.accept(';'):
                    count = self.expr()
                    self.expect(']')
                    return ('repeat', items[0], count), False
                if not self.accept(','):
                    self.expect(']')
                    break
            return ('list', items), False
        if p in ('unsafe', 'const') and self.peek(1) == '{':
            self.next()
            p = '{'
        if p == '{':
            return self.block(), True
        if self.accept('if'):
            condition = self.condition()
            then = self.block()
            return ('if', condition, then, self.primary(False)[0] if self.accept('else') else None), True
        if self.accept('match'):
            value = self.expr(0, nostruct=True)
            self.expect('{')
            arms = []
            while not self.accept('}'):
                self.attributes()
                pattern = self.pattern(('=>', 'if'))
                if self.accept('if'):
                    self.expr(0, nostruct=True)
                self.expect('=>')
                arms.append((pattern, self.expr(0, statement=True)))
                self.accept(',')
            return ('match', value, arms), True
        if self.accept('for'):
            pattern = self.pattern(('in',))
            self.expect('in')
            value = self.expr(0, nostruct=True)
            return ('for', pattern, value, self.block()), True
        if self.accept('while'):
            condition = self.condition()
            return ('while', condition, self.block()), True
        if self.accept('loop'):
            return ('while', [('test', ('unknown',))], self.block()), True
        if p == '<':
            self.skip_generics()
            return ('path', ['?'] + self.path_rest()), False
        if t.kind != 'ident':
            raise ParseFailure(f'unexpected {p}')
        path = [self.next().text] + self.path_rest()
        if self.peek() == '!' and self.peek(1) in ('(', '[', '{'):
            self.next()
            return self.macro(path[-1]), False
        if self.peek() == '{' and not nostruct and path[-1][0].isupper():
            self.skip_group()
            return ('unknown',), False
        if path in (['true'], ['false']):
            return ('value', path == ['true']), False
        return ('path', path), False

    def path_rest(self):
        out = []
        while self.accept('::'):
            if self.peek() == '<':
                self.skip_generics()
            else:
                out.append(self.next().text)
        return out

    def macro(self, name):
        start = self.i
        close = {'(': ')', '[': ']', '{': '}'}[self.next().text]
        try:
            if name == 'matches':
                first = self.expr()
                self.expect(',')
                pattern = self.pattern(('if', ')', ','))
                self.i = start
                self.skip_group()
                return ('matches', first, pattern)
            args = []
            while not self.accept(close):
                if self.tok().kind == 'ident' and self.peek(1) == '=':
                    key = self.next().text
                    self.next()
                    args.append(('named', key, self.expr()))
                else:
                    args.append(self.expr())
                    if self.accept(';'):
                        count = self.expr()
                        self.expect(close)
                        return ('repeat', args[0], count)
                if not self.accept(','):
                    self.expect(close)
                    break
            return ('macro', name, args)
        except ParseFailure:
            self.i = start
            self.skip_group()
            return ('unknown',)


def number(text):
    clean = re.sub(r'_?(u8|u16|u32|u64|u128|usize|i8|i16|i32|i64|i128|isize|f32|f64)$', '', text).replace('_', '')
    for convert in (lambda s: int(s, 0), int, float):
        try:
            return convert(clean)
        except ValueError:
            pass
    return UNKNOWN


# --- evaluator ---

class Engine:
    """A lumen Engine (or Interp): a realm."""

    def __init__(self):
        self.steps, self.modules, self.loader = [], [], None


class Outcome:
    """The result of a step, or a part of it (the error's name or message)."""

    def __init__(self, step, part='value'):
        self.step, self.part = step, part


class Parsed:
    def __init__(self, session, step):
        self.session, self.step = session, step


class IsErr:
    def __init__(self, step):
        self.step = step


class Closure:
    def __init__(self, params, body, env):
        self.params, self.body, self.env = params, body, env


class Function:
    def __init__(self, node, env):
        self.name, self.params, self.body, self.env = node[1], node[2], node[3], env


class Constant:
    def __init__(self, node):
        self.node = node


class Env:
    def __init__(self, parent=None):
        self.vars, self.parent = {}, parent

    def find(self, name):
        env = self
        while env is not None:
            if name in env.vars:
                return env
            env = env.parent
        return None


IDENTITY = {'unwrap', 'expect', 'to_string', 'to_owned', 'into', 'clone', 'as_str', 'as_ref', 'as_mut', 'iter',
            'into_iter', 'iter_mut', 'collect', 'copied', 'cloned', 'as_bytes', 'borrow', 'borrow_mut', 'ok', 'err',
            'unwrap_or_default', 'by_ref', 'as_deref', 'to_vec', 'as_slice', 'into_boxed_str', 'peekable',
            'unwrap_or_else', 'map_err', 'into_string', 'unwrap_or'}
WRAPPERS = {'Some', 'Ok', 'Err', 'Box::new', 'Rc::new', 'Rc::from', 'Arc::new', 'Arc::from', 'String::from',
            'RefCell::new', 'Cell::new', 'Vec::from', 'Cow::Borrowed', 'Cow::Owned', 'LStr::from', 'black_box'}


def display(value):
    if isinstance(value, bool):
        return 'true' if value else 'false'
    if isinstance(value, float) and abs(value) < 1e16 and value == int(value):
        return str(int(value))
    return str(value)


class Evaluator:
    def __init__(self, path):
        self.path = path
        source = path.read_text()
        tokens = lex(source)
        self.definitions = []  # (position, name, node): every fn and const, whatever module it is in
        p = Parser(tokens)
        for i, t in enumerate(tokens[:-1]):
            if t.kind != 'ident' or t.text not in ('fn', 'const', 'static') or tokens[i + 1].kind != 'ident' or \
                    tokens[i + 1].text == 'fn':
                continue
            p.i = i
            out = []
            try:
                p.statement(out)
            except ParseFailure:
                continue
            if out and out[0][0] in ('fn', 'const'):
                self.definitions.append((t.pos, out[0][1], out[0]))

    def run_test(self, test):
        """The sessions of a test function, in order."""
        start = test.body[0]
        position, node = max(((i, n) for i, d, n in self.definitions if d == test.name and i < start), key=lambda x: x[0])
        self.sessions, self.depth, self.work, self.unresolved = [], 0, 0, 0
        self.scope = Env()
        # A name defined in several modules resolves to the definition nearest above the test.
        best = {}
        for i, d, n in self.definitions:
            distance = position - i if i <= position else 10**9 + i
            if test.body[0] < i < test.body[1]:
                continue  # local to the test: exec_block defines it
            if d not in best or distance < best[d][0]:
                best[d] = (distance, n)
        for d, (_, n) in best.items():
            self.scope.vars[d] = Function(n, self.scope) if n[0] == 'fn' else Constant(n)
        try:
            self.exec_block(node[3], Env(self.scope))
        except (Return, LoopExit, Limit, RecursionError):
            pass
        return [s for s in self.sessions if s.steps]

    # --- the engine model ---

    def engine(self):
        e = Engine()
        self.sessions.append(e)
        if len(self.sessions) > 3000:
            raise Limit()
        return e

    def add(self, engine, step):
        if not isinstance(engine, Engine):
            engine = self.engine()
        engine.steps.append(step)
        return Outcome(step)

    IMPORT = re.compile(r'''(?:\bfrom|\bimport(?:\s+defer|\s+source)?|\bimport\s*\()\s*(["'`])([^"'`$]+)\1'''
                        r'''(?:\s*(?:with\s*\{|,\s*\{\s*with\s*:\s*\{)\s*["']?type["']?\s*:\s*["'](\w+)["'])?''')

    def load_modules(self, engine, source, referrer, loader):
        """Resolves the specifiers a source names through the test's loader."""
        seen, queue = set(), [(source, referrer)]
        while queue:
            text, ref = queue.pop(0)
            for m in self.IMPORT.finditer(text):
                spec, kind = m.group(2), m.group(3)
                if (spec, ref, kind) in seen or len(seen) > 200:
                    continue
                seen.add((spec, ref, kind))
                result = self.call(loader, [spec, ref, kind if kind else NONE])
                module = {'specifier': spec, 'referrer': ref}
                if kind:
                    module['type'] = kind
                if isinstance(result, tuple) and len(result) == 2 and all(isinstance(r, str) for r in result):
                    module |= {'key': result[0], 'src': result[1]}
                    queue.append((result[1], result[0]))
                if module not in engine.modules:
                    engine.modules.append(module)

    # --- statements ---

    def tick(self):
        self.work += 1
        if self.work > 3_000_000:
            raise Limit()

    def exec_block(self, block, env):
        value = UNKNOWN
        for s in block[1]:
            if s[0] == 'fn':
                env.vars[s[1]] = Function(s, env)
        for s in block[1]:
            self.tick()
            if s[0] == 'let':
                self.bind(s[1], self.eval(s[2], env) if s[2] is not None else UNKNOWN, env)
            elif s[0] == 'const':
                env.vars[s[1]] = self.eval(s[2], env)
            elif s[0] == 'expr':
                self.eval(s[1], env)
            elif s[0] == 'tail':
                value = self.eval(s[1], env)
        return value

    def bind(self, pattern, value, env):
        if pattern[0] == 'bind':
            env.vars[pattern[1]] = value
        elif pattern[0] == 'tuple':
            known = isinstance(value, (tuple, list)) and len(value) == len(pattern[1])
            for k, p in enumerate(pattern[1]):
                self.bind(p, value[k] if known else UNKNOWN, env)
        elif pattern[0] == 'other':
            _, names, text = pattern
            for name in names:
                v = UNKNOWN
                if isinstance(value, Outcome):
                    v = value
                    if 'Throw' in text:
                        v = Outcome(value.step, 'message' if len(names) > 1 and name == names[-1] else 'name')
                elif len(names) == 1 and text.startswith(('Ok', 'Some')):
                    v = value
                env.vars[name] = v

    # --- expressions ---

    def eval(self, e, env):
        self.tick()
        return getattr(self, 'eval_' + e[0], self.eval_unknown)(e, env)

    def eval_unknown(self, e, env):
        return UNKNOWN

    def eval_value(self, e, env):
        return e[1]

    def eval_path(self, e, env):
        name = e[1][-1]
        found = env.find(name) if len(e[1]) == 1 else self.scope if name in self.scope.vars else None
        if found is None:
            if len(e[1]) > 1 and name[0].isupper():
                return Variant(name)
            return NONE if e[1] == ['None'] else UNKNOWN
        value = found.vars[name]
        if isinstance(value, Constant):
            value = found.vars[name] = self.eval(value.node[2], self.scope)
        return value

    def eval_unary(self, e, env):
        v = self.eval(e[2], env)
        if e[1] == '-' and isinstance(v, (int, float)) and not isinstance(v, bool):
            return -v
        if e[1] == '!' and isinstance(v, bool):
            return not v
        return UNKNOWN

    def operate(self, op, a, b):
        if a is UNKNOWN or b is UNKNOWN:
            return UNKNOWN
        if op in ('==', '!='):
            return (a == b) == (op == '==') if type(a) is type(b) and isinstance(a, (str, int, float)) else UNKNOWN
        simple = (str, int, float)
        if not isinstance(a, simple) or not isinstance(b, simple):
            return UNKNOWN
        try:
            if op == '/':
                return a // b if isinstance(a, int) and isinstance(b, int) and a >= 0 and b > 0 else a / b
            return {'+': lambda: a + b, '-': lambda: a - b, '*': lambda: a * b, '%': lambda: a % b,
                    '<<': lambda: a << b, '>>': lambda: a >> b, '&': lambda: a & b, '|': lambda: a | b,
                    '^': lambda: a ^ b, '<': lambda: a < b, '>': lambda: a > b, '<=': lambda: a <= b,
                    '>=': lambda: a >= b, '&&': lambda: a and b, '||': lambda: a or b}[op]()
        except (TypeError, ZeroDivisionError, ValueError, OverflowError):
            return UNKNOWN

    def eval_binary(self, e, env):
        return self.operate(e[1], self.eval(e[2], env), self.eval(e[3], env))

    def eval_assign(self, e, env):
        value = self.eval(e[3], env)
        if e[2][0] == 'path' and len(e[2][1]) == 1:
            name = e[2][1][0]
            found = env.find(name)
            if found is not None:
                found.vars[name] = value if e[1] == '=' else self.operate(e[1][:-1], found.vars[name], value)
        return UNKNOWN

    def eval_tuple(self, e, env):
        return tuple(self.eval(x, env) for x in e[1])

    def eval_list(self, e, env):
        return [self.eval(x, env) for x in e[1]]

    def eval_repeat(self, e, env):
        value, count = self.eval(e[1], env), self.eval(e[2], env)
        return [value] * count if isinstance(count, int) and count <= 100_000 else UNKNOWN

    def eval_range(self, e, env):
        a, b = self.eval(e[1], env), self.eval(e[2], env) if e[2] is not None else UNKNOWN
        if isinstance(a, int) and isinstance(b, int) and b - a < 200_000:
            return list(range(a, b + (1 if e[3] else 0)))
        return UNKNOWN

    def eval_block(self, e, env):
        return self.exec_block(e, Env(env))

    def eval_closure(self, e, env):
        return Closure(e[1], e[2], env)

    def condition(self, parts, env):
        results = []
        for part in parts:
            value = self.eval(part[-1], env)
            if part[0] == 'let':
                self.bind(part[1], value, env)
                value = UNKNOWN
            results.append(value)
        return results[0] if len(results) == 1 and isinstance(results[0], bool) else UNKNOWN

    def eval_if(self, e, env):
        inner = Env(env)
        test = self.condition(e[1], inner)
        value = UNKNOWN
        if test is not False:
            try:
                value = self.exec_block(e[2], inner)
            except (Return, LoopExit):
                if test is True:
                    raise
        if test is not True and e[3] is not None:
            other = self.eval(e[3], env)
            value = other if value is UNKNOWN else value
        return value

    def eval_match(self, e, env):
        value = self.eval(e[1], env)

        def certain(pattern, v):
            """True: matches; False: does not; None: cannot tell."""
            if pattern[0] == 'bind':
                return True
            if pattern[0] == 'lit':
                return pattern[1] == v if isinstance(v, str) else None
            if pattern[0] == 'tuple' and isinstance(v, tuple) and len(v) == len(pattern[1]):
                parts = [certain(p, x) for p, x in zip(pattern[1], v)]
                return False if False in parts else None if None in parts else True
            if pattern[0] == 'other' and (v == NONE or isinstance(v, str)):
                text = pattern[2]
                if text == 'None' or v == NONE:
                    return text == 'None' and v == NONE
                if text.startswith('Some ( ') and not pattern[1]:
                    return text[7:-2] == v
            return None

        result = UNKNOWN
        for pattern, body in e[2]:
            match = certain(pattern, value)
            if match is False:
                continue
            inner = Env(env)
            self.bind(pattern, value, inner)
            try:
                got = self.eval(body, inner)
                result = got if result is UNKNOWN else result
            except LoopExit:
                pass
            except Return:
                if match:
                    raise
            if match and value is not UNKNOWN:
                break
        return result

    def eval_for(self, e, env):
        values = self.eval(e[2], env)
        for v in values if isinstance(values, list) else [UNKNOWN]:
            inner = Env(env)
            self.bind(e[1], v, inner)
            try:
                self.exec_block(e[3], inner)
            except LoopExit:
                pass
        return UNKNOWN

    def eval_while(self, e, env):
        for _ in range(5000):
            inner = Env(env)
            test = self.condition(e[1], inner)
            if test is False:
                break
            try:
                self.exec_block(e[2], inner)
            except LoopExit:
                break
            if test is UNKNOWN:
                break
        return UNKNOWN

    def eval_return(self, e, env):
        raise Return(self.eval(e[1], env) if e[1] is not None else UNKNOWN)

    def eval_break(self, e, env):
        raise LoopExit()

    eval_continue = eval_break

    def eval_index(self, e, env):
        v, i = self.eval(e[1], env), self.eval(e[2], env)
        if isinstance(v, list) and isinstance(i, str):  # a map
            return next((x[1] for x in v if isinstance(x, tuple) and len(x) == 2 and x[0] == i), UNKNOWN)
        if isinstance(v, (list, tuple)) and isinstance(i, int) and 0 <= i < len(v):
            return v[i]
        return UNKNOWN

    def eval_field(self, e, env):
        v = self.eval(e[1], env)
        if isinstance(v, Engine):
            return v if e[2] == 'interp' else UNKNOWN
        if isinstance(v, tuple) and e[2].isdigit() and int(e[2]) < len(v):
            return v[int(e[2])]
        return UNKNOWN

    # --- macros ---

    def eval_matches(self, e, env):
        value = self.eval(e[1], env)
        if isinstance(value, (Outcome, Parsed)) and e[2][0] == 'other' and 'Err' in e[2][2]:
            return IsErr(value.step)
        if isinstance(value, Variant) and e[2][0] == 'other':
            return value in e[2][2].split()
        return UNKNOWN

    def eval_macro(self, e, env):
        name, args = e[1], e[2]
        if name == 'env':
            crate = next(p for p in self.path.parents if (p / 'Cargo.toml').exists())
            return str(crate) if args == [('value', 'CARGO_MANIFEST_DIR')] else UNKNOWN
        if name == 'include_str':
            target = self.eval(args[0], env)
            if not isinstance(target, str):
                return UNKNOWN
            m = re.search(r'v8-v7/(.*)', target)  # a download, not in the tree
            if m:
                return rust_tests.LIBRARIES.get(f'v8-v7-{m.group(1)}', UNKNOWN)
            path = (self.path.parent / target).resolve()
            return path.read_text() if path.exists() else UNKNOWN
        if name in ('write', 'writeln'):
            text = self.format(args[1:], env)
            if args[0][0] == 'path' and (found := env.find(args[0][1][-1])) is not None:
                old = self.operate('+', found.vars[args[0][1][-1]], text)
                found.vars[args[0][1][-1]] = self.operate('+', old, '\n') if name == 'writeln' else old
            return UNKNOWN
        if name == 'format':
            return self.format(args, env)
        values = [self.eval(a[2] if a[0] == 'named' else a, env) for a in args]
        if name == 'concat':
            return UNKNOWN if UNKNOWN in values else ''.join(display(p) for p in values)
        if name == 'vec':
            return values
        if name == 'assert_eq' and len(values) >= 2:
            self.expect(values[0], values[1])
            self.expect(values[1], values[0])
        elif name == 'assert' and values and isinstance(values[0], IsErr):
            values[0].step['expected'] = {'out': 'syntax', 'value': 'SyntaxError'}
        return UNKNOWN

    def expect(self, outcome, value):
        if isinstance(value, int) and not isinstance(value, bool):
            value = str(value)
        if not isinstance(outcome, Outcome) or not isinstance(value, str):
            return
        expected = outcome.step.setdefault('expected', {})
        if outcome.part == 'value':
            expected |= {'out': 'value', 'value': value}
        else:
            expected |= {'out': 'throw', 'value' if outcome.part == 'name' else 'message': value}

    def format(self, args, env):
        template = self.eval(args[0], env) if args else ''
        if not isinstance(template, str):
            return UNKNOWN
        positional = [self.eval(a, env) for a in args[1:] if a[0] != 'named']
        named = {a[1]: self.eval(a[2], env) for a in args[1:] if a[0] == 'named'}
        out, i, index = [], 0, 0
        while i < len(template):
            c = template[i]
            if template.startswith(('{{', '}}'), i):
                out.append(c)
                i += 2
                continue
            i += 1
            if c != '{':
                out.append(c)
                continue
            end = template.index('}', i)
            key, _, spec = template[i:end].partition(':')
            i = end + 1
            if key == '':
                value = positional[index] if index < len(positional) else UNKNOWN
                index += 1
            elif key.isdigit():
                value = positional[int(key)] if int(key) < len(positional) else UNKNOWN
            else:
                value = named[key] if key in named else self.eval_path(('path', [key]), env)
            if not isinstance(value, (str, int, float)) or isinstance(value, Variant):
                return UNKNOWN
            if '?' in spec:
                out.append(json.dumps(value, ensure_ascii=False) if isinstance(value, str) else display(value))
            elif spec and isinstance(value, int):
                try:
                    out.append(format(value, spec))
                except ValueError:
                    return UNKNOWN
            else:
                out.append(display(value))
        return ''.join(out)

    # --- calls ---

    def call(self, f, args):
        if isinstance(f, (Closure, Function)):
            if self.depth > 40:
                return UNKNOWN
            self.depth += 1
            env = Env(f.env)
            for p, a in zip(f.params, args + [UNKNOWN] * len(f.params)):
                self.bind(p, a, env)
            try:
                return self.eval(f.body, env)
            except Return as r:
                return r.value
            finally:
                self.depth -= 1
        # A callback given to something unknown is assumed to run once.
        for a in args:
            if isinstance(a, Closure):
                self.call(a, [UNKNOWN] * len(a.params))
        return UNKNOWN

    def parse(self, src, strict, module):
        if not isinstance(src, str):
            self.unresolved += 1
            return UNKNOWN
        session = self.engine()
        step = {'kind': 'module' if module else 'script', 'src': src, 'parseOnly': True}
        if module:
            step['key'] = '/parse.mjs'
        elif strict is True:
            step['strict'] = True
        session.steps.append(step)
        return Parsed(session, step)

    def eval_call(self, e, env):
        if e[1][0] != 'path':
            return self.call(self.eval(e[1], env), [self.eval(a, env) for a in e[2]])
        path = e[1][1]
        name, full = path[-1], '::'.join(path[-2:])
        args = [self.eval(a, env) for a in e[2]]
        if full in ('Engine::new', 'Interp::new', 'Engine::default'):
            return self.engine()
        if full in WRAPPERS or name in WRAPPERS:
            return args[0] if args else UNKNOWN
        if full in ('String::new', 'String::with_capacity'):
            return ''
        if full in ('Vec::new', 'Vec::with_capacity'):
            return []
        if name in ('parse_script', 'parse_module') and args:
            return self.parse(args[0], args[1] if len(args) > 1 else False, name == 'parse_module')
        if name == 'compile_snapshot':
            return self.parse(args[0], False, False)
        if full == 'Regex::new' and len(args) == 2 and all(isinstance(a, str) for a in args):
            self.engine().steps.append({'kind': 'regexp', 'pattern': args[0], 'flags': args[1]})
            return UNKNOWN
        f = self.eval_path(e[1], env) if len(path) == 1 or path[0] in ('self', 'super', 'crate', 'Self') else UNKNOWN
        return self.call(f, args)

    def eval_method(self, e, env):
        _, receiver, name, arguments = e
        value = self.eval(receiver, env)
        args = [self.eval(a, env) for a in arguments]
        if isinstance(value, Engine) or (value is UNKNOWN and name in ('eval', 'eval_value') and args and
                                         isinstance(args[0], str)):
            return self.engine_method(value, name, args)
        if isinstance(value, (Outcome, Parsed)):
            if name == 'is_err':
                return IsErr(value.step)
            return value if name in IDENTITY else UNKNOWN
        if name in ('push_str', 'push', 'insert', 'extend') and receiver[0] == 'path' and args:
            found = env.find(receiver[1][-1])
            if found is not None:
                old = found.vars[receiver[1][-1]]
                if isinstance(old, str):
                    found.vars[receiver[1][-1]] = self.operate('+', old, args[0])
                elif isinstance(old, list) and name == 'push':
                    old.append(args[0])
                elif isinstance(old, list) and name == 'extend' and isinstance(args[0], list):
                    old.extend(args[0])
                elif name == 'insert' and len(args) == 2:  # a map, kept as a list of pairs
                    if not isinstance(old, list):
                        old = found.vars[receiver[1][-1]] = []
                    old.append(tuple(args))
            return UNKNOWN
        if value is UNKNOWN or isinstance(value, (Closure, Function)):
            return self.call(None, args)
        return self.data_method(value, name, args)

    def engine_method(self, value, name, args):
        if name in ('eval', 'eval_value') and args:
            if not isinstance(args[0], str):
                self.unresolved += 1
                return UNKNOWN
            step = {'kind': 'script', 'src': args[0]}
            if len(args) > 1 and args[1] is True:
                step['strict'] = True
            result = self.add(value, step)
            if isinstance(value, Engine) and isinstance(value.loader, (Closure, Function)):
                self.load_modules(value, args[0], '', value.loader)
            return result
        if name in ('eval_module', 'eval_module_attrs', 'eval_module_for_host') and len(args) >= 2:
            if not all(isinstance(a, str) for a in args[:2]):
                self.unresolved += 1
                return UNKNOWN
            result = self.add(value, {'kind': 'module', 'key': args[1], 'src': args[0]})
            loader = args[2] if len(args) > 2 else value.loader
            if isinstance(loader, (Closure, Function)):
                value.loader = loader
                self.load_modules(value, args[0], args[1], loader)
            return result
        if name in ('set_module_loader', 'set_module_loader_attrs'):
            value.loader = args[0]
        elif name == 'eval_in_realm' and isinstance(args[-1], str):
            return self.add(value, {'kind': 'script', 'src': args[-1]})
        elif name == 'run_program' and args and isinstance(args[0], Parsed):
            parsed = args[0]
            if parsed.step in parsed.session.steps:
                parsed.session.steps.remove(parsed.step)
            return self.add(value, {k: v for k, v in parsed.step.items() if k not in ('parseOnly', 'expected')})
        elif name in ('borrow_mut', 'as_mut', 'unwrap', 'expect', 'ctx'):
            return value
        else:
            self.call(None, args)
        return UNKNOWN

    def data_method(self, value, name, args):
        first = args[0] if args else UNKNOWN
        callable_ = isinstance(first, (Closure, Function))
        if name in ('map', 'filter_map', 'flat_map', 'and_then', 'for_each') and callable_:
            if value == NONE:
                return NONE
            if not isinstance(value, list):
                return self.call(first, [value])
            out = [self.call(first, [v]) for v in value]
            return [x for sub in out if isinstance(sub, list) for x in sub] if name == 'flat_map' else out
        if name in ('find', 'filter', 'any', 'all') and isinstance(value, list) and callable_:
            tests = [self.call(first, [v]) for v in value]
            if any(not isinstance(t, bool) for t in tests):
                return UNKNOWN
            kept = [v for v, t in zip(value, tests) if t]
            return {'find': kept[0] if kept else NONE, 'filter': kept, 'any': bool(kept),
                    'all': len(kept) == len(value)}[name]
        if name in IDENTITY:
            return value
        if name == 'len':
            return len(value.encode('utf-8', 'surrogatepass')) if isinstance(value, str) else \
                len(value) if isinstance(value, (list, tuple)) else UNKNOWN
        try:
            if isinstance(value, str) and all(isinstance(a, (str, int)) for a in args):
                strings = {'replace': lambda: value.replace(*args), 'replacen': lambda: value.replace(*args),
                           'repeat': lambda: value * first if first * len(value) < 4_000_000 else UNKNOWN,
                           'chars': lambda: list(value), 'lines': lambda: value.split('\n'),
                           'split': lambda: value.split(first), 'trim': value.strip, 'trim_start': value.lstrip,
                           'trim_end': value.rstrip, 'contains': lambda: first in value,
                           'starts_with': lambda: value.startswith(first), 'ends_with': lambda: value.endswith(first),
                           'is_empty': lambda: value == ''}
                if name in strings:
                    return strings[name]()
            if isinstance(value, list):
                if name == 'get' and all(isinstance(v, tuple) and len(v) == 2 for v in value):
                    return next((v for k, v in value if k == first), NONE)
                if name in ('join', 'concat') and all(isinstance(v, str) for v in value):
                    return (first if args else '').join(value)
                lists = {'enumerate': lambda: list(enumerate(value)), 'rev': lambda: value[::-1],
                         'chain': lambda: value + first, 'zip': lambda: list(zip(value, first)),
                         'take': lambda: value[:first], 'skip': lambda: value[first:], 'step_by': lambda: value[::first],
                         'sum': lambda: sum(value)}
                if name in lists:
                    return lists[name]()
            if isinstance(value, int) and isinstance(first, int):
                numbers = {'pow': lambda: value ** first, 'min': lambda: min(value, first),
                           'max': lambda: max(value, first)}
                if name in numbers:
                    return numbers[name]()
        except (TypeError, ValueError, AttributeError):
            pass
        return UNKNOWN
