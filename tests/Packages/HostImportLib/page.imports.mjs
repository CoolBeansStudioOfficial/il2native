// The host side of HostImportLib's "page" imports (src/Il2Wasm/IL/Lower/NativeLibraries.cs, host/natives.mjs).
export default function ({ memory, exports }) {
  return {
    set_title(p) {
      const bytes = new Uint8Array(memory.buffer);
      let end = p;
      while (bytes[end]) end++;
      console.log('title: ' + new TextDecoder().decode(bytes.slice(p, end)));
    },
    add: (a, b) => a + b,
    fire: (id) => exports().page_event(id),
  };
}
