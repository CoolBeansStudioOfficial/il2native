import { peReads } from './pe-webgpu.mjs';

const workgroupSize = 128;

function shader(count) {
    return /* wgsl */`
const COUNT: u32 = ${count}u;
@group(0) @binding(0) var<storage, read> arena: array<u32>;
@group(0) @binding(1) var<storage, read> headers: array<u32>;
@group(0) @binding(2) var<storage, read> methods: array<u32>;
@group(0) @binding(3) var<storage, read_write> bodies: array<u32>;
${peReads}

fn fail(row: u32) {
    for (var i = 0u; i < 8u; i++) { bodies[row + i] = 0u; }
    bodies[row] = 7u;
}

@compute @workgroup_size(${workgroupSize})
fn Main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let lane = gid.x;
    if (lane >= COUNT) { return; }
    let row = lane * 8u;
    let methodRow = lane * 8u;
    let headerRow = lane * 8u;
    let status = methods[methodRow];
    if (status != 0u) {
        for (var i = 0u; i < 8u; i++) { bodies[row + i] = 0u; }
        bodies[row] = status;
        return;
    }
    let entryOffset = methods[methodRow + 6u];
    let entryRva = methods[methodRow + 7u];
    if (entryOffset == 0u) {
        for (var i = 0u; i < 8u; i++) { bodies[row + i] = 0u; }
        return;
    }
    if (headers[headerRow] != 0u || entryRva == 0u) { fail(row); return; }
    let imageBase = arena[lane * 2u];
    let imageLength = arena[lane * 2u + 1u];
    let sectionTable = headers[headerRow + 1u];
    let sectionCount = headers[headerRow + 2u];
    let bodyFile = map_rva(imageBase, sectionTable, sectionCount, entryRva, 1u, imageLength);
    if (bodyFile == 0xffffffffu) { fail(row); return; }
    let first = u8(imageBase, bodyFile);
    let tag = first & 3u;
    var headerSize = 0u;
    var codeSize = 0u;
    var maxStack = 0u;
    var localToken = 0u;
    var extraSections = false;
    if (tag == 2u) {
        headerSize = 1u;
        codeSize = first >> 2u;
        maxStack = 8u;
    } else if (tag == 3u) {
        if ((entryRva & 3u) != 0u ||
            map_rva(imageBase, sectionTable, sectionCount, entryRva, 12u, imageLength) != bodyFile) {
            fail(row); return;
        }
        let flagsAndSize = u16(imageBase, bodyFile);
        let dwords = flagsAndSize >> 12u;
        if (dwords < 3u) { fail(row); return; }
        headerSize = dwords * 4u;
        if (map_rva(imageBase, sectionTable, sectionCount, entryRva, headerSize, imageLength) != bodyFile) {
            fail(row); return;
        }
        maxStack = u16(imageBase, bodyFile + 2u);
        codeSize = u32le(imageBase, bodyFile + 4u);
        localToken = u32le(imageBase, bodyFile + 8u);
        extraSections = (flagsAndSize & 8u) != 0u;
    } else {
        fail(row); return;
    }
    if (codeSize == 0u || !has(headerSize, codeSize, imageLength - bodyFile)) {
        fail(row); return;
    }
    let completeSize = headerSize + codeSize;
    let completeFile = map_rva(imageBase, sectionTable, sectionCount, entryRva, completeSize, imageLength);
    if (completeFile != bodyFile) { fail(row); return; }
    var hasConstant = 0u;
    var bits = 0u;
    if (!extraSections && maxStack >= 1u) {
        let code = bodyFile + headerSize;
        if (codeSize == 2u && u8(imageBase, code + 1u) == 0x2au) {
            let opcode = u8(imageBase, code);
            if (opcode == 0x15u) { hasConstant = 1u; bits = 0xffffffffu; }
            if (opcode >= 0x16u && opcode <= 0x1eu) { hasConstant = 1u; bits = opcode - 0x16u; }
        } else if (codeSize == 3u && u8(imageBase, code) == 0x1fu &&
                   u8(imageBase, code + 2u) == 0x2au) {
            hasConstant = 1u;
            let raw = u8(imageBase, code + 1u);
            bits = select(raw, raw | 0xffffff00u, (raw & 0x80u) != 0u);
        } else if (codeSize == 6u && u8(imageBase, code) == 0x20u &&
                   u8(imageBase, code + 5u) == 0x2au) {
            hasConstant = 1u;
            bits = u32le(imageBase, code + 1u);
        }
    }
    bodies[row] = 0u;
    bodies[row + 1u] = bodyFile;
    bodies[row + 2u] = bodyFile + headerSize;
    bodies[row + 3u] = codeSize;
    bodies[row + 4u] = maxStack;
    bodies[row + 5u] = localToken;
    bodies[row + 6u] = hasConstant;
    bodies[row + 7u] = bits;
}
`;
}

export function prepareEntryBody(device, count) {
    if (!Number.isSafeInteger(count) || count < 0 || count > 0xffffffff / 8)
        throw new RangeError('invalid entry body batch count');
    const rowBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    if (rowBytes > device.limits.maxStorageBufferBindingSize ||
        Math.ceil(count / workgroupSize) > device.limits.maxComputeWorkgroupsPerDimension)
        throw new RangeError('entry body batch exceeds WebGPU limits');
    if (count === 0) return { record() {} };
    const module = device.createShaderModule({ code: shader(count) });
    const pipeline = device.createComputePipeline({
        layout: 'auto',
        compute: { module, entryPoint: 'Main' },
    });
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, images, headers, methods, bodies) {
            if (!encoder || !images || !headers || !methods || !bodies)
                throw new TypeError('encoder, images, headers, methods and bodies are required');
            for (const buffer of [headers, methods, bodies]) {
                if (buffer.size < rowBytes || buffer.size > device.limits.maxStorageBufferBindingSize)
                    throw new RangeError('entry body storage binding size is invalid');
            }
            if (images.size > device.limits.maxStorageBufferBindingSize)
                throw new RangeError('entry body image buffer exceeds WebGPU limits');
            const group = device.createBindGroup({
                layout,
                entries: [
                    { binding: 0, resource: { buffer: images, offset: 0, size: images.size } },
                    { binding: 1, resource: { buffer: headers, offset: 0, size: rowBytes } },
                    { binding: 2, resource: { buffer: methods, offset: 0, size: rowBytes } },
                    { binding: 3, resource: { buffer: bodies, offset: 0, size: rowBytes } },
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
