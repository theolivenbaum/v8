// Never ends, and catches everything script can catch: run with --terminate MS.
function spin(n) { var s = 0; for (var i = 0; i < n; i++) s = (s + i) & 255; return s; }
function guarded() { try { for (;;) spin(1000); } catch (e) { return guarded(); } }
function run() { return guarded(); }
