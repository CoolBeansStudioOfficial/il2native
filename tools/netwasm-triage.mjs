// The failing NetWasm cases of a run (tools/netwasm-suite.mjs), grouped by first cause:
//   node tools/netwasm-triage.mjs <results.json> [mode=shipped]
// results.json is in the suite's work directory (<cache>/work-<commit>/results.json; the netwasm workflow's artifacts).
import { readFileSync } from 'node:fs';
const r = JSON.parse(readFileSync(process.argv[2], 'utf8'));
const mode = process.argv[3] ?? 'shipped';
const groups = new Map();
const norm = (s) => s.replace(/0x[0-9a-f]+/gi, 'X').replace(/-?\d+/g, 'N').slice(0, 110);
function cause(v) {
  if (v.status === 'compile-fail') {
    const d = v.detail ?? '';
    const m = d.match(/error: ([^\n]{0,120})/) ?? d.match(/([^\n]*Exception[^\n]{0,100})/);
    return ['compile failure', norm(m ? m[1] : d.slice(-80))];
  }
  if (v.status === 'timeout') return ['timeout', ''];
  const d = v.diff;
  const err = v.stderr ?? '';
  const trap = err.match(/RuntimeError: ([a-z ]+)/);
  if (trap) return ['trap', trap[1]];
  if (!d) return ['fail without a diff', ''];
  let i = 0; while (i < Math.max(d.actual.length, d.expected.length) && d.actual[i] === d.expected[i]) i++;
  const a = d.actual[i] ?? "", e = d.expected[i] ?? "";
  const thr = a.match(/throw ([\w.]+): ([^\n]{0,100})/);
  if (thr) return ['exception', thr[1] + ': ' + norm(thr[2])];
  if (/^\[\d+\] value 1$/.test(a) && /^\[\d+\] value 42$/.test(e)) return ['collection count (GC.CollectionCount did not move: the case runs with a collection at every allocation)', ''];
  if (/^\[\d+\] value/.test(a) && /^\[\d+\] value/.test(e)) return ['wrong value', norm(e) + ' <> ' + norm(a)];
  if (a === '' && d.actualLines < d.expectedLines) return ['output ends early', norm(e)];
  return ['other output difference', norm(a) + ' <> ' + norm(e)];
}
for (const [k, v] of Object.entries(r)) {
  if (!k.endsWith('|' + mode) || v.status === 'pass') continue;
  const [c, detail] = cause(v);
  const key = c + (detail ? ' | ' + detail : '');
  if (!groups.has(key)) groups.set(key, []);
  groups.get(key).push(k.split('|')[0]);
}
const rows = [...groups].sort((a, b) => b[1].length - a[1].length);
let total = 0;
for (const [c, l] of rows) { total += l.length; console.log(`${String(l.length).padStart(4)}  ${c}\n        ${l.slice(0, Number(process.env.TRIAGE_ALL ? 999 : 4)).join(', ')}${l.length > 4 ? ', ...' : ''}`); }
console.log(`total ${total}`);
