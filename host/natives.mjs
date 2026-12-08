// The native libraries a module links (SPEC 8; src/Il2Native/IL/Lower/NativeLibraries.cs): each is a WebAssembly side
// module (dylink.0) on the module's own memory, at the place the compiler reserved for it. The module's
// `il2native.natives` custom section has one line per library: name, file, memory base, stack low, stack high, table
// size. linkNatives instantiates each one before the module and gives the import object entries for them.
// No Node or browser API is used here: the bytes come from the caller's read(file).

/** The libraries a module links: [{ name, file, base, stackLow, stackHigh, tableSize }]. */
export function nativeLibraries(module) {
  const sections = WebAssembly.Module.customSections(module, 'il2native.natives');
  if (!sections.length) return [];
  return new TextDecoder().decode(sections[0]).split('\n').filter((l) => l).map((l) => {
    const [name, file, base, stackLow, stackHigh, tableSize] = l.split('\t');
    return { name, file, base: +base, stackLow: +stackLow, stackHigh: +stackHigh, tableSize: +tableSize };
  });
}

// The module's exports, once it is instantiated (bindNatives): a library's malloc and free are the module's heap's
// (the library imports il2native.alloc and il2native.free; the module exports il2native_native_alloc and il2native_native_free).
let moduleExports = null;
export function bindNatives(exports) { moduleExports = exports; }
const heap = {
  alloc: (n) => moduleExports.il2native_native_alloc(n),
  free: (p) => moduleExports.il2native_native_free(p),
};

/** Instantiates each library the module links on memory (read(file) gives its bytes, as the module's directory
 * holds them); returns { [library name]: its exports } for the module's import object. */
export function linkNatives(module, memory, read, { worker = false } = {}) {
  const linked = {};
  for (const lib of nativeLibraries(module)) {
    const libModule = new WebAssembly.Module(read(lib.file));
    // (a worker thread's instance of the library shares the data the main instance set up; a library with a stack of
    // its own has one for the main thread only so far: its calls from a worker stop with an error naming it)
    if (worker && WebAssembly.Module.imports(libModule).some((i) => i.name === '__stack_pointer')) {
      linked[lib.name] = Object.fromEntries(WebAssembly.Module.exports(libModule).map((e) => [e.name, () => { throw new Error(`native library ${lib.name} has a stack of its own and is not yet callable from a worker thread`); }]));
      continue;
    }
    const table = new WebAssembly.Table({ initial: lib.tableSize, element: 'anyfunc' });
    const env = {
      memory,
      __memory_base: new WebAssembly.Global({ value: 'i32', mutable: false }, lib.base),
      __table_base: new WebAssembly.Global({ value: 'i32', mutable: false }, 0),
      __stack_pointer: new WebAssembly.Global({ value: 'i32', mutable: true }, lib.stackHigh),
      __indirect_function_table: table,
    };
    // (a GOT entry: the address of a data symbol or the table slot of a function, of the library's own exports,
    // filled in once it is instantiated)
    const gotMem = {}, gotFunc = {};
    for (const imp of WebAssembly.Module.imports(libModule)) {
      if (imp.module === 'GOT.mem') gotMem[imp.name] = new WebAssembly.Global({ value: 'i32', mutable: true }, 0);
      else if (imp.module === 'GOT.func') gotFunc[imp.name] = new WebAssembly.Global({ value: 'i32', mutable: true }, 0);
    }
    const instance = new WebAssembly.Instance(libModule, { env, il2native: heap, 'GOT.mem': gotMem, 'GOT.func': gotFunc });
    const x = instance.exports;
    for (const [name, g] of Object.entries(gotMem)) g.value = lib.base + (x[name] instanceof WebAssembly.Global ? x[name].value : 0);
    for (const [name, g] of Object.entries(gotFunc)) { const at = table.grow(1); table.set(at, x[name]); g.value = at; }
    if (!worker) {
      x.__wasm_apply_data_relocs?.();
      x.__wasm_call_ctors?.();
      x._initialize?.();
    }
    linked[lib.name] = x;
  }
  return linked;
}

// Host imports a package declares ([WasmImportLinkage] P/Invokes, src/Il2Native/IL/Lower/NativeLibraries.cs): the
// module's `il2native.hostimports` section lists, per import module, the JavaScript file the package carried
// (`<module>.imports.mjs`, copied next to the module). Its default export takes { memory, exports } (exports() gives
// the instance's exports once it exists) and returns that import module's functions.

/** The host-import modules a module names: [{ module, file }]. */
export function hostImportFiles(module) {
  const sections = WebAssembly.Module.customSections(module, 'il2native.hostimports');
  if (!sections.length) return [];
  return new TextDecoder().decode(sections[0]).split('\n').filter((l) => l).map((l) => { const [name, file] = l.split('\t'); return { module: name, file }; });
}

/** Loads each host-import module's JavaScript (url(file) gives the URL to import) and returns { [module]: functions }. */
export async function loadHostImports(module, memory, url) {
  const linked = {};
  for (const { module: name, file } of hostImportFiles(module)) {
    const glue = await import(url(file));
    linked[name] = glue.default({ memory, exports: () => moduleExports });
  }
  return linked;
}
