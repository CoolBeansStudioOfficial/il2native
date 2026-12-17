export const peReads = /* wgsl */`
fn has(offset: u32, size: u32, end: u32) -> bool {
    return offset <= end && size <= end - offset;
}

fn u8(base: u32, offset: u32) -> u32 {
    let word = arena[(base + offset) >> 2u];
    return (word >> (((base + offset) & 3u) * 8u)) & 255u;
}

fn u16(base: u32, offset: u32) -> u32 {
    return u8(base, offset) | (u8(base, offset + 1u) << 8u);
}

fn u32le(base: u32, offset: u32) -> u32 {
    return u8(base, offset) | (u8(base, offset + 1u) << 8u) |
        (u8(base, offset + 2u) << 16u) | (u8(base, offset + 3u) << 24u);
}

fn map_rva(base: u32, table: u32, sections: u32, rva: u32, size: u32, image_end: u32) -> u32 {
    if (size == 0u || size - 1u > 0xffffffffu - rva) { return 0xffffffffu; }
    var found = 0u;
    var file_offset = 0u;
    for (var i = 0u; i < sections; i++) {
        let sh = table + i * 40u;
        let virtual_size = u32le(base, sh + 8u);
        let virtual_address = u32le(base, sh + 12u);
        let raw_size = u32le(base, sh + 16u);
        let raw_pointer = u32le(base, sh + 20u);
        let span = max(virtual_size, raw_size);
        if (rva >= virtual_address && rva - virtual_address < span) {
            let delta = rva - virtual_address;
            if (found != 0u || delta >= raw_size || size > raw_size - delta ||
                raw_pointer > 0xffffffffu - delta) {
                return 0xffffffffu;
            }
            file_offset = raw_pointer + delta;
            if (!has(file_offset, size, image_end)) { return 0xffffffffu; }
            found = 1u;
        }
    }
    return select(0xffffffffu, file_offset, found == 1u);
}
`;

const workgroupSize = 128;

function source(count) {
    return /* wgsl */`
const COUNT: u32 = ${count}u;
@group(0) @binding(0) var<storage, read> arena: array<u32>;
@group(0) @binding(1) var<storage, read_write> rows: array<u32>;

fn fail(base: u32, status: u32) {
    for (var i = 0u; i < 8u; i++) { rows[base + i] = 0u; }
    rows[base] = status;
}

${peReads}

@compute @workgroup_size(${workgroupSize})
fn Main(@builtin(global_invocation_id) gid: vec3<u32>) {
    let lane = gid.x;
    if (lane >= COUNT) { return; }
    let row = lane * 8u;
    let pair = lane * 2u;
    if (pair + 1u >= arrayLength(&arena)) { fail(row, 1u); return; }
    let base = arena[pair];
    let length = arena[pair + 1u];
    if (base > 0xffffffffu - length || !has(base, length, arrayLength(&arena) * 4u) || length < 64u) {
        fail(row, 1u); return;
    }
    let image_end = length;
    if (u16(base, 0u) != 0x5a4du) { fail(row, 1u); return; }
    let pe = u32le(base, 60u);
    if (pe < 64u || !has(pe, 24u, length) || u32le(base, pe) != 0x00004550u) {
        fail(row, 1u); return;
    }
    let coff = pe + 4u;
    let section_count = u16(base, coff + 2u);
    let optional_size = u16(base, coff + 16u);
    let optional = coff + 20u;
    if (!has(optional, optional_size, length) || optional_size < 2u) {
        fail(row, 1u); return;
    }
    let magic = u16(base, optional);
    var directory_count_offset = 0u;
    var directory_offset = 0u;
    if (magic == 0x10bu) {
        directory_count_offset = 92u; directory_offset = 96u;
    } else if (magic == 0x20bu) {
        directory_count_offset = 108u; directory_offset = 112u;
    } else {
        fail(row, 1u); return;
    }
    if (optional_size < directory_count_offset + 4u ||
        u32le(base, optional + directory_count_offset) < 15u ||
        optional_size < directory_offset + 15u * 8u) {
        fail(row, 1u); return;
    }
    let section_table = optional + optional_size;
    let section_bytes = section_count * 40u;
    if (section_count == 0u || !has(section_table, section_bytes, length)) {
        fail(row, 2u); return;
    }
    let cli_rva = u32le(base, optional + directory_offset + 14u * 8u);
    let cli_size = u32le(base, optional + directory_offset + 14u * 8u + 4u);
    if (cli_rva == 0u || cli_size < 72u) { fail(row, 2u); return; }
    let cli = map_rva(base, section_table, section_count, cli_rva, cli_size, image_end);
    if (cli == 0xffffffffu || u32le(base, cli) < 72u || u32le(base, cli) > cli_size) {
        fail(row, 2u); return;
    }
    let metadata_rva = u32le(base, cli + 8u);
    let metadata_size = u32le(base, cli + 12u);
    if (metadata_rva == 0u || metadata_size < 20u) { fail(row, 3u); return; }
    let metadata = map_rva(base, section_table, section_count, metadata_rva, metadata_size, image_end);
    if (metadata == 0xffffffffu || u32le(base, metadata) != 0x424a5342u) {
        fail(row, 3u); return;
    }
    rows[row] = 0u;
    rows[row + 1u] = section_table;
    rows[row + 2u] = section_count;
    rows[row + 3u] = cli;
    rows[row + 4u] = metadata;
    rows[row + 5u] = metadata_size;
    rows[row + 6u] = u32le(base, cli + 20u);
    rows[row + 7u] = u32le(base, cli + 16u);
}
`;
}

/** Prepare one GPU pass that validates PE/CLI headers for a batch of packed images. */
export function preparePeHeaders(device, count) {
    if (!Number.isSafeInteger(count) || count < 0 || count > 0xffffffff / 8)
        throw new RangeError('invalid PE header batch count');
    const rowBytes = count * 8 * Uint32Array.BYTES_PER_ELEMENT;
    if (rowBytes > device.limits.maxStorageBufferBindingSize ||
        Math.ceil(count / workgroupSize) > device.limits.maxComputeWorkgroupsPerDimension)
        throw new RangeError('PE header batch exceeds WebGPU limits');
    if (count === 0) return { record() {} };

    const module = device.createShaderModule({ code: source(count) });
    const pipeline = device.createComputePipeline({
        layout: 'auto',
        compute: { module, entryPoint: 'Main' },
    });
    const layout = pipeline.getBindGroupLayout(0);
    return {
        record(encoder, arena, rows) {
            if (!encoder || !arena || !rows) throw new TypeError('encoder, arena and rows are required');
            if (arena.size > 0xffffffff || arena.size > device.limits.maxStorageBufferBindingSize || rows.size < rowBytes ||
                rows.size > device.limits.maxStorageBufferBindingSize)
                throw new RangeError('PE header storage binding size is invalid');
            const group = device.createBindGroup({
                layout,
                entries: [
                    { binding: 0, resource: { buffer: arena, offset: 0, size: arena.size } },
                    { binding: 1, resource: { buffer: rows, offset: 0, size: rowBytes } },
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
