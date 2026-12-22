import { prepareRowMap } from './row-map.mjs';
import { prepareCompaction, WebGpuCapacityError } from './webgpu.mjs';

// Execute a sequence of lane maps followed by stable compaction. All bindings
// and dispatch sizes are fixed before upload. No row contents reach the host.
export function prepareRowProgram(device, plan) {
    const {count, program} = plan;
    const {slots, kernels, dispatches, marks} = program;
    const compact = prepareCompaction(device, plan);
    const sizes = slots.map(({id, width}, i) => {
        const size = i === marks ? compact.byteLength : count * width * 4;
        if (id !== i || !Number.isSafeInteger(size) || size < 4)
            throw new RangeError('Invalid row storage');
        if (size > Math.min(device.limits.maxStorageBufferBindingSize, device.limits.maxBufferSize))
            throw new WebGpuCapacityError('Row exceeds the device storage limits');
        return size;
    });
    if (slots[marks]?.width !== 1) throw new RangeError('Invalid compaction input');
    const maps = kernels.map(shader => prepareRowMap(device, count, shader));
    const ready = new Set();
    const steps = dispatches.map(({kernel, buffers, update = -1}) => {
        const {inputWidths, outputWidths, usesArena} = kernels[kernel];
        const widths = [...inputWidths, ...outputWidths];
        if (buffers.length !== widths.length) throw new RangeError('Invalid dispatch arity');
        buffers.forEach((id, i) => {
            if (slots[id]?.width !== widths[i] || (i < inputWidths.length && !ready.has(id)))
                throw new RangeError('Missing or incompatible row binding');
        });
        const outputs = buffers.slice(inputWidths.length);
        if (update !== -1 && (!ready.has(update) || outputs[0] !== update || buffers.slice(0, inputWidths.length).includes(update)))
            throw new RangeError('Invalid in-place row update');
        for (const id of outputs) ready.add(id);
        return {map:maps[kernel], ids:buffers.slice(), usesArena};
    });
    if (!ready.has(marks)) throw new RangeError('Missing compaction input');
    function record(encoder, arena, storage, parameters) {
        if (storage.length !== sizes.length || new Set(storage).size !== sizes.length ||
            storage.some((buffer, i) => buffer.size < sizes[i] || buffer === arena || buffer === parameters))
            throw new RangeError('Invalid program storage');
        for (const {map, ids, usesArena} of steps) {
            const args = ids.map(id => storage[id]);
            if (usesArena) args.unshift(arena);
            map.record(encoder, ...args);
        }
        compact.record(encoder, storage[marks], parameters);
    }
    return {record, sizes, parameters:compact.encoded, destroy() { for (const map of maps) map.destroy(); }};
}
