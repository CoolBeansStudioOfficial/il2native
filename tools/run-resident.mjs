// Run a module produced with the ResidentWasm.cs tool's default memory limits.
import {readFile} from 'node:fs/promises';

if (process.argv.length !== 3) throw Error('Usage: node tools/run-resident.mjs module.wasm');
const module = await WebAssembly.compile(await readFile(process.argv[2]));
const [section] = WebAssembly.Module.customSections(module, 'il2native');
const [version, abi, width] = new Uint8Array(section);
if (version !== 1 || abi !== 1 || ![32, 64].includes(width)) throw Error('Unknown resident ABI');
const memory = new WebAssembly.Memory(width === 64 ? {address:'i64', initial:1n} : {initial:1});
const instance = await WebAssembly.instantiate(module, {env:{memory}});
instance.exports.start();
const result = instance.exports.main();
const fault = instance.exports.fault?.value ?? 0;
if (fault) {
    const names = ['','System.OverflowException','System.OutOfMemoryException',
        'System.NullReferenceException','System.IndexOutOfRangeException'];
    const offset = instance.exports.faultOffset.value.toString(16).padStart(4,'0');
    console.error((names[fault] ?? 'Unknown managed fault') +
        ' at method #' + instance.exports.faultMethod.value + ' IL_' + offset);
    process.exitCode = 1;
} else {
    console.log(result);
}
