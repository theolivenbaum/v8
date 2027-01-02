#!/usr/bin/env python3
"""Writes tzdata.bin, the time zone database that TimeZoneData.cs reads, from a compiled one:
make-tzdata.py [/usr/share/zoneinfo]. The IANA database is in the public domain."""
import os, struct, sys, zlib
root = sys.argv[1] if len(sys.argv) > 1 else '/usr/share/zoneinfo'
zones = {}
for directory, _, files in os.walk(root):
    for f in files:
        path = os.path.join(directory, f)
        name = os.path.relpath(path, root).replace(os.sep, '/')
        if name.startswith(('posix/', 'right/')) or '.' in name or name == 'Factory' or not name[0].isupper(): continue
        data = open(path, 'rb').read()
        if data[:4] != b'TZif' or data[4:5] < b'2': continue
        # The second part of the file, with 64-bit times.
        def counts(at): return struct.unpack('>6l', data[at + 20:at + 44])
        isut, isstd, leap, times, types, chars = counts(0)
        start = 44 + times * 5 + types * 6 + chars + leap * 8 + isstd + isut
        isut, isstd, leap, times, types, chars = counts(start)
        at = start + 44
        when = struct.unpack('>%dq' % times, data[at:at + 8 * times]); at += 8 * times
        which = data[at:at + times]; at += times
        offsets = [struct.unpack('>l', data[at + 6 * i:at + 6 * i + 4])[0] for i in range(types)]
        footer = data[data.index(b'\n', at + 6 * types + chars + leap * 12 + isstd + isut) + 1:-1]
        # Only changes of the offset matter.
        changes, last = [], offsets[0]
        for t, w in zip(when, which):
            if offsets[w] != last: changes.append((t, offsets[w])); last = offsets[w]
        zones[name] = struct.pack('<lH', offsets[0], len(changes)) + b''.join(struct.pack('<ql', *c) for c in changes) + bytes([len(footer)]) + footer
bodies = sorted(set(zones.values()))
index = {b: i for i, b in enumerate(bodies)}
out = struct.pack('<HH', len(bodies), len(zones)) + b''.join(struct.pack('<H', len(b)) + b for b in bodies)
out += b''.join(bytes([len(n)]) + n.encode() + struct.pack('<H', index[zones[n]]) for n in sorted(zones))
packed = zlib.compressobj(9, zlib.DEFLATED, -15)
packed = packed.compress(out) + packed.flush()
open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'tzdata.bin'), 'wb').write(packed)
print(len(zones), 'zones', len(bodies), 'different', len(out), 'bytes', len(packed), 'compressed')
