// lumen scripts/bench-js-yallist.mjs: the function `exercise` is lumen's text.
// The harness has already run Yallist 5's CommonJS build against `exports`.
// Move active jobs to the back of a round-robin queue. Charge the cost
// of every batch and validate all links and identities after timing.
function exercise(Yallist) {
  function rotate(list, count) {
    let checksum = 0;
    for (let i = 0; i < count; i++) {
      checksum = (checksum + list.head.value) | 0;
      list.pushNode(list.head);
    }
    return checksum;
  }
  const list = new Yallist();
  for (let i = 0; i < 256; i++) list.push(i);
  let total = 0, moves = 0;
  const start = Date.now();
  for (let batch = 0; batch < 6000; batch++) {
    const count = 128 + (batch & 63);
    total += rotate(list, count);
    moves += count;
  }
  let prev, pos = 0;
  for (let node = list.head; node; node = node.next) {
    if (pos >= 256 || node.list !== list || node.prev !== prev ||
        node.value !== ((moves + pos) & 255)) throw Error('Invalid queue');
    prev = node;
    pos++;
  }
  const tail = moves % 256;
  const expected = Math.floor(moves / 256) * 32640 + tail * (tail - 1) / 2;
  if (prev !== list.tail || pos !== 256 || list.length !== pos || total !== expected) {
    throw Error('Incorrect rotation count or links');
  }
  console.log('yallist', Date.now() - start, total);
}
exercise(exports.Yallist);
