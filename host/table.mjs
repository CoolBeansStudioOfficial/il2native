// Host functions as function pointers of a module (docs/PACKAGES.md, "A host's function table"). A module with no Main
// exports its function table (`__indirect_function_table`, with no greatest size): a function pointer of the program is
// an index into it, and a call through one is a call_indirect of the pointer's type. A host that hands the program its
// own functions as function pointers (an engine's callback table) puts them into the table at new indices. A table
// holds WebAssembly functions only, of the exact type the call expects, so each JavaScript function is wrapped by a
// small module generated here that imports it with that type and exports it again.
// No Node or browser API is used here: the file loads in both.

const CODES = { i32: 0x7f, i64: 0x7e, f32: 0x7d, f64: 0x7c };

function u32(out, n) { do { let b = n & 0x7f; n >>>= 7; if (n) b |= 0x80; out.push(b); } while (n); }
function name(out, s) { const b = new TextEncoder().encode(s); u32(out, b.length); out.push(...b); }
function section(out, id, body) { out.push(id); u32(out, body.length); out.push(...body); }

/** The wrapping module's bytes for signatures [{ params: ['i32', ...], results: [...] }]: function i is import
 * ("h", "<i>") and export "<i>". */
export function wrapperModule(sigs) {
  const types = [], typeOf = new Map(), typeIdx = [];
  for (const s of sigs) {
    const key = s.params.join(',') + '>' + s.results.join(',');
    if (!typeOf.has(key)) { typeOf.set(key, types.length); types.push(s); }
    typeIdx.push(typeOf.get(key));
  }
  const out = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];
  const t = [];
  u32(t, types.length);
  for (const s of types) {
    t.push(0x60);
    u32(t, s.params.length); for (const p of s.params) t.push(CODES[p]);
    u32(t, s.results.length); for (const r of s.results) t.push(CODES[r]);
  }
  section(out, 1, t);
  const im = [];
  u32(im, sigs.length);
  sigs.forEach((_, i) => { name(im, 'h'); name(im, String(i)); im.push(0x00); u32(im, typeIdx[i]); });
  section(out, 2, im);
  const ex = [];
  u32(ex, sigs.length);
  sigs.forEach((_, i) => { name(ex, String(i)); ex.push(0x00); u32(ex, i); });
  section(out, 7, ex);
  return new Uint8Array(out);
}

/** Puts host functions into a module's exported table: entries [{ params, results, fn }]; returns their indices. */
export function addHostFunctions(table, entries) {
  if (!(table instanceof WebAssembly.Table)) throw new Error('the module exports no function table (__indirect_function_table): only a module with no Main does');
  const wrapper = new WebAssembly.Instance(new WebAssembly.Module(wrapperModule(entries)),
    { h: Object.fromEntries(entries.map((e, i) => [String(i), e.fn])) });
  const at = table.grow(entries.length);
  entries.forEach((_, i) => table.set(at + i, wrapper.exports[String(i)]));
  return entries.map((_, i) => at + i);
}
