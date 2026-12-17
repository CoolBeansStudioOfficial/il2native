// A fixed-width row map has one invocation per row and one private output range.
export function prepareRowMap(device, count, {inputWidths, outputWidth, code, usesArena}) {
    const groupSize = 128;
    const groups = Math.ceil(count / groupSize);
    const widths = [...inputWidths, outputWidth];
    const limits = device.limits;
    if (!Number.isSafeInteger(count) || count < 1 || groups > limits.maxComputeWorkgroupsPerDimension ||
        widths.length + Number(usesArena) > limits.maxStorageBuffersPerShaderStage)
        throw new RangeError('Row map exceeds WebGPU dispatch limits');
    const sizes = widths.map(width => {
        const size = width * count * 4;
        if (!Number.isSafeInteger(width) || width < 1 || size > limits.maxStorageBufferBindingSize ||
            size > limits.maxBufferSize || size > 0x100000000 * 4)
            throw new RangeError('Row map exceeds storage limits');
        return size;
    });
    const module = device.createShaderModule({code: code + `
@compute @workgroup_size(${groupSize})
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    if (id.x < ${count}u) { apply_row(id.x); }
}`});
    const pipeline = device.createComputePipeline({layout:'auto', compute:{module, entryPoint:'main'}});
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, ...buffers) {
            const arena = usesArena ? buffers.shift() : null;
            if (buffers.length !== sizes.length || buffers.slice(0,-1).includes(buffers.at(-1)))
                throw new TypeError('Row map requires all inputs and an independent output');
            const entries = buffers.map((buffer, binding) => {
                const size = sizes[binding];
                if (!buffer || buffer.size < size) throw new RangeError('Short row buffer');
                return {binding, resource:{buffer, size}};
            });
            if (usesArena) {
                if (!arena || arena.size < count * 8 || arena.size > limits.maxStorageBufferBindingSize ||
                    arena === buffers.at(-1))
                    throw new RangeError('Invalid row map arena');
                entries.push({binding:entries.length, resource:{buffer:arena}});
            }
            const group = device.createBindGroup({layout, entries});
            const pass = encoder.beginComputePass();
            pass.setPipeline(pipeline);
            pass.setBindGroup(0, group);
            pass.dispatchWorkgroups(groups);
            pass.end();
        }
    };
}
