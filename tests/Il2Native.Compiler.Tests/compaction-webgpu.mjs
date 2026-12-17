// Run with the JSON fixture emitted by the test runner's --compaction-vectors command.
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
    for (const file of ['pe-webgpu.mjs','pe-batch.mjs','metadata-webgpu.mjs'])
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
    let peRows = 0;
    if (${peSources.size > 0}) {
        const {preparePeBatch} = await import('./pe-batch.mjs');
        const {plan, arena, expected, metadata, diagnostics} = await (await fetch('./pe.json')).json();
        const images = Uint8Array.from(atob(arena), c => c.charCodeAt(0));
        device.pushErrorScope('validation');
        const batch = preparePeBatch(device, plan);
        const storage = size => device.createBuffer({size, usage:U.STORAGE | U.COPY_SRC | U.COPY_DST});
        const input = storage(images.length);
        const rows = storage(batch.rowBytes);
        const methods = storage(batch.rowBytes);
        const scratch = storage(batch.scratchBytes);
        const params = storage(batch.parameters.byteLength);
        const upload = device.createBuffer({size:input.size + params.size, usage:U.COPY_SRC, mappedAtCreation:true});
        const bytes = new Uint8Array(upload.getMappedRange());
        bytes.set(images);
        bytes.set(new Uint8Array(batch.parameters.buffer), images.length);
        upload.unmap();
        const result = device.createBuffer({size:rows.size + methods.size + diagnostics.length * 4, usage:U.MAP_READ | U.COPY_DST});
        const commands = device.createCommandEncoder();
        commands.copyBufferToBuffer(upload, 0, input, 0, input.size);
        commands.copyBufferToBuffer(upload, input.size, params, 0, params.size);
        batch.record(commands, input, rows, methods, scratch, params);
        commands.copyBufferToBuffer(rows, 0, result, 0, rows.size);
        commands.copyBufferToBuffer(methods, 0, result, rows.size, methods.size);
        commands.copyBufferToBuffer(scratch, plan.result * 4, result, rows.size + methods.size, diagnostics.length * 4);
        device.queue.submit([commands.finish()]);
        const validation = await device.popErrorScope();
        if (validation) throw Error(validation.message);
        await Promise.race([result.mapAsync(GPUMapMode.READ), device.lost.then(info => {
            throw Error('Device lost: ' + info.reason + ' ' + info.message);
        })]);
        const actual = new Uint32Array(result.getMappedRange());
        expected.concat(metadata, diagnostics).forEach((value,i) => {
            if (actual[i] !== value) throw Error('PE word ' + i + ' expected ' + value + ' got ' + actual[i]);
        });
        peRows = plan.count;
        for (const buffer of [upload,input,params,rows,methods,scratch,result]) buffer.destroy();
    }
    await device.queue.onSubmittedWorkDone();
    if (errors.length || !cases.length) throw Error(errors.join(' ') || 'No cases');
    await fetch('./pass', {method:'POST', body:JSON.stringify({cases:cases.length,peRows,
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
