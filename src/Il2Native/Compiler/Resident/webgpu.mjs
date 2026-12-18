const shader = /* wgsl */`
struct Params {
    count: u32,
    stride: u32,
    input: u32,
    output: u32,
}

@group(0) @binding(0) var<storage, read_write> words: array<u32>;
@group(0) @binding(1) var<storage, read> params: array<Params>;

@compute @workgroup_size(256)
fn Mark(@builtin(global_invocation_id) gid: vec3<u32>) {
    let p = params[0];
    let i = gid.x;
    if (i < p.count) {
        words[p.output + i] = select(0u, 1u, words[p.input + i] != 0u);
    }
}

@compute @workgroup_size(256)
fn Scan(@builtin(global_invocation_id) gid: vec3<u32>) {
    let p = params[0];
    let i = gid.x;
    if (i < p.count) {
        let current = words[p.input + i];
        if (i >= p.stride) {
            words[p.output + i] = current + words[p.input + i - p.stride];
        } else {
            words[p.output + i] = current;
        }
    }
}

@compute @workgroup_size(256)
fn Scatter(@builtin(global_invocation_id) gid: vec3<u32>) {
    let p = params[0];
    let i = gid.x;
    if (i < p.count) {
        let prefix = words[p.input + i];
        if (words[i] != 0u) {
            words[p.output + prefix] = i;
        }
        if (i + 1u == p.count) {
            words[p.output] = prefix;
        }
    }
}
`;

const WORKGROUP_SIZE = 256;

// A valid primitive request that exceeds the selected executor's resources.
export class WebGpuCapacityError extends RangeError {}

// Only immutable layout metadata enters this function. The caller owns the command
// encoder, resident arena and parameter lifetime through submission.
export function prepareCompaction(device, plan) {
    if (!plan || !Number.isSafeInteger(plan.count) || plan.count < 0 ||
        !Number.isSafeInteger(plan.wordCount) || plan.wordCount < 0 ||
        !Number.isSafeInteger(plan.result) || plan.result < 0 || !Array.isArray(plan.steps)) {
        throw new TypeError('invalid compaction plan');
    }
    const { count, wordCount, result, steps } = plan;
    if (result !== 3 * count || wordCount !== 4 * count + 1 || wordCount > 0x7fffffff)
        throw new RangeError('unexpected compaction layout');

    if (steps.length !== (count === 0 ? 0 : 2 + Math.ceil(Math.log2(count))))
        throw new RangeError('unexpected dispatch count');


    const parameterStride = Math.max(16, device.limits.minStorageBufferOffsetAlignment);
    const encoded = new Uint32Array(parameterStride / 4 * steps.length);
    const kernels = new Set(['Mark', 'Scan', 'Scatter']);
    for (let n = 0; n < steps.length; n++) {
        const step = steps[n];
        if (!step || !kernels.has(step.kernel) ||
            !Number.isSafeInteger(step.count) || step.count < 0 ||
            !Number.isSafeInteger(step.stride) || step.stride < 0 ||
            !Number.isSafeInteger(step.input) || step.input < 0 ||
            !Number.isSafeInteger(step.output) || step.output < 0 ||
            step.count !== count ||
            step.input + count > wordCount || step.output + count > wordCount ||
            (step.kernel === 'Scan' && step.stride !== 2 ** (n - 1)) ||
            (step.kernel !== 'Scan' && step.stride !== 0)) {
            throw new RangeError(`invalid plan step ${n}`);
        }
        if ((step.kernel === 'Mark' && n !== 0) ||
            (step.kernel === 'Scatter' && n !== steps.length - 1) ||
            (n > 0 && steps[n - 1].output !== step.input)) {
            throw new RangeError(`invalid plan order at step ${n}`);
        }
        if (step.kernel === 'Mark' && (step.input !== 0 || step.output !== count))
            throw new RangeError('invalid Mark regions');
        if (step.kernel === 'Scan' &&
            (step.output !== 3 * count - step.input))
            throw new RangeError('invalid Scan regions');
        if (step.kernel === 'Scatter' &&
            (step.input < count || step.input >= 3 * count || step.output !== result))
            throw new RangeError('invalid Scatter regions');
        encoded.set([count, step.stride, step.input, step.output], n * parameterStride / 4);
    }
    if (steps.length && steps[0].kernel !== 'Mark') throw new RangeError('plan must begin with Mark');
    if (steps.length && steps.at(-1).kernel !== 'Scatter') throw new RangeError('plan must end with Scatter');
    if (steps.filter(step => step.kernel === 'Scan').length === 0 && count > 1)
        throw new RangeError('plan requires scan rounds');

    const byteLength = wordCount * Uint32Array.BYTES_PER_ELEMENT;

    const paramsBytes = encoded.byteLength;
    const limits = device.limits;
    if (byteLength > limits.maxStorageBufferBindingSize || byteLength > limits.maxBufferSize ||
        paramsBytes > limits.maxBufferSize ||
        paramsBytes > limits.maxStorageBufferBindingSize ||
        WORKGROUP_SIZE > limits.maxComputeWorkgroupSizeX ||
        WORKGROUP_SIZE > limits.maxComputeInvocationsPerWorkgroup ||
        limits.maxStorageBuffersPerShaderStage < 2 ||
        Math.ceil(count / WORKGROUP_SIZE) > limits.maxComputeWorkgroupsPerDimension) {
        throw new WebGpuCapacityError('Compaction exceeds WebGPU buffer or dispatch limits');
    }
    const module = device.createShaderModule({ code: shader });
    const pipelines = new Map([...kernels].map(entryPoint => [entryPoint,
        device.createComputePipeline({ layout: 'auto', compute: { module, entryPoint } })]));
    const dispatches = steps.map(step => pipelines.get(step.kernel));
    function record(encoder, storage, parameters) {
        if (storage.size < byteLength || (paramsBytes && parameters.size < paramsBytes))
            throw new RangeError('undersized resident buffer');
        encoder.clearBuffer(storage, result * 4, (count + 1) * 4);
        for (const [i, pipeline] of dispatches.entries()) {
            const group = device.createBindGroup({
                layout: pipeline.getBindGroupLayout(0),
                entries: [
                    { binding: 0, resource: { buffer: storage, offset: 0, size: byteLength } },
                    { binding: 1, resource: { buffer: parameters, offset: i * parameterStride, size: 16 } },
                ],
            });
            const pass = encoder.beginComputePass();
            pass.setPipeline(pipeline);
            pass.setBindGroup(0, group);
            pass.dispatchWorkgroups(Math.ceil(count / WORKGROUP_SIZE));
            pass.end();
        }
    }
    return { encoded, byteLength, record };
}
