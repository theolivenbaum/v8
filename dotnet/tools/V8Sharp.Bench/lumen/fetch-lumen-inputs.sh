#!/usr/bin/env bash
# Fetches the third-party code lumen's benchmarks run into dotnet/artifacts/lumen
# (git-ignored), at pinned versions; every file is checked against
# inputs.sha256. The Web Tooling Benchmark is built with npm (about a minute);
# --no-web-tooling skips it.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
dest="$(cd "$here/../../.." && pwd)/artifacts/lumen"
mkdir -p "$dest" && cd "$dest"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT

mozilla=https://raw.githubusercontent.com/mozilla/arewefastyet/master/benchmarks/v8-v7
fork=https://raw.githubusercontent.com/ahaoboy/js-engine-benchmark/1478218bdbfb0a2a01177b850f1c05a12637d14d/v8-v7
node=https://raw.githubusercontent.com/nodejs/node/v24.22.3/lib
webkit=https://raw.githubusercontent.com/WebKit/WebKit/4de829fd5cbb90b07434f03ba81ee7ad73c9ad6f/PerformanceTests/ARES-6
{
  for f in base richards deltablue crypto raytrace earley-boyer regexp splay navier-stokes; do
    echo "$mozilla/$f.js v8-v7/$f.js"; echo "$fork/$f.js v8-v7-fork/$f.js"
  done
  for f in path events querystring; do echo "$node/$f.js node/$f.js"; done
  for f in Air/{symbols,tmp_base,arg,basic_block,code,frequented_block,inst,opcode,reg,stack_slot,tmp,util,custom,liveness,insertion_set,allocate_stack,payload-gbemu-executeIteration,payload-imaging-gaussian-blur-gaussianBlur,payload-airjs-ACLj8C,payload-typescript-scanIdentifier,benchmark} \
           Basic/{ast,basic,caseless_map,lexer,number,parser,random,state,util,benchmark} Babylon/{index,benchmark,air-blob,basic-blob,inspector-blob,babylon-blob} ml/{index,benchmark}; do
    echo "$webkit/$f.js ares6/$f.js"
  done
} | xargs -P 8 -n 2 bash -c 'mkdir -p "$(dirname "$1")" && curl -sSfL --retry 3 -o "$1" "$0"'

for p in acorn-8.19.0 yallist-5.0.0 toposort-2.0.2 escape-string-regexp-4.0.0 victor-1.1.0 fft.js-4.0.4 bn.js-5.2.3; do
  name="${p%-*}"
  rm -rf "npm/$name" && mkdir -p "npm/$name"
  curl -sSfL --retry 3 "https://registry.npmjs.org/$name/-/$p.tgz" | tar xz --strip-components=1 -C "npm/$name"
done

sha256sum --quiet -c "$here/inputs.sha256"
echo "lumen inputs -> $dest"

[ "${1:-}" = --no-web-tooling ] && exit 0
# v8/web-tooling-benchmark, bundled for a shell with its target chosen at run
# time (globalThis.__wtbOnly) instead of at build time.
git init -q "$tmp/wtb" && cd "$tmp/wtb"
git fetch -q --depth 1 https://github.com/v8/web-tooling-benchmark 4a12828c6a1eed02a70c011bd080445dd319a05f
git checkout -q FETCH_HEAD
sed -i 's/ONLY: JSON.stringify(getTarget(env))/ONLY: "globalThis.__wtbOnly"/' webpack.config.js
# web-tooling-warm drives the target's function itself.
sed -i 's/^suite.run();/if (globalThis.__wtbWarm) globalThis.__wtbWarm(suite[0].fn);\nelse suite.run();/' src/cli.js
# webpack 3 hashes with MD4, which OpenSSL 3 only has in its legacy provider.
NODE_OPTIONS=--openssl-legacy-provider npm install --no-audit --no-fund --loglevel=error > npm.log 2>&1 || { tail -30 npm.log; exit 1; }
mkdir -p "$dest/web-tooling" && cp dist/cli.js "$dest/web-tooling/cli.js"
echo "web tooling -> $dest/web-tooling/cli.js"
