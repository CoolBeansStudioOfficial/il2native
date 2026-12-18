// Interpret artifact metadata on the WASM host side only. Compiler phase inputs
// do not depend on this module or on the current engine's capabilities.
export function readResidentWasmContract(module) {
  const sections = WebAssembly.Module.customSections(module, 'il2native');
  if (sections.length === 0) return null;
  const contract = new Uint8Array(sections[0]);
  const [version, abi, width, required = width === 64 ? 1 : 0, used = width === 64 ? 1 : 0] = contract;
  if (sections.length !== 1 || ![3, 5].includes(contract.length) || version !== 1 || abi !== 1 ||
      ![32, 64].includes(width) || (required & ~7) || (used & ~required) ||
      Boolean(used & 1) !== (width === 64)) throw Error('Unknown resident ABI or feature contract');
  return { version, abi, width, required, used };
}

// Probe binary features, not JS API names. The exnref type is 0x69.
const header = [0, 97, 115, 109, 1, 0, 0, 0];
const probes = [
    [1, 'memory64', [5, 3, 1, 4, 0]],
    [2, 'bulk memory', [1, 4, 1, 0x60, 0, 0, 3, 2, 1, 0, 5, 3, 1, 0, 0,
        10, 13, 1, 11, 0, 0x41, 0, 0x41, 0, 0x41, 0, 0xfc, 0x0b, 0, 0x0b]],
    [4, 'exnref exception handling', [1, 5, 1, 0x60, 1, 0x69, 0]],
];
export function checkRequiredWasmFeatures(required) {
  for (const [bit, name, body] of probes) {
    if ((required & bit) && !WebAssembly.validate(Uint8Array.from([...header, ...body])))
      throw Error('Resident module requires unsupported ' + name);
  }
}

export const abiVersions = Object.freeze([1]);

/** This host implements the original 32-bit startup/import ABI, not the resident startup ABI. */
export function checkAbi(module) {
  const sections = WebAssembly.Module.customSections(module, 'il2native.version');
  if (!sections.length) {
    const resident = readResidentWasmContract(module);
    if (resident) {
      checkRequiredWasmFeatures(resident.required);
      // A capable engine alone does not make our address conversions safe for memory64.
      if (resident.width === 64) throw Error('This host ABI does not support wasm64 addresses');
      throw Error('This host does not support the resident startup ABI');
    }
    return;
  }
  if (sections.length !== 1) throw Error('Duplicate il2native.version section');
  const value = new TextDecoder().decode(sections[0]);
  const m = /^abi (\d+)$/m.exec(value);
  if (!m || !abiVersions.includes(+m[1])) throw Error(`this host understands il2native ABI ${abiVersions.join(', ')}; the module says: ${value.trim().replace(/\n/g, ', ')}`);
}
