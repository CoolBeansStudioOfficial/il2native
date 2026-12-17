import { peReads } from './pe-webgpu.mjs';

const workgroupSize = 128;

function shader(count) {
    return /* wgsl */`
const COUNT: u32 = ${count}u;
@group(0) @binding(0) var<storage, read> arena: array<u32>;
@group(0) @binding(1) var<storage, read> methods: array<u32>;
@group(0) @binding(2) var<storage, read> signatures: array<u32>;
@group(0) @binding(3) var<storage, read> bodies: array<u32>;
@group(0) @binding(4) var<storage, read_write> ssa: array<u32>;
${peReads}

fn clear(row: u32) {
    for (var i = 0u; i < 8u; i++) { ssa[row + i] = 0u; }
}

@compute @workgroup_size(${workgroupSize})
fn Main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let lane = gid.x;
    if (lane >= COUNT) { return; }
    let row = lane * 8u;
    let method = lane * 8u;
    let sig = lane * 4u;
    let body = lane * 8u;
    let bodyStatus = bodies[body];
    if (bodyStatus != 0u) {
        clear(row);
        ssa[row] = bodyStatus;
        return;
    }
    // A zero entry token denotes a library and deliberately produces no entry SSA.
    if (signatures[sig + 3u] == 0u) {
        clear(row);
        return;
    }

    let imageBase = arena[lane * 2u];
    let imageLength = arena[lane * 2u + 1u];
    let blob = methods[method + 4u];
    let blobSize = methods[method + 5u];
    let blobIndex = signatures[sig];
    if (blobIndex == 0u || blobIndex >= blobSize || !has(blob, blobSize, imageLength)) {
        clear(row);
        ssa[row] = 8u;
        return;
    }
    var cursor = blobIndex;
    let first = u8(imageBase, blob + cursor);
    var payloadLength = 0u;
    var prefixLength = 0u;
    if ((first & 0x80u) == 0u) {
        payloadLength = first;
        prefixLength = 1u;
    } else if ((first & 0xc0u) == 0x80u) {
        if (blobIndex + 2u > blobSize) {
            clear(row); ssa[row] = 8u; return;
        }
        payloadLength = ((first & 0x3fu) << 8u) | u8(imageBase, blob + cursor + 1u);
        if (payloadLength < 0x80u) { clear(row); ssa[row] = 8u; return; }
        prefixLength = 2u;
    } else if ((first & 0xe0u) == 0xc0u) {
        if (blobIndex + 4u > blobSize) {
            clear(row); ssa[row] = 8u; return;
        }
        payloadLength = ((first & 0x1fu) << 24u) |
            (u8(imageBase, blob + cursor + 1u) << 16u) |
            (u8(imageBase, blob + cursor + 2u) << 8u) |
            u8(imageBase, blob + cursor + 3u);
        if (payloadLength < 0x4000u || payloadLength > 0x1fffffffu) {
            clear(row); ssa[row] = 8u; return;
        }
        prefixLength = 4u;
    } else {
        clear(row); ssa[row] = 8u; return;
    }
    cursor += prefixLength;
    if (payloadLength == 0u || payloadLength > blobSize - cursor) {
        clear(row); ssa[row] = 8u; return;
    }
    if (bodies[body + 6u] == 0u) { clear(row); return; }
    if (payloadLength != 3u || u8(imageBase, blob + cursor) != 0u ||
        u8(imageBase, blob + cursor + 1u) != 0u ||
        u8(imageBase, blob + cursor + 2u) != 8u ||
        (signatures[sig + 1u] & 0x2450u) != 0x10u ||
        (signatures[sig + 2u] & 0x1037u) != 0u ||
        bodies[body + 5u] != 0u || bodies[body + 3u] == 0u) {
        clear(row);
        ssa[row] = 9u;
        return;
    }

    ssa[row] = 0u;
    ssa[row + 1u] = 1u;
    ssa[row + 2u] = 1u;
    ssa[row + 3u] = bodies[body + 7u];
    ssa[row + 4u] = 0u;
    ssa[row + 5u] = 2u;
    ssa[row + 6u] = 0u;
    ssa[row + 7u] = bodies[body + 3u] - 1u;
}
`;
}

export function prepareEntrySsa(device, count) {
    if (!Number.isSafeInteger(count) || count < 0 || count > 0xffffffff / 8)
        throw new RangeError('invalid entry SSA batch count');
    const rowBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    const signatureBytes = count * 4 * Uint32Array.BYTES_PER_ELEMENT;
    if (rowBytes > device.limits.maxStorageBufferBindingSize ||
        signatureBytes > device.limits.maxStorageBufferBindingSize ||
        Math.ceil(count / workgroupSize) > device.limits.maxComputeWorkgroupsPerDimension)
        throw new RangeError('entry SSA batch exceeds WebGPU limits');
    if (count === 0) return { record() {} };
    const module = device.createShaderModule({ code: shader(count) });
    const pipeline = device.createComputePipeline({
        layout: 'auto',
        compute: { module, entryPoint: 'Main' },
    });
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, images, methods, signatures, bodies, ssa) {
            if (!encoder || !images || !methods || !signatures || !bodies || !ssa)
                throw new TypeError('encoder, images, methods, signatures, bodies and ssa are required');
            if (images.size > device.limits.maxStorageBufferBindingSize)
                throw new RangeError('entry SSA image buffer exceeds WebGPU limits');
            for (const buffer of [methods, bodies, ssa]) {
                if (buffer.size < rowBytes || buffer.size > device.limits.maxStorageBufferBindingSize)
                    throw new RangeError('entry SSA storage binding size is invalid');
            }
            if (signatures.size < signatureBytes ||
                signatures.size > device.limits.maxStorageBufferBindingSize)
                throw new RangeError('entry SSA signature binding size is invalid');
            const group = device.createBindGroup({
                layout,
                entries: [
                    { binding: 0, resource: { buffer: images, offset: 0, size: images.size } },
                    { binding: 1, resource: { buffer: methods, offset: 0, size: rowBytes } },
                    { binding: 2, resource: { buffer: signatures, offset: 0, size: signatureBytes } },
                    { binding: 3, resource: { buffer: bodies, offset: 0, size: rowBytes } },
                    { binding: 4, resource: { buffer: ssa, offset: 0, size: rowBytes } },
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
