// Run a module produced with the ResidentWasm.cs tool's default memory limits.
import {readFile} from 'node:fs/promises';

if (process.argv.length !== 3) throw Error('Usage: node tools/run-resident.mjs module.wasm');
const module = await WebAssembly.compile(await readFile(process.argv[2]));
const [section] = WebAssembly.Module.customSections(module, 'il2native');
const contract = new Uint8Array(section);
const [version, abi, width, required = width === 64 ? 1 : 0, used = width === 64 ? 1 : 0] = contract;
if (!section || ![3, 5].includes(contract.length) || version !== 1 || abi !== 1 ||
    ![32, 64].includes(width) || (required & ~7) || (used & ~required) ||
    Boolean(used & 1) !== (width === 64)) throw Error('Unknown resident ABI or feature contract');

// Probe binary features, not JS API names. The exnref type is 0x69.
const header = [0, 97, 115, 109, 1, 0, 0, 0];
const probes = [
    [1, 'memory64', [5, 3, 1, 4, 0]],
    [2, 'bulk memory', [1, 4, 1, 0x60, 0, 0, 3, 2, 1, 0, 5, 3, 1, 0, 0,
        10, 13, 1, 11, 0, 0x41, 0, 0x41, 0, 0x41, 0, 0xfc, 0x0b, 0, 0x0b]],
    [4, 'exnref exception handling', [1, 5, 1, 0x60, 1, 0x69, 0]],
];
for (const [bit, name, body] of probes) {
    if ((required & bit) && !WebAssembly.validate(Uint8Array.from([...header, ...body])))
        throw Error('Resident module requires unsupported ' + name);
}
const memory = new WebAssembly.Memory(width === 64 ? {address:'i64', initial:1n} : {initial:1});
const instance = await WebAssembly.instantiate(module, {env:{memory}});
instance.exports.start();
const result = instance.exports.main();
const fault = instance.exports.fault?.value ?? 0;
if (fault) {
    const names = ['','System.OverflowException','System.OutOfMemoryException',
        'System.NullReferenceException','System.IndexOutOfRangeException','System.DivideByZeroException'];
    const offset = instance.exports.faultOffset.value.toString(16).padStart(4,'0');
    console.error((names[fault] ?? 'Unknown managed fault') +
        ' at method #' + instance.exports.faultMethod.value + ' IL_' + offset);
    process.exitCode = 1;
} else {
    console.log(result);
}
