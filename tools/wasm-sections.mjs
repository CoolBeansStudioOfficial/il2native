// The sections of a wasm module and their sizes: node tools/wasm-sections.mjs file.wasm
import { readFileSync } from 'node:fs';
const b = readFileSync(process.argv[2]);
const names = { 0: 'custom', 1: 'type', 2: 'import', 3: 'function', 4: 'table', 5: 'memory', 6: 'global', 7: 'export', 8: 'start', 9: 'element', 10: 'code', 11: 'data', 12: 'datacount', 13: 'tag' };
let p = 8;
const leb = () => { let r = 0, s = 0, x; do { x = b[p++]; r += (x & 127) * 2 ** s; s += 7; } while (x & 128); return r; };
const out = [];
while (p < b.length) { const id = b[p++]; const len = leb(); let name = names[id] ?? id; if (id === 0) { const q = p; const n = leb(); name = 'custom ' + b.subarray(p, p + n).toString(); p = q; } out.push(`${name}: ${len}`); p += len; }
console.log(out.filter((s) => !s.startsWith('custom') || true).join('  '));
