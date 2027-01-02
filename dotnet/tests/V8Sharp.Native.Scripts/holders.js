// Values that only C# holds while they are needed: pooled and resized arrays, boxes in an object?[].
function t(src, name) { const o = JSON.parse(src); let bad = 0; for (const k in o) if (o[k] !== 0.2 && o[k] !== 'ab') bad++; print(name, bad); }
let a = []; for (let i = 0; i < 9999; i++) a.push('"k' + i + '":0.2'); t('{' + a.join() + '}', 'named');
a = []; for (let i = 0; i < 9999; i++) a.push('"' + i + '":0.2'); t('{' + a.join() + '}', 'indexed');
a = []; for (let i = 0; i < 9999; i++) a.push('0.2'); t('[' + a.join() + ']', 'array');
a = []; for (let i = 0; i < 9999; i++) a.push('"ab"'); t('[' + a.join() + ']', 'strings');
a = []; for (let i = 0; i < 9999; i++) a.push('"' + (i*3) + '":0.2'); t('{' + a.join() + '}', 'sparse');
let a=[]; for (let i=0;i<20000;i++) a.push({toString(){ return 'x'+i+[i].join(); }});
const s=a.join(','); let bad=0; const p=s.split(','); for (let i=0;i<20000;i++) if (p[i]!=='x'+i+i) bad++; print('join',bad,p.length);
const g=Object.groupBy(Array.from({length:3000},(_, i)=>i),i=>'g'+(i%500)+'_'); print(Object.keys(g).length, Object.keys(g).every((k,i)=>k==='g'+i+'_'&&g[k].length===6));
const m=Map.groupBy(Array.from({length:3000},(_, i)=>i),i=>i%500+0.5); print(m.size,[...m.keys()].every((k,i)=>k===i+0.5));
