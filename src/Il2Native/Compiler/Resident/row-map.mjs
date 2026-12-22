import { WebGpuCapacityError } from './webgpu.mjs';

// A cooperative map assigns one entire workgroup to each row.
// A counted map dispatches only the parts below the largest device-written
// count of any lane. The host never reads that count.
export function prepareRowMap(device, count, {inputWidths, outputWidths, code, usesArena, parts = 1, team = 1,
    countInput = -1, countIndex = 0}) {
    const counted = countInput !== -1;
    if (counted && (team !== 1 || !Number.isSafeInteger(parts) || parts < 1 ||
        !Number.isSafeInteger(countInput) || countInput < 0 || countInput >= inputWidths.length ||
        !Number.isSafeInteger(countIndex) || countIndex < 0 || countIndex >= inputWidths[countInput]))
        throw new RangeError('Invalid counted row map');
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
    let sizer = null;
    if (counted) {
        const sizing = device.createShaderModule({code: `
@group(0) @binding(0) var<storage, read> counts: array<u32>;
@group(0) @binding(1) var<storage, read_write> groups: array<u32>;
@compute @workgroup_size(1)
fn main() {
    var most = 0u;
    for (var lane = 0u; lane < ${count}u; lane++) {
        most = max(most, min(counts[lane * ${inputWidths[countInput]}u + ${countIndex}u], ${parts}u));
    }
    groups[0] = (most * ${count}u + ${groupSize - 1}u) / ${groupSize}u;
    groups[1] = 1u;
    groups[2] = 1u;
}`});
        const pipeline = device.createComputePipeline({layout:'auto', compute:{module:sizing, entryPoint:'main'}});
        sizer = {pipeline, layout:pipeline.getBindGroupLayout(0),
            groups:device.createBuffer({size:16, usage:GPUBufferUsage.STORAGE | GPUBufferUsage.INDIRECT})};
    }
    const module = device.createShaderModule({code: code + (counted ? `const lanes = ${count}u;\n` : '') + `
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
            if (sizer) {
                const sizing = encoder.beginComputePass();
                sizing.setPipeline(sizer.pipeline);
                sizing.setBindGroup(0, device.createBindGroup({layout:sizer.layout, entries:[
                    {binding:0, resource:{buffer:buffers[countInput], size:sizes[countInput]}},
                    {binding:1, resource:{buffer:sizer.groups}}]}));
                sizing.dispatchWorkgroups(1);
                sizing.end();
            }
            const pass = encoder.beginComputePass();
            pass.setPipeline(pipeline);
            pass.setBindGroup(0, group);
            if (sizer) pass.dispatchWorkgroupsIndirect(sizer.groups, 0);
            else pass.dispatchWorkgroups(groups);
            pass.end();
        },
        destroy() { sizer?.groups.destroy(); }
    };
}
