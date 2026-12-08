// Preloaded into the Node process that runs NativeAOT's WebAssembly build (node -r peak.cjs bench-naot.js): prints the
// module's linear memory at exit, the same measure tools/bench.mjs takes of il2native's module (a memory never shrinks).
// Some builds end the process without Node's exit event (NativeAOT-LLVM's build of il2native: neither 'exit' nor
// process.reallyExit is seen): with PEAK_FILE set, the size is also written to that file each time it has grown
// (sampled every 20 ms), so the file holds the peak however the process ends.
const { writeFileSync } = require('node:fs');
let memory = null, last = 0;
// (Emscripten may minify the export names: the memory is whichever export or import is a WebAssembly.Memory)
const mem = (o) => (o ? Object.values(o).find((v) => v instanceof WebAssembly.Memory) : undefined);
const note = (r, imports) => { const i = r.instance ?? r; memory = mem(i.exports) ?? mem(imports?.env) ?? memory; return r; };
const inst = WebAssembly.instantiate;
WebAssembly.instantiate = (m, imports) => inst.call(WebAssembly, m, imports).then((r) => note(r, imports));
if (process.env.PEAK_FILE) {
  const file = process.env.PEAK_FILE;
  const sample = () => { const n = memory?.buffer.byteLength ?? 0; if (n > last) { last = n; writeFileSync(file, String(n)); } };
  setInterval(sample, 20).unref();
  process.on('exit', sample);
}
process.on('exit', () => { if (memory) console.log('peak_bytes=' + memory.buffer.byteLength); });
