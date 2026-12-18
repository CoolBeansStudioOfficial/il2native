import { prepareRowProgram } from './row-program.mjs';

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
    device.pushErrorScope('validation');
    let scope = true;
    try {
        const compiler = prepareRowProgram(device, plan);
        const slots = new Map(plan.program.slots.map(s => [s.name, s.id]));
        const published = slots.get('publication'), modules = slots.get('modules');
        const buffers = compiler.sizes.map(size => allocate(size));
        const input = allocate(images.length), params = allocate(compiler.parameters.byteLength);
        const header = compiler.sizes[published], size = compiler.sizes[modules];
        const origins = slots.get('diagnosticOrigins');
        const originBytes = origins === undefined ? 0 : compiler.sizes[origins];
        const read = allocate(header + originBytes + size, GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ);
        device.queue.writeBuffer(input, 0, images);
        device.queue.writeBuffer(params, 0, compiler.parameters);
        const enc = device.createCommandEncoder();
        compiler.record(enc, input, buffers, params);
        enc.copyBufferToBuffer(buffers[published], 0, read, 0, header);
        if (originBytes) enc.copyBufferToBuffer(buffers[origins], 0, read, header, originBytes);
        enc.copyBufferToBuffer(buffers[modules], 0, read, header + originBytes, size);
        device.queue.submit([enc.finish()]);
        scope = false;
        const error = await device.popErrorScope();
        if (error) throw Error(error.message);
        await read.mapAsync(GPUMapMode.READ);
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
            return {status, bytes:bytes.slice(start, start + length), diagnostic};
        });
    } finally {
        if (scope) await device.popErrorScope();
        for (const b of owned) b.destroy();
    }
}
