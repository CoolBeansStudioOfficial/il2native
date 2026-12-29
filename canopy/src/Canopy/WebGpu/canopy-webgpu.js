// Canopy's WebGPU back end in a browser. BrowserGpu.cs calls these. A handle is a number that C# gave, and the object it
// stands for is kept here. Operations of a recording are numbered as GpuOp in GpuApi.cs.

const devices = new Map();

// Devices are numbered here, so that Canopy keeps no state between runs. No number is used twice.
let opened = 0;
export const next = () => ++opened;

function adapterFor(preference) {
    return navigator.gpu?.requestAdapter({ powerPreference: preference });
}

export async function describe(preference) {
    const adapter = await adapterFor(preference);
    if (!adapter) return '';
    const info = adapter.info;
    if (info.isFallbackAdapter) return '';
    return info.description || `${info.vendor} ${info.architecture}`.trim() || 'graphics card';
}

export async function open(id, preference) {
    try {
        const adapter = await adapterFor(preference);
        if (!adapter) return 'There is no adapter.';

        // Everything the adapter allows: a browser otherwise gives 128 MiB to a binding and 8 storage buffers.
        const requiredLimits = {};
        for (const name in adapter.limits) requiredLimits[name] = adapter.limits[name];
        const subgroups = adapter.info.subgroupMinSize >= 8 && adapter.features.has('subgroups');
        const timestamps = adapter.features.has('timestamp-query');
        const requiredFeatures = [];
        if (subgroups) requiredFeatures.push('subgroups');
        if (timestamps) requiredFeatures.push('timestamp-query');
        const device = await adapter.requestDevice({ requiredLimits, requiredFeatures });
        const sweeps = subgroups && device.limits.maxComputeWorkgroupStorageSize >= 20 * 1024;
        // Whether the sort is the one for subgroups of 16 to 64 threads. Browsers on Windows go through D3D12, where it is faster on NVIDIA too, by a quarter.
        const wide = adapter.info.subgroupMinSize >= 16 && adapter.info.subgroupMaxSize <= 64;
        const state = { device, subgroups, sweeps, wide, timestamps, objects: new Map(), checks: [], lost: '', error: '' };
        device.lost.then(info => state.lost ||= `The device was lost. ${info.message}`);
        device.onuncapturederror = event => fail(state, event.error);
        devices.set(id, state);
        return '';
    } catch (problem) {
        return String(problem.message ?? problem);
    }
}

// Other programs use the card too. Giving up everything on it is the best chance for the next run.
function fail(state, error) {
    if (error instanceof GPUOutOfMemoryError) state.lost ||= `The device has no memory left. ${error.message}`;
    else state.error ||= error.message;
}

// Runs something and remembers to ask what was wrong with it, before the next answer is looked at.
function checked(state, work) {
    const device = state.device;
    device.pushErrorScope('out-of-memory');
    device.pushErrorScope('validation');
    try {
        work();
    } finally {
        for (let i = 0; i < 2; i++)
            state.checks.push(device.popErrorScope().then(error => error && fail(state, error), () => { }));
    }
}

export function limits(id) {
    const { device, subgroups, sweeps, wide, timestamps } = devices.get(id);
    const l = device.limits;
    return [l.maxStorageBufferBindingSize, l.maxStorageBuffersPerShaderStage, l.maxBufferSize, l.minStorageBufferOffsetAlignment,
        subgroups ? 1 : 0, timestamps ? 1 : 0, sweeps ? 1 : 0, wide ? 1 : 0];
}

export const lost = id => devices.get(id).lost;
export const error = id => devices.get(id).error;
export function clearError(id) { devices.get(id).error = ''; }

export function layout(id, handle, types, isDynamic) {
    const { device, objects } = devices.get(id);
    objects.set(handle, device.createBindGroupLayout({
        entries: Array.from(types, (type, i) => ({
            binding: i,
            visibility: GPUShaderStage.COMPUTE,
            buffer: { type: type === 4 ? 'read-only-storage' : 'storage', hasDynamicOffset: isDynamic[i] !== 0 },
        })),
    }));
}

export function pipelineLayout(id, handle, first, second) {
    const { device, objects } = devices.get(id);
    objects.set(handle, device.createPipelineLayout({ bindGroupLayouts: [objects.get(first), objects.get(second)] }));
}

export async function pipelines(id, first, texts, layout) {
    const state = devices.get(id);
    const { device, objects } = state;
    const made = texts.map((code, i) => {
        let shader;
        checked(state, () => shader = device.createShaderModule({ code }));
        return device.createComputePipelineAsync({ layout: objects.get(layout), compute: { module: shader, entryPoint: 'main' } })
            .then(pipeline => { objects.set(first + i, pipeline); return ''; }, problem => `${problem.message}\n${code}`);
    });
    const problems = await Promise.all(made);
    return problems.find(problem => problem) ?? '';
}

export function buffer(id, handle, size, usage) {
    const state = devices.get(id);
    checked(state, () => state.objects.set(handle, state.device.createBuffer({ size, usage })));
}

export function destroyBuffer(id, handle) {
    const { objects } = devices.get(id);
    objects.get(handle).destroy();
    objects.delete(handle);
}

export function write(id, handle, offset, bytes) {
    const state = devices.get(id);
    checked(state, () => state.device.queue.writeBuffer(state.objects.get(handle), offset, bytes.slice()));
}

export function group(id, handle, layout, buffers, places) {
    const state = devices.get(id);
    const { device, objects } = state;
    checked(state, () => objects.set(handle, device.createBindGroup({
        layout: objects.get(layout),
        entries: Array.from(buffers, (b, i) => ({ binding: i, resource: { buffer: objects.get(b), offset: places[2 * i], size: places[2 * i + 1] } })),
    })));
}

export function timestamps(id, handle, count) {
    const { device, objects } = devices.get(id);
    objects.set(handle, device.createQuerySet({ type: 'timestamp', count }));
}

// What to wait for until the card has done all that the queue has been given so far.
export function mark(id) {
    const state = devices.get(id);
    state.marks ??= new Map();
    const number = state.marked = (state.marked ?? 0) + 1;
    state.marks.set(number, state.device.queue.onSubmittedWorkDone().then(() => "", problem => String(problem?.message ?? problem)));
    return number;
}

export async function reached(id, number) {
    const state = devices.get(id);
    const problem = await state.marks.get(number);
    state.marks.delete(number);
    return problem;
}

export function submit(id, view) {
    const state = devices.get(id);
    const { device, objects } = state;
    const words = view.slice();
    checked(state, () => {
        const encoder = device.createCommandEncoder();
        let pass;
        for (let i = 0; i < words.length;) {
            switch (words[i++]) {
                case 0: {
                    const first = words[i++], set = words[i++];
                    pass = encoder.beginComputePass(first < 0 ? {} : {
                        timestampWrites: { querySet: objects.get(set), beginningOfPassWriteIndex: first, endOfPassWriteIndex: first + 1 },
                    });
                    break;
                }
                case 1: pass.setPipeline(objects.get(words[i++])); break;
                case 2: {
                    const group = objects.get(words[i++]);
                    pass.setBindGroup(0, group, [words[i++] >>> 0]);
                    break;
                }
                case 3: pass.setBindGroup(1, objects.get(words[i++])); break;
                case 4: pass.dispatchWorkgroups(1, 1, 1); break;
                case 5: {
                    const buffer = objects.get(words[i++]);
                    pass.dispatchWorkgroupsIndirect(buffer, words[i++]);
                    break;
                }
                case 6: pass.end(); break;
                case 7: {
                    const set = objects.get(words[i++]), count = words[i++], into = objects.get(words[i++]);
                    encoder.resolveQuerySet(set, 0, count, into, 0);
                    break;
                }
                case 8: {
                    const from = objects.get(words[i++]), at = words[i++] >>> 0, to = objects.get(words[i++]), place = words[i++] >>> 0;
                    encoder.copyBufferToBuffer(from, at * 4, to, place * 4, (words[i++] >>> 0) * 4);
                    break;
                }
                default: throw new Error(`Canopy recorded an operation ${words[i - 1]} that there is not.`);
            }
        }
        device.queue.submit([encoder.finish()]);
    });
}

// What was wrong with anything asked for so far is known when this is done.
async function settle(state) {
    const checks = state.checks;
    state.checks = [];
    await Promise.all(checks);
}

export async function map(id, handle, size) {
    const state = devices.get(id);
    const buffer = state.objects.get(handle);
    try {
        await buffer.mapAsync(GPUMapMode.READ, 0, size);
        await settle(state);
        return '';
    } catch (problem) {
        await settle(state);
        // A device that was taken away says so a little later.
        await Promise.race([state.device.lost, new Promise(done => setTimeout(done, 100))]);
        return String(problem.message ?? problem);
    }
}

export function takeMapped(id, handle, into) {
    const buffer = devices.get(id).objects.get(handle);
    into.set(new Uint8Array(buffer.getMappedRange(0, into.length)));
    buffer.unmap();
}

export function release(id, handle) { devices.get(id).objects.delete(handle); }

export function releaseTimestamps(id, handle) {
    const { objects } = devices.get(id);
    objects.get(handle).destroy();
    objects.delete(handle);
}

export function destroy(id) { devices.get(id).device.destroy(); }

export function close(id) {
    devices.get(id).device.destroy();
    devices.delete(id);
}
