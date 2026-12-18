import { WebGpuCapacityError } from './webgpu.mjs';

// A cooperative map assigns one entire workgroup to each row.
export function prepareRowMap(device, count, {inputWidths, outputWidths, code, usesArena, parts = 1, team = 1}) {
    const groupSize = team > 1 ? team : 128;
    const items = count * parts;
    const groups = team > 1 ? items : Math.ceil(items / groupSize);
    const widths = [...inputWidths, ...outputWidths];
    const limits = device.limits;
    if (!Number.isSafeInteger(team) || team < 1 || !Number.isSafeInteger(parts) || parts < 1 ||
        !Number.isSafeInteger(count) || count < 1)
        throw new RangeError('Invalid row map dispatch geometry');
    if (groupSize > limits.maxComputeWorkgroupSizeX || groupSize > limits.maxComputeInvocationsPerWorkgroup ||
        items > 0xffffffff || groups > limits.maxComputeWorkgroupsPerDimension ||
        widths.length + Number(usesArena) > limits.maxStorageBuffersPerShaderStage)
        throw new WebGpuCapacityError('Row map exceeds WebGPU dispatch limits');
    const sizes = widths.map(width => {
        const size = width * count * 4;
        if (!Number.isSafeInteger(width) || width < 1)
            throw new RangeError('Invalid row map width');
        if (size > limits.maxStorageBufferBindingSize || size > limits.maxBufferSize || size > 0x100000000 * 4)
            throw new WebGpuCapacityError('Row map exceeds WebGPU storage limits');
        return size;
    });
    const module = device.createShaderModule({code: code + `
@compute @workgroup_size(${groupSize})
${team > 1 ? `fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) worker: u32) {
    apply_row(group.x, worker);
}` : `fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    if (id.x < ${items}u) { apply_row(id.x); }
}`}`});
    const pipeline = device.createComputePipeline({layout:'auto', compute:{module, entryPoint:'main'}});
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, ...buffers) {
            const arena = usesArena ? buffers.shift() : null;
            if (buffers.length !== sizes.length) throw new TypeError('Incorrect row buffer count');
            for (let i = inputWidths.length; i < buffers.length; i++) {
                if (buffers[i] === arena || buffers.indexOf(buffers[i]) !== i)
                    throw new TypeError('Row map outputs must be independent');
            }
            const entries = buffers.map((buffer, binding) => {
                const size = sizes[binding];
                if (!buffer || buffer.size < size) throw new RangeError('Short row buffer');
                return {binding, resource:{buffer, size}};
            });
            if (usesArena) {
                if (!arena || arena.size < count * 8)
                    throw new RangeError('Invalid row map arena');
                if (arena.size > limits.maxStorageBufferBindingSize || arena.size > limits.maxBufferSize)
                    throw new WebGpuCapacityError('Input arena exceeds WebGPU storage limits');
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
