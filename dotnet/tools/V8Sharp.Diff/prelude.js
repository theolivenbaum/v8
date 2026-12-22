// Installs the globals the sessions use (print, console.log, $262, collect)
// and returns the canonical serializer. Everything the serializer needs is
// captured here, because the sessions replace built-ins.
(function (hostPrint, hostRealm, hostEval, realmId) {
  'use strict';
  const { apply, ownKeys, getOwnPropertyDescriptor } = Reflect;
  const { isArray } = Array;
  const stringify = JSON.stringify;
  const objectToString = Object.prototype.toString;
  const symbolToString = Symbol.prototype.toString;
  const dateToISO = Date.prototype.toISOString;
  const NativeString = String;
  const NativeError = Error;
  const transfer = ArrayBuffer.prototype.transfer;
  const collect = globalThis.gc;
  const undetectable = new Function('return %GetUndetectable()');

  function key(k) {
    return typeof k === 'symbol' ? '[' + apply(symbolToString, k, []) + ']' : k;
  }

  function serialize(v, depth, seen) {
    if (v === undefined) return 'undefined';
    if (v === null) return 'null';
    switch (typeof v) {
      case 'number': return v === 0 && 1 / v < 0 ? '-0' : '' + v;
      case 'boolean': return '' + v;
      case 'bigint': return v + 'n';
      case 'string': return stringify(v);
      case 'symbol': return apply(symbolToString, v, []);
      case 'undefined': return '<undetectable>';
      case 'function': {
        const d = getOwnPropertyDescriptor(v, 'name');
        return '<function' + (d && typeof d.value === 'string' ? ' ' + d.value : '') + '>';
      }
    }
    for (let s = seen; s; s = s.next) if (s.v === v) return '<cycle>';
    if (depth > 4) return '<deep>';
    if (v === globalThis) return '<global>';
    seen = { __proto__: null, v, next: seen };
    const isError = v instanceof NativeError || apply(objectToString, v, []) === '[object Error]';
    let out = isError ? '<' + v.name + ': ' + v.message + '>' : isArray(v) ? 'Array' : apply(objectToString, v, []);
    if (out === '[object Date]') out += v.getTime() === v.getTime() ? apply(dateToISO, v, []) : 'Invalid';
    out += '{';
    const keys = ownKeys(v);
    const n = keys.length;
    for (let i = 0; i < n; i++) {
      if (i >= 200) { out += '... ' + n; break; }
      const k = keys[i];
      if (isError && (k === 'stack' || k === 'message')) continue;
      const d = getOwnPropertyDescriptor(v, k);
      if (!d) continue;
      out += key(k) + ':';
      if ('value' in d) out += serialize(d.value, depth + 1, seen);
      else out += (d.get ? 'get' : '') + (d.set ? 'set' : '');
      out += ',';
    }
    return out + '}';
  }

  function define(name, value) {
    Object.defineProperty(globalThis, name, { value, writable: true, enumerable: false, configurable: true });
  }

  function print(...args) {
    let line = '';
    for (let i = 0; i < args.length; i++) {
      const a = args[i];
      line += (i ? ' ' : '') + (typeof a === 'symbol' ? apply(symbolToString, a, []) : NativeString(a));
    }
    hostPrint(line);
  }

  const $262 = {
    global: globalThis,
    gc() { collect(); },
    evalScript(source) { return hostEval(realmId, '' + source); },
    createRealm() { return hostRealm(); },
    detachArrayBuffer(buffer) { apply(transfer, buffer, []); return null; },
    get IsHTMLDDA() { return undetectable(); },
  };
  define('$262', $262);
  define('print', print);
  define('collect', function () { collect(); });
  if (typeof console !== 'object') define('console', {});
  console.log = print;

  return {
    $262,
    serialize(v) {
      try { return serialize(v, 0, null); } catch (e) { return '<not serializable>'; }
    },
  };
})
