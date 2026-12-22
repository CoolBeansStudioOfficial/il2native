import { prepareRowProgram } from './row-program.mjs';
import { WebGpuCapacityError } from './webgpu.mjs';

// Only device loss and capacity exhaustion permit an enclosing selector to
// start another attempt. A malformed plan or invalid kernel is a defect.
export class ResidentAttemptFailure extends Error {
    constructor(kind, message, cause) {
        super(message, {cause});
        this.name = 'ResidentAttemptFailure';
        this.kind = kind;
    }
}

// One observer per device; successful attempts unsubscribe rather than
// retaining a new callback on the pending device-loss promise forever.
const watchedDevices = new WeakMap();
function watchLoss(device, notify) {
    let state = watchedDevices.get(device);
    if (!state) {
        state = {info:null, listeners:new Set()};
        watchedDevices.set(device, state);
        device.lost.then(info => {
            state.info = info;
            for (const listener of state.listeners) listener(info);
            state.listeners.clear();
        });
    }
    if (state.info) notify(state.info);
    else state.listeners.add(notify);
    return () => state.listeners.delete(notify);
}

// Run an entire pre-specialized compiler program. Only the publication table
// and finished module storage leave the device, after the last dispatch.
export async function compileResident(device, {plan, arena, diagnostics, unknownDiagnostic}) {
    const images = Uint8Array.from(atob(arena), c => c.charCodeAt(0));
    const owned = [];
    function allocate(size, usage = GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST) {
        const buffer = device.createBuffer({size, usage});
        owned.push(buffer);
        return buffer;
    }
    let scopes = 0, lossInfo, compiler;
    let finishWait;
    const lost = new Promise(resolve => { finishWait = resolve; });
    const detach = watchLoss(device, info => {
        lossInfo = info;
        finishWait({lost:true});
    });
    function lostAttempt() {
        return new ResidentAttemptFailure('device-lost', lossInfo.message || 'WebGPU device lost', lossInfo);
    }
    async function untilLost(promise) {
        const result = await Promise.race([Promise.resolve(promise).then(value => ({value})), lost]);
        if (result.lost) throw lostAttempt();
        return result.value;
    }
    function takeScope() {
        scopes--;
        return device.popErrorScope();
    }
    try {
        device.pushErrorScope('out-of-memory');
        scopes++;
        device.pushErrorScope('validation');
        scopes++;
        const limits = device.limits;
        if (images.byteLength < plan.count * 8 || images.byteLength % 4)
            throw new RangeError('Invalid input arena size');
        if (images.byteLength > Math.min(limits.maxBufferSize, limits.maxStorageBufferBindingSize))
            throw new WebGpuCapacityError('Input arena exceeds WebGPU storage limits');
        compiler = prepareRowProgram(device, plan);
        const slots = new Map(plan.program.slots.map(s => [s.name, s.id]));
        const published = slots.get('publication'), modules = slots.get('modules');
        const header = compiler.sizes[published], size = compiler.sizes[modules];
        const origins = slots.get('diagnosticOrigins');
        const originBytes = origins === undefined ? 0 : compiler.sizes[origins];
        const readbackBytes = header + originBytes + size;
        if (!Number.isSafeInteger(readbackBytes) || readbackBytes < 8)
            throw new RangeError('Missing or invalid compiler publication');
        if (readbackBytes > limits.maxBufferSize)
            throw new WebGpuCapacityError('Combined publication exceeds WebGPU readback storage');
        const buffers = compiler.sizes.map(size => allocate(size));
        const input = allocate(images.length), params = allocate(compiler.parameters.byteLength);
        const read = allocate(readbackBytes, GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ);
        device.queue.writeBuffer(input, 0, images);
        device.queue.writeBuffer(params, 0, compiler.parameters);
        const enc = device.createCommandEncoder();
        compiler.record(enc, input, buffers, params);
        enc.copyBufferToBuffer(buffers[published], 0, read, 0, header);
        if (originBytes) enc.copyBufferToBuffer(buffers[origins], 0, read, header, originBytes);
        enc.copyBufferToBuffer(buffers[modules], 0, read, header + originBytes, size);
        device.queue.submit([enc.finish()]);
        const [invalid, memory] = await untilLost(Promise.all([takeScope(), takeScope()]));
        if (invalid) throw new ResidentAttemptFailure('invariant', invalid.message, invalid);
        if (memory) throw new ResidentAttemptFailure('capacity', memory.message, memory);
        await untilLost(read.mapAsync(GPUMapMode.READ));
        const bytes = new Uint8Array(read.getMappedRange());
        const info = new DataView(bytes.buffer);
        const stride = size / plan.count, originStride = originBytes / plan.count;
        const inputDirectory = new DataView(images.buffer);
        const utf8 = new TextDecoder('utf-8', {fatal:true, ignoreBOM:true});
        return Array.from({length:plan.count}, (_, i) => {
            const status = info.getUint32(i * 8, true);
            const length = info.getUint32(i * 8 + 4, true);
            if (length > stride || (status === 0) !== (length > 0)) throw Error('Invalid module publication');
            const start = header + originBytes + i * stride;
            const code = status === 0 ? null : (diagnostics?.[status] ?? unknownDiagnostic ?? null);
            const row = header + i * originStride;
            const methodToken = originBytes ? info.getUint32(row + 4, true) : 0;
            function name(field) {
                if (originStride < 24) return null;
                const at = info.getUint32(row + field, true), length = info.getUint32(row + field + 4, true);
                if (!length) return null;
                const start = inputDirectory.getUint32(i * 8, true);
                if (at + length > inputDirectory.getUint32(i * 8 + 4, true)) throw Error('Invalid diagnostic name range');
                try { return utf8.decode(images.subarray(start + at, start + at + length)); }
                catch (error) { if (error instanceof TypeError) return null; throw error; }
            }
            const origin = methodToken ? {assemblyIndex:info.getUint32(row, true), methodToken,
                assemblyName:name(8), methodName:name(16)} : null;
            const diagnostic = code && {...code, origin};
            if (diagnostic?.id === 'ILN1016' && originStride >= 44) {
                const read = offset => info.getUint32(row + offset, true);
                diagnostic.dependencyMiss = {ilOffset:read(24), assemblyIndex:read(28), methodToken:read(32),
                    boundShape:read(36), selectedOrdinalPlusOne:read(40), rule:'DirectCallDeclaration'};
            }
            return {status, bytes:bytes.slice(start, start + length), diagnostic};
        });
    } catch (error) {
        if (error instanceof ResidentAttemptFailure) throw error;
        if (lossInfo) throw lostAttempt();
        if (error instanceof WebGpuCapacityError)
            throw new ResidentAttemptFailure('capacity', error.message, error);
        throw new ResidentAttemptFailure('invariant', error.message, error);
    } finally {
        while (scopes > 0) await takeScope().catch(() => {});
        detach();
        finishWait({lost:false});
        for (const b of owned) b.destroy();
        compiler?.destroy();
    }
}
