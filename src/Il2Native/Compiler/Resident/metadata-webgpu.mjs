import { peReads } from './pe-webgpu.mjs';

const workgroupSize = 128;

function shader(count) {
    return /* wgsl */`
const COUNT: u32 = ${count}u;
@group(0) @binding(0) var<storage, read> arena: array<u32>;
@group(0) @binding(1) var<storage, read> headers: array<u32>;
@group(0) @binding(2) var<storage, read_write> rows: array<u32>;
@group(0) @binding(3) var<storage, read_write> signatures: array<vec4<u32>>;
@group(0) @binding(4) var<storage, read_write> layouts: array<vec4<u32>>;
${peReads}

fn fail(base: u32, status: u32) {
    for (var i = 0u; i < 8u; i++) { rows[base + i] = 0u; }
    rows[base] = status;
}

fn add_fits(a: u32, b: u32) -> bool { return a <= 0xffffffffu - b; }

// Count words are packed in ascending table order. Rank in the valid mask
// indexes the word directly without a private array for every table.
fn table_count(base: u32, start: u32, low: u32, high: u32, id: u32) -> u32 {
    let mask = select(low, high, id >= 32u);
    let bit = 1u << (id & 31u);
    if ((mask & bit) == 0u) { return 0u; }
    let rank = countOneBits(mask & (bit - 1u)) + select(0u, countOneBits(low), id >= 32u);
    return u32le(base, start + rank * 4u);
}

@compute @workgroup_size(${workgroupSize})
fn Main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let lane = gid.x;
    if (lane >= COUNT) { return; }
    signatures[lane] = vec4<u32>(0u);
    layouts[2u * lane] = vec4<u32>(0u);
    layouts[2u * lane + 1u] = vec4<u32>(0u);
    let row = lane * 8u;
    let header = lane * 8u;
    let status = headers[header];
    if (status != 0u) { fail(row, status); return; }
    let imageBase = arena[lane * 2u];
    let imageLength = arena[lane * 2u + 1u];
    let imageEnd = imageLength;
    let metadata = headers[header + 4u];
    let metadataSize = headers[header + 5u];
    if (!has(metadata, metadataSize, imageEnd) || metadataSize < 20u) {
        fail(row, 4u); return;
    }
    let versionLength = u32le(imageBase, metadata + 12u);
    if (versionLength == 0u || (versionLength & 3u) != 0u || versionLength > 0x7ffffffcu ||
        !has(metadata + 16u, versionLength, metadata + metadataSize)) {
        fail(row, 4u); return;
    }
    let paddedVersion = (versionLength + 3u) & 0xfffffffcu;
    if (!has(metadata + 16u, paddedVersion + 4u, metadata + metadataSize)) {
        fail(row, 4u); return;
    }
    let streamCountOffset = metadata + 16u + paddedVersion + 2u;
    let streamCount = u16(imageBase, streamCountOffset);
    var cursor = streamCountOffset + 2u;
    var tablesOffset = 0u;
    var tablesSize = 0u;
    var blobOffset = 0u;
    var blobSize = 0u;
    var tablesFound = 0u;
    var blobFound = 0u;
    var stringBase = 0u;
    var stringSize = 0u;
    for (var s = 0u; s < streamCount; s++) {
        if (!has(cursor, 8u, metadata + metadataSize)) { fail(row, 4u); return; }
        let relative = u32le(imageBase, cursor);
        let size = u32le(imageBase, cursor + 4u);
        let nameStart = cursor + 8u;
        var nameLength = 0u;
        var terminated = false;
        for (var n = 0u; n < 32u; n++) {
        if (!has(nameStart + n, 1u, metadata + metadataSize)) { break; }
            if (u8(imageBase, nameStart + n) == 0u) { nameLength = n; terminated = true; break; }
        }
        if (!terminated) { fail(row, 4u); return; }
        let paddedName = (nameLength + 1u + 3u) & 0xfffffffcu;
        if (!has(nameStart, paddedName, metadata + metadataSize) ||
            relative > metadataSize || size > metadataSize - relative ||
            !add_fits(metadata, relative)) {
            fail(row, 4u); return;
        }
        let streamOffset = metadata + relative;
        // Little-endian "#Strings".
        if (nameLength == 8u && u32le(imageBase, nameStart) == 0x72745323u &&
            u32le(imageBase, nameStart + 4u) == 0x73676e69u) {
            if (stringBase != 0u) { fail(row, 4u); return; }
            stringBase = streamOffset;
            stringSize = size;
        }
        if (nameLength == 2u && u8(imageBase, nameStart) == 0x23u &&
            u8(imageBase, nameStart + 1u) == 0x7eu) {
            tablesFound += 1u; tablesOffset = streamOffset; tablesSize = size;
        }
        if (nameLength == 5u && u8(imageBase, nameStart) == 0x23u &&
            u8(imageBase, nameStart + 1u) == 0x42u && u8(imageBase, nameStart + 2u) == 0x6cu &&
            u8(imageBase, nameStart + 3u) == 0x6fu && u8(imageBase, nameStart + 4u) == 0x62u) {
            blobFound += 1u; blobOffset = streamOffset; blobSize = size;
        }
        cursor = nameStart + paddedName;
    }
    if (tablesFound != 1u || blobFound != 1u) { fail(row, 4u); return; }
    if (tablesSize < 24u) { fail(row, 5u); return; }
    let heapSizes = u8(imageBase, tablesOffset + 6u);
    let validLow = u32le(imageBase, tablesOffset + 8u);
    let validHigh = u32le(imageBase, tablesOffset + 12u);
    if ((validHigh & 0xffffe000u) != 0u) {
        fail(row, 5u); return;
    }
    let stringWidth = select(2u, 4u, (heapSizes & 1u) != 0u);
    let guidWidth = select(2u, 4u, (heapSizes & 2u) != 0u);
    let blobWidth = select(2u, 4u, (heapSizes & 4u) != 0u);
    let start = tablesOffset + 24u;
    let countBytes = (countOneBits(validLow) + countOneBits(validHigh)) * 4u;
    var tableCursor = start + countBytes + select(0u, 4u, (heapSizes & 0x40u) != 0u);
    if (tableCursor > tablesOffset + tablesSize) { fail(row, 5u); return; }
    let typeRef = table_count(imageBase, start, validLow, validHigh, 1u);
    let typeDef = table_count(imageBase, start, validLow, validHigh, 2u);
    let typeSpec = table_count(imageBase, start, validLow, validHigh, 27u);
    let moduleCount = table_count(imageBase, start, validLow, validHigh, 0u);
    let moduleRef = table_count(imageBase, start, validLow, validHigh, 26u);
    let assemblyRef = table_count(imageBase, start, validLow, validHigh, 35u);
    let methodCount = table_count(imageBase, start, validLow, validHigh, 6u);
    let typeDefOrRefWidth = select(2u, 4u, max(typeDef, max(typeRef, typeSpec)) >= 16384u);
    let resolutionScopeWidth = select(2u, 4u, max(max(moduleCount,moduleRef),max(assemblyRef,typeRef)) >= 16384u);
    let fieldWidth = select(2u, 4u, table_count(imageBase, start, validLow, validHigh, 4u) >= 65536u);
    let methodWidth = select(2u, 4u, methodCount >= 65536u);
    let paramWidth = select(2u, 4u, table_count(imageBase, start, validLow, validHigh, 8u) >= 65536u);
    var methodOffsetInTables = tableCursor;
    var methodStride = 0u;
    var typeOffset = 0u;
    var typeStride = 0u;
    for (var t = 0u; t < 7u; t++) {
        var stride = 0u;
        switch t {
            case 0u: { stride = 2u + stringWidth + 3u * guidWidth; }
            case 1u: { stride = resolutionScopeWidth + 2u * stringWidth; }
            case 2u: { stride = 4u + 2u * stringWidth + typeDefOrRefWidth + fieldWidth + methodWidth; }
            case 3u: { stride = fieldWidth; }
            case 4u: { stride = 2u + stringWidth + blobWidth; }
            case 5u: { stride = methodWidth; }
            case 6u: { stride = 8u + stringWidth + blobWidth + paramWidth; methodStride = stride; }
            default: {}
        }
        if (t == 6u) { methodOffsetInTables = tableCursor; }
        if (t == 2u) { typeOffset = tableCursor; typeStride = stride; }
        let n = table_count(imageBase, start, validLow, validHigh, t);
        if (n > (tablesOffset + tablesSize - tableCursor) / stride) { fail(row, 5u); return; }
        tableCursor += stride * n;
    }

    let token = headers[header + 6u];
    let cliFlags = headers[header + 7u];
    if ((cliFlags & 0x10u) != 0u) { fail(row, 6u); return; }
    var entryFileOffset = 0u;
    var entryRva = 0u;
    if (token != 0u) {
        if ((token >> 24u) != 6u || (token & 0x00ffffffu) == 0u ||
            (token & 0x00ffffffu) > methodCount) { fail(row, 6u); return; }
        let methodRow = (token & 0x00ffffffu) - 1u;
        let rvaOffset = methodOffsetInTables + methodRow * methodStride;
        if (!has(rvaOffset, 4u, tablesOffset + tablesSize)) { fail(row, 5u); return; }
        entryFileOffset = rvaOffset;
        entryRva = u32le(imageBase, rvaOffset);
        if (entryRva == 0u) { fail(row, 6u); return; }
        let sig = rvaOffset + 8u + stringWidth;
        var blobIndex = u16(imageBase, sig);
        if (blobWidth == 4u) { blobIndex = u32le(imageBase, sig); }
        signatures[lane] = vec4<u32>(blobIndex, u16(imageBase, rvaOffset + 6u),
            u16(imageBase, rvaOffset + 4u), token);
        let direct = table_count(imageBase, start, validLow, validHigh, 5u) == 0u;
        layouts[2u * lane] = vec4<u32>(typeOffset, select(0u, typeDef, direct), typeStride, methodWidth);
        layouts[2u * lane + 1u] = vec4<u32>(stringBase, stringSize, stringWidth, methodRow + 1u);
    }
    rows[row] = 0u;
    rows[row + 1u] = select(0u, methodOffsetInTables, methodCount != 0u);
    rows[row + 2u] = methodCount;
    rows[row + 3u] = methodStride;
    rows[row + 4u] = blobOffset;
    rows[row + 5u] = blobSize;
    rows[row + 6u] = entryFileOffset;
    rows[row + 7u] = entryRva;
}
`;
}

export function prepareMetadata(device, count) {
    if (!Number.isSafeInteger(count) || count < 0 || count > 0xffffffff / 8)
        throw new RangeError('invalid metadata batch count');
    const rowBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    if (rowBytes > device.limits.maxStorageBufferBindingSize ||
        Math.ceil(count / workgroupSize) > device.limits.maxComputeWorkgroupsPerDimension)
        throw new RangeError('metadata batch exceeds WebGPU limits');
    if (count === 0) return { record() {} };
    const module = device.createShaderModule({ code: shader(count) });
    const pipeline = device.createComputePipeline({
        label: 'CLI metadata', layout: 'auto',
        compute: { module, entryPoint: 'Main' },
    });
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, images, headers, rows, signatures, layouts) {
            if (!encoder || !images || !headers || !rows || !signatures || !layouts)
                throw new TypeError('Missing metadata dispatch resource');
            if (images.size > device.limits.maxStorageBufferBindingSize ||
                headers.size < rowBytes || headers.size > device.limits.maxStorageBufferBindingSize ||
                layouts.size < rowBytes || signatures.size < count * 16 || rows.size < rowBytes || rows.size > device.limits.maxStorageBufferBindingSize)
                throw new RangeError('metadata storage binding size is invalid');
            const group = device.createBindGroup({
                layout,
                entries: [
                    { binding: 0, resource: { buffer: images, offset: 0, size: images.size } },
                    { binding: 1, resource: { buffer: headers, offset: 0, size: rowBytes } },
                    { binding: 2, resource: { buffer: rows, offset: 0, size: rowBytes } },
                    { binding: 3, resource: { buffer: signatures, size: count * 16 } },
                    { binding: 4, resource: { buffer: layouts, size: rowBytes } },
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
