const workgroupSize = 128;

function shader(count) {
    return /* wgsl */`
const COUNT: u32 = ${count}u;
@group(0) @binding(0) var<storage, read> signatures: array<u32>;
@group(0) @binding(1) var<storage, read> bodies: array<u32>;
@group(0) @binding(2) var<storage, read> ssa: array<u32>;
@group(0) @binding(3) var<storage, read> dependencies: array<u32>;
@group(0) @binding(4) var<storage, read_write> output: array<u32>;

fn clear(row: u32) {
    for (var i = 0u; i < 8u; i++) { output[row + i] = 0u; }
}

fn bad(row: u32) {
    clear(row);
    output[row] = 0xffffffffu;
}

@compute @workgroup_size(${workgroupSize})
fn Main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let lane = gid.x;
    if (lane >= COUNT) { return; }
    let row = lane * 8u;
    let sig = lane * 4u;
    let body = lane * 8u;
    let dep = lane * 4u;
    let s = lane * 8u;

    if (ssa[s] != 0u) {
        clear(row);
        output[row] = ssa[s];
        return;
    }
    if (ssa[s + 1u] == 0u && bodies[body + 6u] == 0u) {
        var payload = false;
        for (var i = 1u; i < 8u; i++) {
            payload = payload || ssa[s + i] != 0u;
        }
        if (payload) { bad(row); } else { clear(row); }
        return;
    }

    let codeSize = bodies[body + 3u];
    let valueBits = bodies[body + 7u];
    let opcode = ssa[s + 5u];
    let retOffset = ssa[s + 7u];
    let methodToken = signatures[sig + 3u];
    let ownerToken = dependencies[dep + 3u];
    if (signatures[sig] == 0u || bodies[body] != 0u || bodies[body + 6u] != 1u ||
        ssa[s + 1u] != 1u || ssa[s + 2u] != 1u ||
        ssa[s + 3u] != valueBits || ssa[s + 4u] != 0u ||
        opcode != 2u || ssa[s + 6u] != 0u || retOffset != codeSize - 1u ||
        !(codeSize == 2u || codeSize == 3u || codeSize == 6u) ||
        bodies[body + 4u] < 1u || bodies[body + 5u] != 0u ||
        (methodToken >> 24u) != 6u || (methodToken & 0x00ffffffu) == 0u ||
        (signatures[sig + 1u] & 0x2450u) != 0x10u ||
        (signatures[sig + 2u] & 0x1037u) != 0u) {
        bad(row);
        return;
    }

    if (dependencies[dep] != 0u) {
        clear(row);
        output[row] = dependencies[dep];
        return;
    }
    if ((ownerToken >> 24u) != 2u || (ownerToken & 0x00ffffffu) == 0u) { bad(row); return; }
    if (dependencies[dep + 1u] != 0u || dependencies[dep + 2u] != 0u) {
        clear(row);
        output[row] = 11u;
        return;
    }
    output[row] = 0u;
    output[row + 1u] = 1u;
    output[row + 2u] = methodToken;
    output[row + 3u] = ownerToken;
    output[row + 4u] = 1u;
    output[row + 5u] = ssa[s + 3u];
    output[row + 6u] = ssa[s + 4u];
    output[row + 7u] = ssa[s + 7u];
}
`;
}

export function prepareClosure(device, count) {
    if (!Number.isSafeInteger(count) || count < 0 || count > 0xffffffff / 8)
        throw new RangeError('invalid closure batch count');
    const rowBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    const signatureBytes = count * 4 * Uint32Array.BYTES_PER_ELEMENT;
    const dependencyBytes = count * 4 * Uint32Array.BYTES_PER_ELEMENT;
    if (rowBytes > device.limits.maxStorageBufferBindingSize ||
        signatureBytes > device.limits.maxStorageBufferBindingSize ||
        dependencyBytes > device.limits.maxStorageBufferBindingSize ||
        Math.ceil(count / workgroupSize) > device.limits.maxComputeWorkgroupsPerDimension)
        throw new RangeError('closure batch exceeds WebGPU limits');
    if (count === 0) return { record() {} };
    const module = device.createShaderModule({ code: shader(count) });
    const pipeline = device.createComputePipeline({
        layout: 'auto',
        compute: { module, entryPoint: 'Main' },
    });
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, signatures, bodies, ssa, dependencies, output) {
            if (!encoder || !signatures || !bodies || !ssa || !dependencies || !output)
                throw new TypeError('encoder, signatures, bodies, ssa, dependencies and output are required');
            for (const [buffer, size] of [
                [signatures, signatureBytes], [bodies, rowBytes], [ssa, rowBytes],
                [dependencies, dependencyBytes], [output, rowBytes],
            ]) {
                if (buffer.size < size || buffer.size > device.limits.maxStorageBufferBindingSize)
                    throw new RangeError('closure storage binding size is invalid');
            }
            const group = device.createBindGroup({
                layout,
                entries: [
                    { binding: 0, resource: { buffer: signatures, offset: 0, size: signatureBytes } },
                    { binding: 1, resource: { buffer: bodies, offset: 0, size: rowBytes } },
                    { binding: 2, resource: { buffer: ssa, offset: 0, size: rowBytes } },
                    { binding: 3, resource: { buffer: dependencies, offset: 0, size: dependencyBytes } },
                    { binding: 4, resource: { buffer: output, offset: 0, size: rowBytes } },
                ],
            });
            const pass = encoder.beginComputePass();
            pass.setPipeline(pipeline);
            pass.setBindGroup(0, group);
            pass.dispatchWorkgroups(Math.ceil(count / workgroupSize));
            pass.end();
        },
    };
}
