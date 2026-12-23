function make(seed, tag) {
  function leaf(h) { return h.value + seed; }
  function middle(h) { return h.fn(h); }
  leaf.tag = 'leaf ' + tag; middle.tag = 'middle ' + tag;
  return {leaf, middle};
}
var first = make(3, 'first');
var w = {fn: first.leaf, value: 4};
for (var n = 0; n < 1000; n++) first.middle(w);
var next = make(20, 'next');
var h = {fn: next.leaf}, seen = {};
Object.defineProperty(h, 'value', {get: function g() {
  var c = g.caller, d = c && c.caller;
  seen[(c && (c.tag || c.name)) + ' < ' + (d && (d.tag || d.name))] = 1;
  return 4;
}});
for (var n = 0; n < 20; n++) next.middle(h);
print(Object.keys(seen).join('; '));
