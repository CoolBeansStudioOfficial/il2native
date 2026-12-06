import { readFileSync } from 'node:fs';
const re = new RegExp(process.argv[3], 'g');
const rows = readFileSync(process.argv[2], 'utf8').trim().split('\n').map(l => { const [s, n] = l.split('\t'); return [+s, n]; });
let total = 0; for (const [s] of rows) total += s;
const g = new Map();
for (const [s, n] of rows) { const k = n.replace(/^shared /, '').replace(re, 'R'); if (k === n.replace(/^shared /, '')) continue; const e = g.get(k) ?? { c: 0, b: 0, max: 0 }; e.c++; e.b += s; e.max = Math.max(e.max, s); g.set(k, e); }
let dup = 0, dupFns = 0, inst = 0;
for (const e of g.values()) { inst += e.b; if (e.c > 1) { dup += e.b - e.max; dupFns += e.c - 1; } }
console.log(`code ${total} B in ${rows.length} fns; instance code over ref args ${inst} B; removable by sharing ${dup} B (${(100*dup/total).toFixed(1)}%), ${dupFns} fns`);
