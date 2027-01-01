// Builds a syntax tree with locations and walks it three times.
function Node(t, s, e, l, a, b) { this.type = t; this.start = s; this.end = e; this.loc = l; this.left = a; this.right = b; }
function Loc(a, b) { this.start = a; this.end = b; }
function Pos(l, c) { this.line = l; this.column = c; }
var p = 0;
function build(d) {
  var s = p++, l, r;
  if (d > 0) { l = build(d - 1); r = build(d - 1); }
  return new Node("N", s, p, new Loc(new Pos(s >> 5, s & 31), new Pos(p >> 5, p & 31)), l, r);
}
function walk(n) {
  return n === undefined ? 0 : n.end - n.start + n.loc.start.column + walk(n.left) + walk(n.right);
}
function run() { p = 0; var n = build(14); return walk(n) + walk(n) + walk(n); }
