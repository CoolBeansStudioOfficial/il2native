// The code that exact instances of generics over reference types still duplicate (docs/design/SHIFT-4.md 1.2): the
// functions of a module built with IL2WASM_NAMES=1 grouped by name with every match of a regex (the reference-type
// arguments) replaced by one placeholder; "removable" is the bytes of every group above its largest member. A shared
// body ("shared X") counts as X, a stub as a member (its few bytes are what sharing costs). The program's own functions
// are named by their frames (no type arguments): a generic one's instances are the functions of one such name.
// usage: node tools/generic-dups.mjs m.wasm '<regex of the argument names>' [top groups to list]
import { readFileSync } from 'node:fs';

const leb = (b, p) => { let r = 0, s = 0, x; do { x = b[p.i++]; r |= (x & 0x7f) << s; s += 7; } while (x & 0x80); return r >>> 0; };
export function functionSizes(file) {
  const b = readFileSync(file), p = { i: 8 };
  let code = null, imports = 0; const names = new Map();
  while (p.i < b.length) {
    const id = b[p.i++], size = leb(b, p), start = p.i;
    if (id === 2) { const q = { i: start }; const n = leb(b, q); for (let k = 0; k < n; k++) { let l = leb(b, q); q.i += l; l = leb(b, q); q.i += l; const kind = b[q.i++]; if (kind === 0) { leb(b, q); imports++; } else if (kind === 1) { q.i++; const f = b[q.i++]; leb(b, q); if (f & 1) leb(b, q); } else if (kind === 2) { const f = b[q.i++]; leb(b, q); if (f & 1) leb(b, q); } else if (kind === 3) q.i += 2; else if (kind === 4) { q.i++; leb(b, q); } } }
    if (id === 10) code = b.subarray(start, start + size);
    if (id === 0) {
      const q = { i: start }; const n = leb(b, q);
      if (new TextDecoder().decode(b.subarray(q.i, q.i + n)) === 'name') {
        q.i += n;
        while (q.i < start + size) {
          const sid = b[q.i++], len = leb(b, q), end = q.i + len;
          if (sid === 1) { const c = leb(b, q); for (let k = 0; k < c; k++) { const idx = leb(b, q), l = leb(b, q); names.set(idx, new TextDecoder().decode(b.subarray(q.i, q.i + l))); q.i += l; } }
          q.i = end;
        }
      }
    }
    p.i = start + size;
  }
  const rows = [], q = { i: 0 }, n = leb(code, q);
  for (let k = 0; k < n; k++) { const s = leb(code, q); rows.push([s, names.get(imports + k) ?? '#' + (imports + k)]); q.i += s; }
  return rows;
}

if (process.argv[1]?.endsWith("generic-dups.mjs")) main();
function main() {
const [file, reArg, topArg] = process.argv.slice(2);
if (!file || !reArg) { console.error("usage: node tools/generic-dups.mjs m.wasm '<regex>' [top]"); process.exit(2); }
const re = new RegExp(reArg, 'g');
const rows = functionSizes(file);
let total = 0; for (const [s] of rows) total += s;
const g = new Map();
for (const [s, n0] of rows) {
  const n = n0.replace(/^shared /, '');
  // (the program's own code is named by its frame, which has no type arguments: Program.Use[T](Func`2 mk, ...): the
  // instances of a generic definition there are the functions of one name)
  const k = !n.startsWith('[') && /`\d|\[[A-Za-z_,]+\]\(/.test(n) ? n : n.replace(re, 'R');
  if (k === n && n.startsWith('[')) continue;
  if (k === n && !/`\d|\[[A-Za-z_,]+\]\(/.test(n)) continue;
  const e = g.get(k) ?? { c: 0, b: 0, max: 0, sizes: [] }; e.c++; e.b += s; e.max = Math.max(e.max, s); e.sizes.push(s); g.set(k, e);
}
let dup = 0, dupFns = 0, inst = 0;
for (const e of g.values()) { inst += e.b; if (e.c > 1) { dup += e.b - e.max; dupFns += e.c - 1; } }
console.log(`code ${total} B in ${rows.length} fns; instance code over ref args ${inst} B; removable by sharing ${dup} B (${(100 * dup / total).toFixed(1)}%), ${dupFns} fns`);
const top = [...g].filter(([, e]) => e.c > 1).sort((x, y) => (y[1].b - y[1].max) - (x[1].b - x[1].max)).slice(0, +(topArg ?? 0));
for (const [k, e] of top) console.log(`${String(e.b - e.max).padStart(7)}  ${e.c} x [${e.sizes.sort((a, b) => b - a).join(',')}]  ${k.slice(0, 120)}`);
}
