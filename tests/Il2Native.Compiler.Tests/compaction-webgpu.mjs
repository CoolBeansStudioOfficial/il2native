// Arguments are JSON fixtures from --compaction-vectors and optionally --pe-vectors.
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFile, mkdtemp, realpath, rm } from 'node:fs/promises';
import { once } from 'node:events';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve as absolute } from 'node:path';

const benchmark = ['--import-baseline','--wasm-baseline'].includes(process.argv[2]);
const vectors = benchmark ? '[]' : await readFile(process.argv[2]);
const source = await readFile(new URL('../../src/Il2Native/Compiler/Resident/webgpu.mjs', import.meta.url));
const peSources = new Map();
if (process.argv[3]) {
    peSources.set('pe.json', await readFile(process.argv[3]));
    for (const file of ['row-program.mjs','row-map.mjs','resident-wasm.mjs'])
        peSources.set(file, await readFile(new URL('../../src/Il2Native/Compiler/Resident/' + file, import.meta.url)));
}
const page = `<!doctype html><script type="module">
try {
    const { prepareCompaction } = await import('./webgpu.mjs');
    const cases = await (await fetch('./vectors')).json();
    const adapter = await navigator.gpu.requestAdapter({powerPreference:'high-performance'});
    if (!adapter || adapter.info.isFallbackAdapter) throw Error('No hardware WebGPU adapter');
    const device = await adapter.requestDevice();
    const errors = [];
    device.onuncapturederror = e => errors.push(e.error.message);
    const U = GPUBufferUsage;
    for (const { plan, input, expected } of cases) {
        device.pushErrorScope('validation');
        const { encoded, byteLength, record } = prepareCompaction(device, plan);
        const buffers = [];
        const alloc = (size, usage, mappedAtCreation = false) => {
            const buffer = device.createBuffer({size, usage, mappedAtCreation});
            buffers.push(buffer);
            return buffer;
        };
        try {
            const n = plan.count, resultBytes = (n + 1) * 4;
            const arena = alloc(byteLength, U.STORAGE | U.COPY_SRC | U.COPY_DST);
            const params = alloc(Math.max(4, encoded.byteLength), U.STORAGE | U.COPY_DST);
            const upload = alloc(byteLength + encoded.byteLength, U.COPY_SRC, true);
            const words = new Uint32Array(upload.getMappedRange());
            words.fill(0xffffffff);
            words.set(input);
            words.set(encoded, plan.wordCount);
            upload.unmap();
            const readback = alloc(resultBytes * 2, U.MAP_READ | U.COPY_DST);
            const encoder = device.createCommandEncoder();
            encoder.copyBufferToBuffer(upload, 0, arena, 0, byteLength);
            if (encoded.length) encoder.copyBufferToBuffer(upload, byteLength, params, 0, encoded.byteLength);
            record(encoder, arena, params);
            encoder.copyBufferToBuffer(arena, plan.result * 4, readback, 0, resultBytes);
            // Consume the first list as fresh marks without reading back its length or contents.
            if (n) {
                const next = alloc(n * 4, U.COPY_SRC | U.COPY_DST);
                encoder.copyBufferToBuffer(arena, (plan.result + 1) * 4, next, 0, n * 4);
                encoder.copyBufferToBuffer(next, 0, arena, 0, n * 4);
            }
            record(encoder, arena, params);
            encoder.copyBufferToBuffer(arena, plan.result * 4, readback, resultBytes, resultBytes);
            device.queue.submit([encoder.finish()]);
            const validation = await device.popErrorScope();
            if (validation) throw Error(validation.message);
            await readback.mapAsync(GPUMapMode.READ);
            const actual = new Uint32Array(readback.getMappedRange());
            const second = Array(n + 1).fill(0);
            for (let i = 0; i < n; i++) if (expected[i + 1]) second[++second[0]] = i;
            expected.concat(second).forEach((value,i) => {
                if (actual[i] !== value) throw Error('Mismatch for ' + n + ' rows at ' + i);
            });
        } finally {
            for (const buffer of buffers) buffer.destroy();
        }
    }
    let closed = 0, pendingInitializers = 0;
    let peRows = 0, executed = 0;
    let constants = 0;
    let typed = 0;
    let kernels = 0, dispatches = 0, importWorkers = 0;
    const timings = [];
    if (${benchmark}) {
        const {prepareRowProgram} = await import('./row-program.mjs');
        for (const {plan, arena, methods, resident, legacy, expected} of await (await fetch('./pe.json')).json()) {
            const images = Uint8Array.from(atob(arena), c => c.charCodeAt(0));
            const start = performance.now();
            const batch = prepareRowProgram(device, plan);
            const alloc = size => device.createBuffer({size, usage:U.STORAGE | U.COPY_SRC | U.COPY_DST});
            const buffers = batch.sizes.map(alloc);
            const input = alloc(images.length), params = alloc(batch.parameters.byteLength);
            const graph = plan.program.slots.find(s => s.name === 'graph');
            const modules = plan.program.slots.find(s => s.name === 'modules');
            const publication = plan.program.slots.find(s => s.name === 'publication');
            const bytes = modules ? (modules.width+2)*plan.count*4 : (plan.count+1)*4;
            const read = device.createBuffer({size:bytes, usage:U.COPY_DST | U.MAP_READ});
            const samples = [];
            let first;
            for (let iteration = 0; iteration < 26; iteration++) {
                const before = performance.now();
                device.queue.writeBuffer(input, 0, images);
                device.queue.writeBuffer(params, 0, batch.parameters);
                const enc = device.createCommandEncoder();
                batch.record(enc, input, buffers, params);
                if (modules) {
                    enc.copyBufferToBuffer(buffers[publication.id], 0, read, 0, plan.count*8);
                    enc.copyBufferToBuffer(buffers[modules.id], 0, read, plan.count*8, modules.width*4*plan.count);
                } else {
                    enc.copyBufferToBuffer(buffers[plan.program.marks], plan.result*4, read, 0, 4);
                    for (let i = 1; i <= plan.count; i++)
                        enc.copyBufferToBuffer(buffers[graph.id], (graph.width*i-1)*4, read, i*4, 4);
                }
                device.queue.submit([enc.finish()]);
                await read.mapAsync(GPUMapMode.READ);
                const values = new Uint32Array(read.getMappedRange());
                let artifacts;
                if (modules) {
                    artifacts = Array.from({length:plan.count}, (_, i) => {
                        if (values[i*2] || !values[i*2+1]) throw Error('Compilation failure ' + values[i*2]);
                        return new Uint8Array(values.buffer, plan.count*8 + modules.width*4*i, values[i*2+1]).slice();
                    });
                } else if (values[0] || values.subarray(1).some(n => n !== methods)) throw Error('Import mismatch');
                read.unmap();
                if (iteration === 0) first = performance.now() - start;
                if (iteration >= 7) samples.push(performance.now() - before);
                if (modules && iteration === 0) {
                    const decode = s => Uint8Array.from(atob(s), c => c.charCodeAt(0));
                    const reference = decode(resident);
                    for (const artifact of artifacts)
                        if (artifact.length !== reference.length || artifact.some((x,i) => x !== reference[i]))
                            throw Error('Module mismatch');
                    for (const module of [decode(legacy), artifacts[0]]) {
                        const memory = new WebAssembly.Memory({initial:1});
                        const instance = new WebAssembly.Instance(new WebAssembly.Module(module),
                            {env:{memory}, il2native:{memory}});
                        if (instance.exports.main() !== expected) throw Error('Bad benchmark result');
                    }
                }
            }
            timings.push({methods,count:plan.count,first,median:samples.sort((a,b) => a-b)[9]});
            for (const b of [...buffers, input, params, read]) b.destroy();
        }
    } else if (${peSources.size > 0}) {
        const {prepareRowProgram} = await import('./row-program.mjs');
        const {plan, maps, exceptionMap, wasm, graphRows, methodDependencies, signatures, arena, expected, metadata, bodies, ssa, dependencies, closure, moduleBodies, ownerBodies, diagnostics} =
            await (await fetch('./pe.json')).json();
        const images = Uint8Array.from(atob(arena), c => c.charCodeAt(0));
        device.pushErrorScope('validation');
        const batch = prepareRowProgram(device, plan);
        kernels = plan.program.kernels.length;
        dispatches = plan.program.dispatches.length;
        const storage = size => device.createBuffer({size, usage:U.STORAGE | U.COPY_SRC | U.COPY_DST});
        const {prepareRowMap} = await import('./row-map.mjs');
        for (const {arena: sampleArena, input: sampleInput, variants} of [maps, exceptionMap]) {
            const samples = Uint8Array.from(atob(sampleArena), c => c.charCodeAt(0));
            const data = storage(samples.byteLength);
            const args = storage(sampleInput.length * 4);
            device.queue.writeBuffer(data, 0, samples);
            device.queue.writeBuffer(args, 0, new Uint32Array(sampleInput));
            for (const {shader, answers} of variants) {
                const dst = storage(answers.length * 4);
                const read = device.createBuffer({size:dst.size, usage:U.MAP_READ | U.COPY_DST});
                const enc = device.createCommandEncoder();
                prepareRowMap(device, answers.length / shader.outputWidths[0], shader).record(enc, data, args, dst);
                enc.copyBufferToBuffer(dst, 0, read, 0, dst.size);
                device.queue.submit([enc.finish()]);
                await read.mapAsync(GPUMapMode.READ);
                const values = new Uint32Array(read.getMappedRange());
                answers.forEach((value,i) => {
                    if (values[i] !== value) throw Error('Row map mismatch at ' + i);
                });
                read.destroy();
                dst.destroy();
            }
            data.destroy();
            args.destroy();
        }
        const input = storage(images.length);
        const buffers = batch.sizes.map(storage);
        // A previous build may have left arbitrary words in reused storage.
        for (const buffer of buffers)
            device.queue.writeBuffer(buffer, 0, new Uint32Array(buffer.size / 4).fill(0xdeadbeef));
        const scratch = buffers[plan.program.marks];
        const slots = new Map(plan.program.slots.map(slot => [slot.name, slot.id]));
        const params = storage(batch.parameters.byteLength);
        const upload = device.createBuffer({size:input.size + params.size, usage:U.COPY_SRC, mappedAtCreation:true});
        const bytes = new Uint8Array(upload.getMappedRange());
        bytes.set(images);
        bytes.set(new Uint8Array(batch.parameters.buffer), images.length);
        upload.unmap();
        const outputs = ['headers','methods','bodies','ssa','dependencies','closure','moduleBodies','ownerBodies','methodDependencies','signatures']
            .map(name => [buffers[slots.get(name)], batch.sizes[slots.get(name)]]);
        const outputBytes = outputs.reduce((sum, [, size]) => sum + size, 0);
        const dependencySlot = slots.get('methodDependencies');
        const producer = plan.program.dispatches.find(step => step.buffers.at(-1) === dependencySlot);
        if (!producer || plan.program.kernels[producer.kernel].parts < 43 ||
            methodDependencies.length * 4 !== batch.sizes[dependencySlot])
            throw Error('Missing intra-assembly method dispatch');
        const importer = plan.program.dispatches.find(step => step.buffers.includes(slots.get('graph')));
        importWorkers = plan.program.kernels[importer.kernel].team;
        if (!(importWorkers > 1 && importWorkers < 12))
            throw Error('Expected cooperative SSA import spanning multiple batches');
        const graph = buffers[slots.get('graph')];
        const graphOffset = outputBytes + diagnostics.length * 4;
        const result = device.createBuffer({size:graphOffset + graph.size,
            usage:U.MAP_READ | U.COPY_DST});
        const commands = device.createCommandEncoder();
        commands.copyBufferToBuffer(upload, 0, input, 0, input.size);
        commands.copyBufferToBuffer(upload, input.size, params, 0, params.size);
        batch.record(commands, input, buffers, params);
        let resultOffset = 0;
        for (const [buffer, size] of outputs) {
            commands.copyBufferToBuffer(buffer, 0, result, resultOffset, size);
            resultOffset += size;
        }
        commands.copyBufferToBuffer(scratch, plan.result * 4, result, outputBytes, diagnostics.length * 4);
        commands.copyBufferToBuffer(graph, 0, result, graphOffset, graph.size);
        device.queue.submit([commands.finish()]);
        const validation = await device.popErrorScope();
        if (validation) throw Error(validation.message);
        await Promise.race([result.mapAsync(GPUMapMode.READ), device.lost.then(info => {
            throw Error('Device lost: ' + info.reason + ' ' + info.message);
        })]);
        const actual = new Uint32Array(result.getMappedRange());
        if ([expected,metadata,bodies,ssa,closure,moduleBodies,ownerBodies].some(values => values.length !== plan.count * 8) ||
            dependencies.length !== plan.count * 4 ||
            diagnostics.length !== plan.count + 1) throw Error('Invalid import oracle length');
        expected.concat(metadata, bodies, ssa, dependencies, closure, moduleBodies, ownerBodies, methodDependencies, signatures, diagnostics).forEach((value,i) => {
            if (actual[i] !== value) throw Error('PE word ' + i + ' expected ' + value + ' got ' + actual[i]);
        });
        peRows = plan.count;
        const bodyStart = peRows * 16;
        const ssaStart = peRows * 24;
        for (let i = 0; i < peRows; i++) constants += actual[bodyStart + i * 8 + 6];
        for (let i = 0; i < peRows; i++) if (actual[ssaStart + i * 8 + 1]) typed++;
        if (typed !== graphRows.length) throw Error('Missing graph audit rows');
        for (let lane = 0; lane < peRows; lane++) {
            const end = graphOffset / 4 + (lane + 1) * (graph.size / 4 / peRows) - 1;
            if (!actual[ssaStart + lane * 8 + 1] && actual[end])
                throw Error('Rejected lane exposed a method directory ' + lane);
        }
        for (const {lane, words, directory} of graphRows) {
            const base = graphOffset / 4 + lane * (graph.size / 4 / peRows);
            const tail = base + graph.size / 4 / peRows - directory.length;
            directory.forEach((value,i) => {
                if (actual[tail+i] !== value) throw Error('Directory mismatch at lane ' + lane + ' word ' + i);
            });
            words.forEach((value,i) => {
                if (actual[base+i] !== value)
                    throw Error('Graph lane ' + lane + ' word ' + i + ' expected ' + value + ' got ' + actual[base+i]);
            });
        }

        const closureStart = peRows * 36;
        for (let i = 0; i < peRows; i++) {
            const status = actual[closureStart + i * 8];
            if (status === 0 && actual[closureStart + i * 8 + 1]) closed++;
            if (status === 11) pendingInitializers++;
        }
        if (!closed || !pendingInitializers) throw Error("Missing initializer coverage");
        const acceptedConstants = graphRows.filter(({lane}) => actual[ssaStart + lane * 8 + 1] === 1).length;
        if (!acceptedConstants || acceptedConstants >= constants || typed === acceptedConstants)
            throw Error('Missing constant or control flow coverage');
        for (const buffer of [upload,input,params,...buffers,result]) buffer.destroy();
        // Run the production catalog kernel by itself as a test, so we can
        // compare module-version words with the .NET oracle after completion.
        const versions = wasm.moduleVersions;
        const versionImages = Uint8Array.from(atob(versions.arena), c => c.charCodeAt(0));
        const versionSource = storage(versionImages.byteLength);
        const versionTarget = storage(versions.expected.length * versions.stride * 4);
        const versionRead = device.createBuffer({size:versionTarget.size, usage:U.MAP_READ | U.COPY_DST});
        device.queue.writeBuffer(versionSource, 0, versionImages);
        const versionEncoder = device.createCommandEncoder();
        prepareRowMap(device, versions.count, versions.shader).record(versionEncoder, versionSource, versionTarget);
        versionEncoder.copyBufferToBuffer(versionTarget, 0, versionRead, 0, versionTarget.size);
        device.queue.submit([versionEncoder.finish()]);
        await versionRead.mapAsync(GPUMapMode.READ);
        const versionWords = new Uint32Array(versionRead.getMappedRange());
        for (const [row, expectedVersion] of versions.expected.entries()) {
            const offset = row * versions.stride + versions.first;
            if (expectedVersion.some((word, i) => word !== versionWords[offset + i]))
                throw Error('Module version mismatch in catalog row ' + row);
        }
        versionRead.unmap();
        for (const buffer of [versionSource,versionTarget,versionRead]) buffer.destroy();
        await fetch('./imported', {method:'POST'});
        const {compileResident, ResidentAttemptFailure} = await import('./resident-wasm.mjs');
        const linkedArtifacts = await compileResident(device, wasm.linked.upload);
        const [linked, wrong, reverse, cyclic, constrained] = linkedArtifacts;
        function compareDiagnostic(actual, expected, label) {
            for (const field of ["id", "severity", "message"]) {
                if (actual?.[field] !== expected?.[field]) throw Error(label + " diagnostic " + field);
            }
            for (const field of ["assemblyIndex", "methodToken", "assemblyName", "methodName"]) {
                if (actual?.origin?.[field] !== expected?.origin?.[field]) throw Error(label + " diagnostic origin " + field);
            }
        }
        for (const [lane, {diagnostic}] of linkedArtifacts.entries()) {
            compareDiagnostic(diagnostic, wasm.linked.diagnostics[lane], "Linked lane " + lane);
        }
        const expectedModule = Uint8Array.from(atob(wasm.linked.module), c => c.charCodeAt(0));
        if (linked.status !== 0 || linked.bytes.length !== expectedModule.length ||
            linked.bytes.some((v,i) => v !== expectedModule[i])) throw Error('Linked artifact mismatch ' + linked.status);
        if (reverse.status !== 0 || reverse.bytes.length !== expectedModule.length ||
            reverse.bytes.some((v,i) => v !== expectedModule[i])) throw Error('Reference order changed artifact');
        if (wrong.status !== wasm.linked.unresolved || wrong.bytes.length) throw Error('Wrong assembly identity accepted');
        if (cyclic.status !== wasm.linked.unresolved || cyclic.bytes.length) throw Error('Cyclic TypeRef scope accepted');
        if (constrained.status !== wasm.linked.unsupported || constrained.bytes.length) throw Error('Unproved linked constraint accepted');
        const multi = await WebAssembly.instantiate(linked.bytes, {env:{memory:new WebAssembly.Memory({initial:1})}});
        multi.instance.exports.start();
        if (multi.instance.exports.main() !== wasm.linked.expected) throw Error('Wrong linked result');
        executed++;
        await fetch('./linked', {method:'POST'});
        // A separate complete build reads back the frozen id map for audit.
        // Normal builds still publish only their final artifacts.
        const stable = wasm.stableMethods;
        const stablePlan = stable.upload.plan;
        const stableProgram = prepareRowProgram(device, stablePlan);
        const stableImages = Uint8Array.from(atob(stable.upload.arena), c => c.charCodeAt(0));
        const stableInput = storage(stableImages.byteLength);
        const stableParams = storage(stableProgram.parameters.byteLength);
        const stableRows = stableProgram.sizes.map(storage);
        const stableIds = stablePlan.program.slots.find(slot => slot.name === 'semanticIds');
        const graphAudit = stablePlan.program.slots.find(slot => slot.name === 'graph');
        const stableSize = stableRows[stableIds.id].size;
        const stableResult = device.createBuffer({size:stableSize + stablePlan.count * 4, usage:U.MAP_READ | U.COPY_DST});
        device.queue.writeBuffer(stableInput, 0, stableImages);
        device.queue.writeBuffer(stableParams, 0, stableProgram.parameters);
        const stableEncoder = device.createCommandEncoder();
        stableProgram.record(stableEncoder, stableInput, stableRows, stableParams);
        stableEncoder.copyBufferToBuffer(stableRows[stableIds.id], 0, stableResult, 0, stableSize);
        for (let lane = 0; lane < stablePlan.count; lane++)
            stableEncoder.copyBufferToBuffer(stableRows[graphAudit.id], (lane * graphAudit.width + stable.templateIndex) * 4,
                stableResult, stableSize + lane * 4, 4);
        device.queue.submit([stableEncoder.finish()]);
        await stableResult.mapAsync(GPUMapMode.READ);
        const stableWords = new Uint32Array(stableResult.getMappedRange());
        for (const [lane, expected] of stable.expected.entries())
            if (expected.some((id, physical) =>
                stableWords[lane * stable.stride + physical * stable.ordinalStride + stable.inverse] !== id))
                throw Error('Semantic method identities disagree with the independent order in lane ' + lane);
        if (stable.decoded.some((count, lane) => stableWords[stableSize / 4 + lane] !== count))
            throw Error('Unexpected template decoding count on the device');
        stableResult.unmap();
        for (const buffer of [stableInput,stableParams,...stableRows,stableResult]) buffer.destroy();
        await fetch('./stable', {method:'POST'});
        async function rejectAttempt(promise, expected) {
            try { await promise; }
            catch (error) {
                if (error instanceof ResidentAttemptFailure && error.kind === expected) return;
                throw error;
            }
            throw Error('Failed attempt returned an artifact: ' + expected);
        }
        const fresh = await compileResident(device, stable.upload);
        // One test-only dispatch corrupts lane zero after discovery. The actual
        // freeze, diagnostics, planner, and final publisher are left untouched.
        const broken = structuredClone(stable.upload);
        const program = broken.plan.program;
        const freezeSlot = program.slots.find(slot => slot.name === 'frozen');
        const freezeAt = program.dispatches.findIndex(step => {
            const kernel = program.kernels[step.kernel];
            return step.buffers.slice(kernel.inputWidths.length).includes(freezeSlot.id);
        });
        if (freezeAt < 0) throw Error('Missing actual freeze dispatch');
        const {cell, caller, witness} = stable.miss;
        const edit = program.kernels.length;
        program.kernels.push({inputWidths:[], outputWidths:[graphAudit.width], usesArena:false,
            code:'@group(0) @binding(0) var<storage, read_write> g: array<u32>;' +
                'fn apply_row(row: u32) { if (row == 0u) { g[' + cell + 'u] = 3u; } }'});
        program.dispatches.splice(freezeAt, 0, {kernel:edit, buffers:[graphAudit.id], update:graphAudit.id});
        const checked = await compileResident(device, broken);
        const rejected = checked[0];
        if (rejected.status !== 16 || rejected.bytes.length || rejected.diagnostic?.id !== 'ILN1016' ||
            rejected.diagnostic?.origin?.methodToken !== caller ||
            Object.entries(witness).some(([key, value]) => rejected.diagnostic.dependencyMiss?.[key] !== value))
            throw Error('WebGPU freeze did not publish the exact missing-declaration witness');
        for (const [index, lane] of checked.entries())
            if (index && (lane.status || lane.bytes.length !== fresh[index].bytes.length ||
                lane.bytes.some((v, i) => v !== fresh[index].bytes[i])))
                throw Error('One rejected declaration changed another lane');
        const lostAdapter = await navigator.gpu.requestAdapter({powerPreference:'high-performance'});
        if (!lostAdapter || lostAdapter.info.isFallbackAdapter) throw Error('No second hardware adapter handle');
        const doomed = await lostAdapter.requestDevice();
        const failed = compileResident(doomed, stable.upload);
        doomed.destroy();
        await rejectAttempt(failed, 'device-lost');

        // The instrumented encoder submits the unchanged prefix including
        // the selected production dispatch, then destroys only that test
        // device before any successor dispatch or readback can be submitted.
        function loseAfterDispatch(testDevice, ordinal, signal) {
            return new Proxy(testDevice, {
                get(target, key) {
                    if (key !== 'createCommandEncoder') {
                        const value = Reflect.get(target, key, target);
                        return typeof value === 'function' ? value.bind(target) : value;
                    }
                    return (...args) => {
                        let encoder = target.createCommandEncoder(...args);
                        let step = 0;
                        return new Proxy(encoder, {
                            get(_, method) {
                                if (method !== 'beginComputePass') {
                                    const value = Reflect.get(encoder, method, encoder);
                                    return typeof value === 'function' ? value.bind(encoder) : value;
                                }
                                return (...descriptor) => {
                                    const pass = encoder.beginComputePass(...descriptor);
                                    if (step++ !== ordinal) return pass;
                                    return new Proxy(pass, {
                                        get(targetPass, name) {
                                            if (name === 'end') return () => {
                                                targetPass.end();
                                                target.queue.submit([encoder.finish()]);
                                                signal();
                                                target.destroy();
                                                encoder = target.createCommandEncoder(...args);
                                            };
                                            const value = Reflect.get(targetPass, name, targetPass);
                                            return typeof value === 'function' ? value.bind(targetPass) : value;
                                        }
                                    });
                                };
                            }
                        });
                    };
                }
            });
        }
        for (const symbol of ['graph', 'solution', 'encoded']) {
            const id = stablePlan.program.slots.find(slot => slot.name === symbol).id;
            const ordinal = stablePlan.program.dispatches.findIndex(step =>
                step.buffers.slice(stablePlan.program.kernels[step.kernel].inputWidths.length).includes(id));
            if (ordinal < 0) throw Error('Missing production dispatch for ' + symbol);
            const disposableAdapter = await navigator.gpu.requestAdapter({powerPreference:'high-performance'});
            if (!disposableAdapter || disposableAdapter.info.isFallbackAdapter) throw Error('No spare hardware adapter');
            const testDevice = await disposableAdapter.requestDevice();
            let submitted = false;
            try {
                const subject = loseAfterDispatch(testDevice, ordinal, () => { submitted = true; });
                await rejectAttempt(compileResident(subject, stable.upload), 'device-lost');
                if (!submitted) throw Error('Did not submit ' + symbol + ' before device loss');
            } finally { testDevice.destroy(); }
        }
        function deviceWithLimits(overrides) {
            const limits = new Proxy(device.limits, {
                get(target, key) {
                    return Object.hasOwn(overrides, key) ? overrides[key] : Reflect.get(target, key, target);
                }
            });
            return new Proxy(device, {
                get(target, key) {
                    if (key === 'limits') return limits;
                    const value = Reflect.get(target, key, target);
                    return typeof value === 'function' ? value.bind(target) : value;
                }
            });
        }
        await rejectAttempt(compileResident(deviceWithLimits({maxStorageBuffersPerShaderStage:1}), stable.upload), 'capacity');
        await rejectAttempt(compileResident(deviceWithLimits({maxComputeWorkgroupsPerDimension:1}), stable.upload), 'capacity');
        const readback = ['publication','diagnosticOrigins','modules']
            .map(name => stablePlan.program.slots.find(slot => slot.name === name).id)
            .reduce((n, id) => n + stableProgram.sizes[id], 0);
        const maxIndividual = Math.max(stableImages.byteLength, stableProgram.parameters.byteLength, ...stableProgram.sizes);
        if (readback <= maxIndividual) throw Error('Missing independent readback limit fixture');
        await rejectAttempt(compileResident(deviceWithLimits({maxBufferSize:readback - 1}), stable.upload), 'capacity');
        const padded = btoa(atob(stable.upload.arena).padEnd(maxIndividual + 4, String.fromCharCode(0)));
        await rejectAttempt(compileResident(deviceWithLimits({maxStorageBufferBindingSize:maxIndividual}),
            {...stable.upload, arena:padded}), 'capacity');
        const badGeometry = structuredClone(stable.upload);
        badGeometry.plan.program.kernels[0].team = 0;
        await rejectAttempt(compileResident(device, badGeometry), 'invariant');
        const tooBig = structuredClone(stable.upload);
        tooBig.plan.program.slots[0].width = Math.floor(device.limits.maxStorageBufferBindingSize / (stablePlan.count * 4)) + 1;
        await rejectAttempt(compileResident(device, tooBig), 'capacity');
        const corrupt = structuredClone(stable.upload);
        corrupt.plan.program.dispatches[0].buffers = [];
        await rejectAttempt(compileResident(device, corrupt), 'invariant');
        const retried = await compileResident(device, stable.upload);
        for (const [lane, {status, bytes}] of retried.entries())
            if (status || bytes.length !== fresh[lane].bytes.length || bytes.some((v,i) => v !== fresh[lane].bytes[i]))
                throw Error('A fresh build observed a failed attempt in lane ' + lane);
        await fetch('./attempts', {method:'POST'});
        const artifacts = await compileResident(device, wasm.upload);
        for (const [lane, {status, bytes, diagnostic}] of artifacts.entries()) {
            const test = wasm.cases[lane];
            compareDiagnostic(diagnostic, test.diagnostic, "Single-assembly lane " + lane);
            const reference = Uint8Array.from(atob(test.bytes), c => c.charCodeAt(0));
            if (status !== test.status || bytes.length !== reference.length || bytes.some((v,i) => v !== reference[i]))
                throw Error('WASM mismatch at lane ' + lane + ' status ' + status + ' length ' + bytes.length +
                    ' expected ' + reference.length + ' first difference ' + bytes.findIndex((v,i) => v !== reference[i]));
            if (status) continue;
            const {instance} = await WebAssembly.instantiate(bytes, {env:{memory:new WebAssembly.Memory({initial:1})}});
            instance.exports.start();
            if (lane === 1 && (instance.exports.twice(-21) !== -42 || instance.exports.nothing() !== undefined ||
                instance.exports['δοκιμή'](20) !== 41)) throw Error('Incorrect multi-batch export');
            if (lane === 0 || test.library) {
                if (('main' in instance.exports) === test.library) throw Error('Incorrect CLI entry presence');
                for (const [x,n,y] of wasm.bits)
                    if (instance.exports['bits_λ'](x,n) !== y) throw Error('Wrong i32 export result');
                for (const [x,n,y] of wasm.wide)
                    if (instance.exports.wide_64(+n,BigInt(x)) !== BigInt(y)) throw Error('Wrong i64 export result');
            }
            if (!test.library && instance.exports.main() !== test.expected) throw Error('Wrong WASM result for lane ' + lane);
            if ((instance.exports.fault?.value ?? 0) !== test.fault) throw Error('Wrong fault for lane ' + lane);
            executed++;
        }
        await fetch('./wasm32', {method:'POST'});
        const native64 = await compileResident(device, wasm.wideNative.upload);
        for (const [lane, {status, bytes}] of native64.entries()) {
            const reference = Uint8Array.from(atob(wasm.wideNative.artifacts[lane]), c => c.charCodeAt(0));
            if (status || bytes.length !== reference.length || bytes.some((v,i) => v !== reference[i]))
                throw Error('Wasm64 native integer artifact mismatch at lane ' + lane);
        }
    }
    await device.queue.onSubmittedWorkDone();
    if (errors.length || (!cases.length && !timings.length)) throw Error(errors.join(' ') || 'No cases');
    await fetch('./pass', {method:'POST', body:JSON.stringify({timings,executed,cases:cases.length,peRows,kernels,dispatches,importWorkers,constants,typed,closed,pendingInitializers,
        vendor:adapter.info.vendor, architecture:adapter.info.architecture})});
} catch (e) {
    await fetch('./fail', {method:'POST', body:String(e) + ' ' + e.stack});
}
</script>`;
const prefix = '/' + randomUUID() + '/';
const profile = await mkdtemp(join(await realpath(tmpdir()), 'il2native-webgpu-'));
const { promise, resolve, reject } = Promise.withResolvers();
let stage = 'import';
const server = createServer((req, res) => {
    if (!req.url.startsWith(prefix)) return res.writeHead(404).end();
    const key = req.url.slice(prefix.length);
    if (key === '') return res.writeHead(200, {'Content-Type':'text/html; charset=utf-8'}).end(page);
    if (key === 'webgpu.mjs') return res.writeHead(200, {'Content-Type':'text/javascript'}).end(source);
    if (peSources.has(key)) return res.writeHead(200, {'Content-Type':key.endsWith('.mjs') ? 'text/javascript' : 'application/json'}).end(peSources.get(key));
    if (key === 'vectors') return res.writeHead(200, {'Content-Type':'application/json'}).end(vectors);
    if (req.method === 'POST' && !benchmark &&
        ((stage === 'import' && key === 'imported') || (stage === 'link' && key === 'linked') ||
         (stage === 'stable method audit' && key === 'stable') ||
         (stage === 'failed attempt audit' && key === 'attempts') ||
         (stage === 'single-assembly compilation' && key === 'wasm32'))) {
        console.log('Completed WebGPU ' + stage);
        stage = key === 'imported' ? 'link' : key === 'linked' ? 'stable method audit' :
                key === 'stable' ? 'failed attempt audit' :
                key === 'attempts' ? 'single-assembly compilation' : 'wasm64 equivalence';
        timer.refresh();
        return res.end();
    }
    if (req.method !== 'POST' || !['pass','fail'].includes(key)) return res.writeHead(404).end();
    let body = '';
    req.on('data', chunk => { if (body.length < 4096) body += chunk; });
    req.on('end', () => {
        res.end();
        if (key === 'pass') resolve(body);
        else reject(Error(body));
    });
});
await new Promise((ok, fail) => server.once('error', fail).listen(0, '127.0.0.1', ok));
const browser = spawn(process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe',
    ['--headless', '--enable-gpu', ...(benchmark ? ['--use-angle=d3d11','--ignore-gpu-blocklist','--enable-unsafe-webgpu'] : []), '--no-first-run', '--disable-extensions', '--disable-background-networking',
     '--user-data-dir=' + profile, 'http://127.0.0.1:' + server.address().port + prefix],
    { windowsHide:true, stdio:'ignore' });
browser.once('error', reject);
browser.once('exit', code => reject(Error('Browser stopped ' + code)));
const timer = setTimeout(() => reject(Error('WebGPU test timed out in ' + stage)), benchmark ? 120000 : 45000);
try {
    console.log('PASS WebGPU compaction', await promise);
} finally {
    clearTimeout(timer);
    server.close();
    server.closeAllConnections();
    if (browser.pid && browser.exitCode === null && browser.signalCode === null) {
        const exited = once(browser, 'exit');
        browser.kill();
        await exited;
    }
    if (await realpath(profile) === absolute(profile))
        await rm(profile, {recursive:true, maxRetries:5, retryDelay:200});
}
