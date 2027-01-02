Scripts that print the same on every engine. `check.sh <engine command...>` compares the checksums of their output
with `expected.txt` (written by d8sharp). Node prints the same but for stack depths (`loads.js`) and functions' own
`arguments` and `caller` (`keyed-stores.js`).
