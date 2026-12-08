// What keeps each byte of a module, exactly: the dominator tree of the dataflow engine's dependency graph
// (docs/design/SHIFT-6.md 3.4).
//
// usage: node tools/size-keep.mjs <graph file> <sizes file> [--top n] [--tree minBytes] [--path text] [--paths n] [--node text]
//   (IL2NATIVE_DATAFLOW=1 IL2NATIVE_DATAFLOW_GRAPH=<graph file> IL2NATIVE_NAMES=1 IL2NATIVE_SIZES_FILE=<sizes file> when compiling)
//
// Each node's own bytes are its functions' (the graph's F lines, joined with the sizes file by name; a variant's function,
// named by the method and a suffix, counts for its method). A node's kept bytes are its own plus those of every node it
// dominates: what removing that node alone (every edge into it) would remove, exactly, unlike tools/il-reach.mjs's
// first-reach upper bound. The dominator tree is Lengauer and Tarjan's ("A fast algorithm for finding dominators in a
// flowgraph", 1979), from a virtual root whose edges are the graph's roots.
//   --top n         the n nodes that keep the most bytes (default 40)
//   --tree minBytes the dominator tree, every subtree of at least minBytes, largest first
//   --path text     every root-to-node path of the first node whose name contains text, shortest first (--paths n: at most n, default 5)
//   --node text     the nodes whose name contains text, with their own and kept bytes and their immediate dominator
// Functions the graph names no node for (generated parts the engine does not model yet) are listed at the end.
import fs from 'node:fs';

const args = process.argv.slice(2);
const opt = (n, d) => { const i = args.indexOf(n); return i >= 0 ? args[i + 1] : d; };
const [graphFile, sizesFile] = args;
if (!graphFile || !sizesFile) { console.error('usage: node tools/size-keep.mjs <graph file> <sizes file> [--top n] [--tree minBytes] [--path text] [--node text]'); process.exit(2); }

// ---- the graph
const names = [], fnsOf = new Map(), succ = new Map(), reasons = new Map(), notLive = new Set(), roots = [];
for (const l of fs.readFileSync(graphFile, 'utf8').split(/\r?\n/)) {
  if (!l) continue;
  const p = l.split('\t');
  if (p[0] === 'N') names[+p[1]] = p[2];
  else if (p[0] === 'F') { const i = +p[1]; if (!fnsOf.has(i)) fnsOf.set(i, []); fnsOf.get(i).push(p[2]); }
  else if (p[0] === 'E') {
    const f = +p[1], t = +p[2];
    if (f < 0) { roots.push(t); reasons.set(`-1>${t}`, p[3]); continue; }
    if (!succ.has(f)) succ.set(f, []);
    succ.get(f).push(t);
    if (!reasons.has(`${f}>${t}`)) reasons.set(`${f}>${t}`, p[3]);
  } else if (p[0] === 'L') notLive.add(+p[1]);
}
const N = names.length;

// ---- the sizes: by exact name, then by the longest node function name the sizes name starts with (a variant)
const sizes = new Map();
for (const l of fs.readFileSync(sizesFile, 'utf8').split(/\r?\n/)) {
  if (!l) continue;
  const t = l.indexOf('\t');
  sizes.set(l.slice(t + 1), (sizes.get(l.slice(t + 1)) ?? 0) + +l.slice(0, t));
}
const own = new Float64Array(N);
const byName = new Map();
for (const [i, fns] of fnsOf) if (!notLive.has(i)) for (const f of fns) if (!byName.has(f)) byName.set(f, i);
let total = 0, attributed = 0;
const unattributed = [];
const prefixes = [...byName.keys()].sort((a, b) => b.length - a.length);
for (const [name, sz] of sizes) {
  total += sz;
  let i = byName.get(name);
  if (i === undefined) for (const p of prefixes) if (name.length > p.length && name.startsWith(p) && /^[\s_#<(`$|]/.test(name[p.length])) { i = byName.get(p); break; }
  if (i === undefined) { unattributed.push([sz, name]); continue; }
  own[i] += sz; attributed += sz;
}

// ---- Lengauer-Tarjan from a virtual root (index N)
const R = N;
const adj = i => i === R ? roots : (succ.get(i) ?? []);
const semi = new Int32Array(N + 1).fill(-1), vertex = [], parent = new Int32Array(N + 1).fill(-1);
const ancestor = new Int32Array(N + 1).fill(-1), label = new Int32Array(N + 1), idom = new Int32Array(N + 1).fill(-1);
const pred = Array.from({ length: N + 1 }, () => []);
const bucket = Array.from({ length: N + 1 }, () => []);
for (let v = 0; v <= N; v++) label[v] = v;
// (depth-first numbering, iterative)
{
  const stack = [[R, -1]];
  while (stack.length) {
    const [v, p] = stack.pop();
    if (p >= 0 && !(v === R)) pred[v].push(p);
    if (semi[v] >= 0) continue;
    if (v !== R && notLive.has(v)) continue;
    parent[v] = p; semi[v] = vertex.length; vertex.push(v);
    const s = adj(v);
    for (let k = s.length - 1; k >= 0; k--) if (!notLive.has(s[k])) stack.push([s[k], v]);
  }
}
function compress(v) {
  const path = [];
  while (ancestor[ancestor[v]] >= 0) { path.push(v); v = ancestor[v]; }
  for (let k = path.length - 1; k >= 0; k--) {
    const w = path[k], a = ancestor[w];
    if (semi[label[a]] < semi[label[w]]) label[w] = label[a];
    ancestor[w] = ancestor[a];
  }
}
function evalv(v) { if (ancestor[v] < 0) return v; compress(v); return label[v]; }
for (let k = vertex.length - 1; k > 0; k--) {
  const w = vertex[k];
  for (const v of pred[w]) { if (semi[v] < 0) continue; const u = evalv(v); if (semi[u] < semi[w]) semi[w] = semi[u]; }
  bucket[vertex[semi[w]]].push(w);
  ancestor[w] = parent[w];
  for (const v of bucket[parent[w]]) { const u = evalv(v); idom[v] = semi[u] < semi[v] ? u : parent[w]; }
  bucket[parent[w]].length = 0;
}
for (let k = 1; k < vertex.length; k++) { const w = vertex[k]; if (idom[w] !== vertex[semi[w]]) idom[w] = idom[idom[w]]; }
idom[R] = -1;

// ---- kept bytes: own plus the dominated subtree's, children before parents
const kept = new Float64Array(N + 1), children = Array.from({ length: N + 1 }, () => []);
for (let k = vertex.length - 1; k >= 0; k--) { const v = vertex[k]; if (v !== R) kept[v] += own[v]; if (idom[v] >= 0) { kept[idom[v]] += kept[v]; children[idom[v]].push(v); } }
const name = i => i === R ? '(roots)' : names[i];
const fmt = n => String(Math.round(n)).padStart(9);

console.log(`module functions ${total} B; attributed to graph nodes ${attributed} B; ${vertex.length - 1} live nodes reached of ${N} marked (${notLive.size} no longer needed)`);
if (opt('--node')) {
  const t = opt('--node');
  for (let i = 0; i < N; i++) if (names[i]?.includes(t)) console.log(`${fmt(own[i])} own ${fmt(kept[i])} kept  ${names[i]}${notLive.has(i) ? ' (not live)' : ''}   idom: ${idom[i] >= 0 ? name(idom[i]) : '-'}`);
} else if (opt('--path')) {
  const t = opt('--path'), max = +opt('--paths', 5);
  const target = names.findIndex(n => n?.includes(t));
  if (target < 0) { console.log(`no node contains ${t}`); process.exit(1); }
  // (simple paths by breadth first: the shortest come first)
  const queue = [[R]];
  let found = 0, steps = 0;
  while (queue.length && found < max && steps++ < 2e6) {
    const path = queue.shift(), v = path[path.length - 1];
    if (v === target) {
      found++;
      console.log(`path ${found} (${path.length - 1} edges):`);
      for (let k = 1; k < path.length; k++) console.log(`  ${'  '.repeat(k - 1)}${name(path[k])}   [${reasons.get(`${k === 1 ? -1 : path[k - 1]}>${path[k]}`) ?? ''}]`);
      continue;
    }
    for (const s of adj(v)) if (!notLive.has(s) && !path.includes(s)) queue.push([...path, s]);
  }
  if (!found) console.log(`${t}: no path from the roots (not live)`);
} else if (opt('--tree')) {
  const min = +opt('--tree');
  const walk = (v, d) => {
    if (v !== R) console.log(`${fmt(kept[v])} ${fmt(own[v])}  ${'  '.repeat(d)}${name(v)}`);
    for (const c of children[v].filter(c => kept[c] >= min).sort((a, b) => kept[b] - kept[a])) walk(c, d + 1);
  };
  console.log('     kept       own  node');
  walk(R, -1);
} else {
  const top = +opt('--top', 40);
  console.log('     kept       own  node (what removing it alone removes)');
  const order = vertex.filter(v => v !== R).sort((a, b) => kept[b] - kept[a]).slice(0, top);
  for (const v of order) console.log(`${fmt(kept[v])} ${fmt(own[v])}  ${name(v)}`);
}
if (!opt('--node') && !opt('--path')) {
  unattributed.sort((a, b) => b[0] - a[0]);
  const u = unattributed.reduce((s, [z]) => s + z, 0);
  console.log(`\nnot a graph node: ${u} B in ${unattributed.length} functions (generated parts and helpers the engine does not model yet), largest:`);
  for (const [z, n] of unattributed.slice(0, 15)) console.log(`${fmt(z)}  ${n}`);
}
