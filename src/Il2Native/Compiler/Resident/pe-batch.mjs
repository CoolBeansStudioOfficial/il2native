import { preparePeHeaders } from './pe-webgpu.mjs';
import { prepareMetadata } from './metadata-webgpu.mjs';
import { prepareEntryBody } from './body-webgpu.mjs';
import { prepareEntrySsa } from './ssa-webgpu.mjs';
import { prepareDependencies } from './dependencies-webgpu.mjs';
import { prepareClosure } from './closure-webgpu.mjs';
import { prepareCompaction } from './webgpu.mjs';

// One lane per assembly. The input directory is the only host-generated part of
// the image arena. Its entries contain no facts derived from reading a PE.
const projectStatus = `
@group(0) @binding(0) var<storage, read> rows: array<u32>;
@group(0) @binding(1) var<storage, read_write> marks: array<u32>;
@compute @workgroup_size(256)
fn project(@builtin(global_invocation_id) id: vec3<u32>) {
    if (id.x < arrayLength(&marks)) {
        marks[id.x] = rows[id.x * 8u];
    }
}`;

export function preparePeBatch(device, plan) {
    const count = plan.count;
    if (!count) throw new RangeError('Missing root assembly');
    const headers = preparePeHeaders(device, count);
    const metadata = prepareMetadata(device, count);
    const entry = prepareEntryBody(device, count);
    const typed = prepareEntrySsa(device, count);
    const scan = prepareDependencies(device, count);
    const verify = prepareClosure(device, count);
    const diagnostics = prepareCompaction(device, plan);
    const rowBytes = count * 32;
    if (rowBytes > Math.min(device.limits.maxStorageBufferBindingSize, device.limits.maxBufferSize))
        throw new RangeError('PE rows exceed device capacity');
    const project = device.createComputePipeline({layout:'auto', compute:{
        module:device.createShaderModule({code:projectStatus}), entryPoint:'project'
    }});
    function compactErrors(encoder, statusRows, scratch, parameters) {
        const group = device.createBindGroup({
            layout:project.getBindGroupLayout(0),
            entries:[
                {binding:0, resource:{buffer:statusRows, size:rowBytes}},
                {binding:1, resource:{buffer:scratch, size:count * 4}}
            ]
        });
        const pass = encoder.beginComputePass();
        pass.setPipeline(project);
        pass.setBindGroup(0, group);
        pass.dispatchWorkgroups(Math.ceil(count / 256));
        pass.end();
        diagnostics.record(encoder, scratch, parameters);
    }
    const stages = plan.stages.slice();
    function record(encoder, {images, rows, methods, signatures, layouts, bodies, ssa, dependencies, closure, scratch, parameters}) {
        for (const stage of stages) {
            switch (stage) {
                case 'Headers': headers.record(encoder, images, rows); break;
                case 'Metadata': metadata.record(encoder, images, rows, methods, signatures, layouts); break;
                case 'EntryBodies': entry.record(encoder, images, rows, methods, bodies); break;
                case 'EntrySsa': typed.record(encoder, images, methods, signatures, bodies, ssa); break;
                case 'Dependencies': scan.record(encoder, images, methods, layouts, ssa, dependencies); break;
                case 'VerifyClosure': verify.record(encoder, signatures, bodies, ssa, dependencies, closure); break;
                case 'Diagnostics': compactErrors(encoder, closure, scratch, parameters); break;
                default: throw new Error('Unknown import stage ' + stage);
            }
        }
    }
    return {record, rowBytes, parameters:diagnostics.encoded, scratchBytes:diagnostics.byteLength};
}
