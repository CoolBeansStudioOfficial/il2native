import { preparePeHeaders } from './pe-webgpu.mjs';
import { prepareMetadata } from './metadata-webgpu.mjs';
import { prepareEntryBody } from './body-webgpu.mjs';
import { prepareEntrySsa } from './ssa-webgpu.mjs';
import { prepareDependencies } from './dependencies-webgpu.mjs';
import { prepareRowMap } from './row-map.mjs';
import { prepareCompaction } from './webgpu.mjs';

// One lane per assembly. The input directory is the only host-generated part of
// the image arena. Its entries contain no facts derived from reading a PE.
export function preparePeBatch(device, plan) {
    const count = plan.count;
    if (!count) throw new RangeError('Missing root assembly');
    const headers = preparePeHeaders(device, count);
    const metadata = prepareMetadata(device, count);
    const entry = prepareEntryBody(device, count);
    const typed = prepareEntrySsa(device, count);
    const scan = prepareDependencies(device, count);
    const moduleInit = prepareRowMap(device, count, plan.moduleMap);
    const ownerInit = prepareRowMap(device, count, plan.ownerMap);
    const verify = prepareRowMap(device, count, plan.closureMap);
    const diagnostics = prepareCompaction(device, plan);
    const rowBytes = count * 32;
    if (rowBytes > Math.min(device.limits.maxStorageBufferBindingSize, device.limits.maxBufferSize))
        throw new RangeError('PE rows exceed device capacity');
    const project = prepareRowMap(device, count, plan.statusMap);
    function compactErrors(encoder, statusRows, scratch, parameters) {
        project.record(encoder, statusRows, scratch);
        diagnostics.record(encoder, scratch, parameters);
    }
    const stages = plan.stages.slice();
    function record(encoder, {images, rows, methods, signatures, layouts, bodies, ssa, dependencies,
        initializer, moduleBodies, ownerBodies, closure, scratch, parameters}) {
        for (const stage of stages) {
            switch (stage) {
                case 'Headers': headers.record(encoder, images, rows); break;
                case 'Metadata': metadata.record(encoder, images, rows, methods, signatures, layouts); break;
                case 'EntryBodies': entry.record(encoder, images, rows, methods, bodies); break;
                case 'EntrySsa': typed.record(encoder, images, methods, signatures, bodies, ssa); break;
                case 'Dependencies': scan.record(encoder, images, methods, layouts, ssa, dependencies); break;
                case 'InitializerBodies':
                    moduleInit.record(encoder, images, methods, dependencies, initializer);
                    entry.record(encoder, images, rows, initializer, moduleBodies);
                    ownerInit.record(encoder, images, methods, dependencies, initializer);
                    entry.record(encoder, images, rows, initializer, ownerBodies);
                    break;
                case 'VerifyClosure': verify.record(encoder, signatures, bodies, ssa, dependencies, moduleBodies, ownerBodies, closure); break;
                case 'Diagnostics': compactErrors(encoder, closure, scratch, parameters); break;
                default: throw new Error('Unknown import stage ' + stage);
            }
        }
    }
    return {record, rowBytes, parameters:diagnostics.encoded, scratchBytes:diagnostics.byteLength};
}
