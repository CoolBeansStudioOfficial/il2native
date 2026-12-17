import { peReads } from './pe-webgpu.mjs';

const workgroupSize = 128;

function shader(count) {
    return /* wgsl */`
const COUNT: u32 = ${count}u;
@group(0) @binding(0) var<storage, read> arena: array<u32>;
@group(0) @binding(1) var<storage, read> methods: array<u32>;
@group(0) @binding(2) var<storage, read> layouts: array<u32>;
@group(0) @binding(3) var<storage, read> ssa: array<u32>;
@group(0) @binding(4) var<storage, read_write> dependencies: array<u32>;
${peReads}

fn fail(row: u32) {
    for (var i = 0u; i < 4u; i++) { dependencies[row + i] = 0u; }
    dependencies[row] = 10u;
}

fn index(base: u32, offset: u32, width: u32) -> u32 {
    if (width == 2u) { return u16(base, offset); }
    return u32le(base, offset);
}

fn find_cctor(image: u32, imageLength: u32, methodTable: u32, methodCount: u32,
              methodStride: u32, stringWidth: u32, strings: u32, stringsSize: u32,
              firstRid: u32, endRid: u32) -> u32 {
    var found = 0u;
    for (var rid = firstRid; rid < endRid; rid++) {
        let rowOffset = methodTable + (rid - 1u) * methodStride;
        if (!has(rowOffset, 8u + stringWidth, imageLength)) { return 0xffffffffu; }
        let nameIndex = index(image, rowOffset + 8u, stringWidth);
        if (nameIndex == 0u || nameIndex >= stringsSize) { return 0xffffffffu; }
        let at = strings + nameIndex;
        var end = at;
        while (end < strings + stringsSize && u8(image, end) != 0u) { end++; }
        if (end == at || end == strings + stringsSize) { return 0xffffffffu; }
        if (end - at == 6u && u8(image, at) == 0x2eu && u8(image, at + 1u) == 0x63u &&
            u8(image, at + 2u) == 0x63u && u8(image, at + 3u) == 0x74u &&
            u8(image, at + 4u) == 0x6fu && u8(image, at + 5u) == 0x72u &&
            u8(image, at + 6u) == 0u) {
            if (found != 0u) { return 0xffffffffu; }
            found = rid;
        }
    }
    return found;
}

@compute @workgroup_size(${workgroupSize})
fn Main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let lane = gid.x;
    if (lane >= COUNT) { return; }
    let row = lane * 4u;
    let s = lane * 8u;
    if (ssa[s] != 0u || ssa[s + 1u] == 0u) {
        for (var i = 0u; i < 4u; i++) { dependencies[row + i] = 0u; }
        return;
    }

    let image = arena[lane * 2u];
    let imageLength = arena[lane * 2u + 1u];
    let typeTable = layouts[s];
    let typeCount = layouts[s + 1u];
    let typeStride = layouts[s + 2u];
    let methodIndexWidth = layouts[s + 3u];
    let strings = layouts[s + 4u];
    let stringsSize = layouts[s + 5u];
    let stringWidth = layouts[s + 6u];
    let entryRid = layouts[s + 7u];
    let methodTable = methods[lane * 8u + 1u];
    let methodCount = methods[lane * 8u + 2u];
    let methodStride = methods[lane * 8u + 3u];
    if (typeCount == 0u || typeCount > 0x00ffffffu ||
        methodCount == 0u || methodCount > 0x00ffffffu ||
        entryRid == 0u || entryRid > methodCount ||
        (methodIndexWidth != 2u && methodIndexWidth != 4u) ||
        (stringWidth != 2u && stringWidth != 4u) ||
        typeStride < methodIndexWidth || methodStride < 8u + stringWidth ||
        typeStride == 0u || methodStride == 0u ||
        !has(typeTable, 0u, imageLength) || typeCount > (imageLength - typeTable) / typeStride ||
        !has(methodTable, 0u, imageLength) || methodCount > (imageLength - methodTable) / methodStride ||
        !has(strings, stringsSize, imageLength) || stringsSize == 0u) {
        fail(row); return;
    }
    var ownerType = 0u;
    var previous = 0u;
    let typeIndexOffset = typeStride - methodIndexWidth;
    for (var typeRid = 1u; typeRid <= typeCount; typeRid++) {
        let offset = typeTable + (typeRid - 1u) * typeStride + typeIndexOffset;
        let start = index(image, offset, methodIndexWidth);
        if ((typeRid == 1u && start != 1u) || start < previous ||
            start == 0u || start > methodCount + 1u) {
            fail(row); return;
        }
        if (start <= entryRid) { ownerType = typeRid; }
        previous = start;
    }
    if (ownerType == 0u) { fail(row); return; }

    var moduleEnd = methodCount + 1u;
    if (typeCount > 1u) {
        moduleEnd = index(image, typeTable + typeIndexOffset + typeStride, methodIndexWidth);
    }
    let moduleCtor = find_cctor(image, imageLength, methodTable, methodCount, methodStride,
        stringWidth, strings, stringsSize, 1u, moduleEnd);
    if (moduleCtor == 0xffffffffu) { fail(row); return; }

    let ownerOffset = typeTable + (ownerType - 1u) * typeStride + typeIndexOffset;
    let ownerStart = index(image, ownerOffset, methodIndexWidth);
    var ownerEnd = methodCount + 1u;
    if (ownerType < typeCount) {
        ownerEnd = index(image, ownerOffset + typeStride, methodIndexWidth);
    }
    var ownerCtor = 0u;
    if (ownerType != 1u) {
        ownerCtor = find_cctor(image, imageLength, methodTable, methodCount, methodStride,
            stringWidth, strings, stringsSize, ownerStart, ownerEnd);
        if (ownerCtor == 0xffffffffu) { fail(row); return; }
    }
    dependencies[row] = 0u;
    dependencies[row + 1u] = select(0u, 0x06000000u | moduleCtor, moduleCtor != 0u);
    dependencies[row + 2u] = select(0u, 0x06000000u | ownerCtor, ownerCtor != 0u);
    dependencies[row + 3u] = 0x02000000u | ownerType;
}
`;
}

export function prepareDependencies(device, count) {
    if (!Number.isSafeInteger(count) || count < 0 || count > 0xffffffff / 8)
        throw new RangeError('invalid dependency batch count');
    const methodBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    const layoutBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    const ssaBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    const outputBytes = count * 4 * Uint32Array.BYTES_PER_ELEMENT;
    if (methodBytes > device.limits.maxStorageBufferBindingSize ||
        layoutBytes > device.limits.maxStorageBufferBindingSize ||
        ssaBytes > device.limits.maxStorageBufferBindingSize ||
        outputBytes > device.limits.maxStorageBufferBindingSize ||
        Math.ceil(count / workgroupSize) > device.limits.maxComputeWorkgroupsPerDimension)
        throw new RangeError('dependency batch exceeds WebGPU limits');
    if (count === 0) return { record() {} };
    const module = device.createShaderModule({ code: shader(count) });
    const pipeline = device.createComputePipeline({
        layout: 'auto',
        compute: { module, entryPoint: 'Main' },
    });
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, images, methods, layouts, ssa, dependencies) {
            if (!encoder || !images || !methods || !layouts || !ssa || !dependencies)
                throw new TypeError('encoder, images, methods, layouts, ssa and dependencies are required');
            if (images.size > device.limits.maxStorageBufferBindingSize)
                throw new RangeError('dependency image buffer exceeds WebGPU limits');
            for (const [buffer, size] of [
                [methods, methodBytes], [layouts, layoutBytes], [ssa, ssaBytes],
                [dependencies, outputBytes],
            ]) {
                if (buffer.size < size || buffer.size > device.limits.maxStorageBufferBindingSize)
                    throw new RangeError('dependency storage binding size is invalid');
            }
            const group = device.createBindGroup({
                layout,
                entries: [
                    { binding: 0, resource: { buffer: images, offset: 0, size: images.size } },
                    { binding: 1, resource: { buffer: methods, offset: 0, size: methodBytes } },
                    { binding: 2, resource: { buffer: layouts, offset: 0, size: layoutBytes } },
                    { binding: 3, resource: { buffer: ssa, offset: 0, size: ssaBytes } },
                    { binding: 4, resource: { buffer: dependencies, offset: 0, size: outputBytes } },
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
