// Arguments are JSON fixtures from --compaction-vectors and optionally --pe-vectors.
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFile, mkdtemp, realpath, rm } from 'node:fs/promises';
import { once } from 'node:events';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve as absolute } from 'node:path';

const vectors = await readFile(process.argv[2]);
const source = await readFile(new URL('../../src/Il2Native/Compiler/Resident/webgpu.mjs', import.meta.url));
const peSources = new Map();
if (process.argv[3]) {
    peSources.set('pe.json', await readFile(process.argv[3]));
    for (const file of ['pe-webgpu.mjs','pe-batch.mjs','metadata-webgpu.mjs','body-webgpu.mjs',
        'ssa-webgpu.mjs','dependencies-webgpu.mjs','row-map.mjs'])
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
    let peRows = 0;
    let constants = 0;
    let typed = 0;
    if (${peSources.size > 0}) {
        const {preparePeBatch} = await import('./pe-batch.mjs');
        const {plan, maps, arena, expected, metadata, bodies, ssa, dependencies, closure, moduleBodies, ownerBodies, diagnostics} =
            await (await fetch('./pe.json')).json();
        const images = Uint8Array.from(atob(arena), c => c.charCodeAt(0));
        device.pushErrorScope('validation');
        const batch = preparePeBatch(device, plan);
        const storage = size => device.createBuffer({size, usage:U.STORAGE | U.COPY_SRC | U.COPY_DST});
        const {prepareRowMap} = await import('./row-map.mjs');
        const samples = Uint8Array.from(atob(maps.arena), c => c.charCodeAt(0));
        const data = storage(samples.byteLength);
        const args = storage(maps.input.length * 4);
        device.queue.writeBuffer(data, 0, samples);
        device.queue.writeBuffer(args, 0, new Uint32Array(maps.input));
        for (const {shader, answers} of maps.variants) {
            const dst = storage(answers.length * 4);
            const read = device.createBuffer({size:dst.size, usage:U.MAP_READ | U.COPY_DST});
            const enc = device.createCommandEncoder();
            prepareRowMap(device, answers.length, shader).record(enc, data, args, dst);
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
        const input = storage(images.length);
        const rows = storage(batch.rowBytes);
        const methods = storage(batch.rowBytes);
        const signatures = storage(plan.count * 16);
        const layouts = storage(batch.rowBytes);
        const bodyRows = storage(batch.rowBytes);
        const typedRows = storage(batch.rowBytes);
        const dependencyRows = storage(plan.count * 16);
        const initializer = storage(batch.rowBytes);
        const moduleRows = storage(batch.rowBytes);
        const ownerRows = storage(batch.rowBytes);
        const closureRows = storage(batch.rowBytes);
        const scratch = storage(batch.scratchBytes);
        const params = storage(batch.parameters.byteLength);
        const upload = device.createBuffer({size:input.size + params.size, usage:U.COPY_SRC, mappedAtCreation:true});
        const bytes = new Uint8Array(upload.getMappedRange());
        bytes.set(images);
        bytes.set(new Uint8Array(batch.parameters.buffer), images.length);
        upload.unmap();
        const outputs = [
            [rows, batch.rowBytes], [methods, batch.rowBytes], [bodyRows, batch.rowBytes],
            [typedRows, batch.rowBytes], [dependencyRows, plan.count * 16], [closureRows, batch.rowBytes],
            [moduleRows, batch.rowBytes], [ownerRows, batch.rowBytes],
        ];
        const outputBytes = outputs.reduce((sum, [, size]) => sum + size, 0);
        const result = device.createBuffer({size:outputBytes + diagnostics.length * 4,
            usage:U.MAP_READ | U.COPY_DST});
        const commands = device.createCommandEncoder();
        commands.copyBufferToBuffer(upload, 0, input, 0, input.size);
        commands.copyBufferToBuffer(upload, input.size, params, 0, params.size);
        batch.record(commands, {images:input, rows, methods, signatures, layouts, bodies:bodyRows,
            ssa:typedRows, dependencies:dependencyRows, closure:closureRows,
            initializer, moduleBodies:moduleRows, ownerBodies:ownerRows, scratch, parameters:params});
        let resultOffset = 0;
        for (const [buffer, size] of outputs) {
            commands.copyBufferToBuffer(buffer, 0, result, resultOffset, size);
            resultOffset += size;
        }
        commands.copyBufferToBuffer(scratch, plan.result * 4, result, outputBytes, diagnostics.length * 4);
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
        expected.concat(metadata, bodies, ssa, dependencies, closure, moduleBodies, ownerBodies, diagnostics).forEach((value,i) => {
            if (actual[i] !== value) throw Error('PE word ' + i + ' expected ' + value + ' got ' + actual[i]);
        });
        peRows = plan.count;
        const bodyStart = peRows * 16;
        const ssaStart = peRows * 24;
        for (let i = 0; i < peRows; i++) constants += actual[bodyStart + i * 8 + 6];
        for (let i = 0; i < peRows; i++) typed += actual[ssaStart + i * 8 + 1];

        const closureStart = peRows * 36;
        for (let i = 0; i < peRows; i++) {
            const status = actual[closureStart + i * 8];
            if (status === 0 && actual[closureStart + i * 8 + 1] === 1) closed++;
            if (status === 11) pendingInitializers++;
        }
        if (!closed || !pendingInitializers) throw Error("Missing initializer coverage");
        if (!typed || typed >= constants) throw Error('Expected both accepted and rejected constant candidates');
        for (const buffer of [upload,input,params,signatures,layouts,initializer,
            ...outputs.map(([buffer]) => buffer),scratch,result]) buffer.destroy();
    }
    await device.queue.onSubmittedWorkDone();
    if (errors.length || !cases.length) throw Error(errors.join(' ') || 'No cases');
    await fetch('./pass', {method:'POST', body:JSON.stringify({cases:cases.length,peRows,constants,typed,closed,pendingInitializers,
        vendor:adapter.info.vendor, architecture:adapter.info.architecture})});
} catch (e) {
    await fetch('./fail', {method:'POST', body:String(e) + ' ' + e.stack});
}
</script>`;
const prefix = '/' + randomUUID() + '/';
const profile = await mkdtemp(join(await realpath(tmpdir()), 'il2native-webgpu-'));
const { promise, resolve, reject } = Promise.withResolvers();
const server = createServer((req, res) => {
    if (!req.url.startsWith(prefix)) return res.writeHead(404).end();
    const key = req.url.slice(prefix.length);
    if (key === '') return res.writeHead(200, {'Content-Type':'text/html'}).end(page);
    if (key === 'webgpu.mjs') return res.writeHead(200, {'Content-Type':'text/javascript'}).end(source);
    if (peSources.has(key)) return res.writeHead(200, {'Content-Type':key.endsWith('.mjs') ? 'text/javascript' : 'application/json'}).end(peSources.get(key));
    if (key === 'vectors') return res.writeHead(200, {'Content-Type':'application/json'}).end(vectors);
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
    ['--headless', '--enable-gpu', '--no-first-run', '--disable-extensions', '--disable-background-networking',
     '--user-data-dir=' + profile, 'http://127.0.0.1:' + server.address().port + prefix],
    { windowsHide:true, stdio:'ignore' });
browser.once('error', reject);
browser.once('exit', code => reject(Error('Browser stopped ' + code)));
const timer = setTimeout(() => reject(Error('WebGPU test timed out')), 45000);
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
