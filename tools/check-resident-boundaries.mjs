// Run after restoring the resident phase projects, or the active IL project with --active.
import {spawnSync} from 'node:child_process';
import {mkdtempSync, rmdirSync, unlinkSync, writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const folder = mkdtempSync(join(tmpdir(), 'il2native-boundary-'));
const escapeXml = value => value.replaceAll('&', '&amp;').replaceAll('"', '&quot;').replaceAll('<', '&lt;');
const sources = [];
const targets = join(folder, 'Boundary.targets');

const projects = {
    Front:'Compiler.Front',
    Middle:'Compiler.Middle',
    Wasm:'Compiler.Backend',
    Active:'IL',
    ActiveFront:'Front',
    ActiveDriver:'Driver',
    ActiveWasm:'Wasm'
};
const environment = {...process.env, DOTNET_CLI_UI_LANGUAGE:'en-US'};
const type = name => 'internal static object Read() => typeof(' + name + ');';
const active = process.argv[2] === '--active';
if (process.argv.length > (active ? 3 : 2)) throw Error('Expected no argument, or --active');
const probes = active ? [
    ['Active', 'IBackEnd', 'CS0246', type('IBackEnd')],
    ['Active', 'IHostGlue', 'CS0246', type('IHostGlue')],
    ['ActiveFront', 'IlCompiler', 'CS0234', type('global::Il2Native.IL.Lower.IlCompiler'), 'Lower'],
    ['ActiveFront', 'IBackEnd', 'CS0246', type('IBackEnd')],
    ['ActiveFront', 'LowModule', 'CS0246', type('LowModule')],
    ['ActiveFront', 'LowBuilder', 'CS0246', type('LowBuilder')],
    ['Active', 'WasmArtifactSections', 'CS0234', type('global::Il2Native.Wasm.WasmArtifactSections'), 'Wasm'],
    ['ActiveFront', 'WasmArtifactSections', 'CS0234', type('global::Il2Native.Wasm.WasmArtifactSections'), 'Wasm'],
    ['ActiveDriver', 'WasmTarget', 'CS0234', type('global::Il2Native.Wasm.WasmTarget'), 'Wasm'],
    ['ActiveFront', 'WasmFeatures', 'CS0234', type('global::Il2Native.Wasm.WasmFeatures'), 'Wasm'],
    ['Active', 'WasmFeatures', 'CS0234', type('global::Il2Native.Wasm.WasmFeatures'), 'Wasm'],
    ['ActiveDriver', 'WasmFeatures', 'CS0234', type('global::Il2Native.Wasm.WasmFeatures'), 'Wasm'],
    ['ActiveWasm', 'IlContext', 'CS0234', type('global::Il2Native.IL.Types.IlContext'), 'Types'],
    ['ActiveWasm', 'AttributeSource', 'CS0234', type('global::Il2Native.IL.Types.AttributeSource'), 'Types'],
    ['ActiveWasm', 'ILReader', 'CS0122', type('global::Internal.IL.ILReader')],
    ['ActiveWasm', 'GetILBytes', 'CS0122',
        'internal static byte[] Read(global::Internal.IL.MethodIL method) => method.GetILBytes();'],
    ['ActiveWasm', 'EcmaMethodIL.Create', 'CS1929',
        'internal static object Read(global::Internal.TypeSystem.Ecma.EcmaMethod method) => global::Internal.IL.EcmaMethodIL.Create(method);',
        'EcmaMethodIL'],
    ['ActiveWasm', 'PEReader', 'CS1061',
        'internal static object Read(global::Internal.TypeSystem.Ecma.EcmaModule module) => module.PEReader;'],
    ['ActiveWasm', 'ReplaceBody', 'CS0200',
        'internal static void Write(LowFunction function) => function.Body = null;', 'Body'],
    ['ActiveWasm', 'ReplaceSignature', 'CS0200',
        'internal static void Write(LowFunction function) => function.Sig = new([], []);', 'Sig'],
    ['ActiveWasm', 'Wave', 'CS0117',
        'internal static object? Read() => LowModule.Wave;'],
    ['ActiveWasm', 'ResetBody', 'CS1061',
        'internal static void Write(LowFunction function) => function.ResetBody();'],
    ['ActiveWasm', 'LowBuilder', 'CS1729',
        'internal static object Write(LowFunction function) => new LowBuilder(function);'],
    ['ActiveWasm', 'LeafDestroy', 'CS1061',
        'internal static object? Read(LowModuleView source) => source.LeafDestroy;'],
    ['ActiveWasm', 'AddFunction', 'CS1061',
        'internal static object? Write(LowModuleView source) => source.AddFunction("not allowed", new([], []));'],
    ['ActiveWasm', 'Functions', 'CS0200',
        'internal static void Write(LowModuleView source) => source.Functions = default;'],
    ['ActiveWasm', 'RequiredMemoryBytes', 'CS0200',
        'internal static void Write(LowModule source) => source.RequiredMemoryBytes = 0;'],
    ['ActiveWasm', 'Sections', 'CS0200',
        'internal static void Write(LowModule source) => source.Sections = default;']
] : [
    ['Front', 'LowPlan', 'CS0246', type('LowPlan')],
    ['Front', 'FeaturePolicy', 'CS0246', type('FeaturePolicy')],
    ['Middle', 'FeaturePolicy', 'CS0246', type('FeaturePolicy')],
    ['Middle', 'IntegerGraph', 'CS0246', type('IntegerGraph')],
    ['Middle', 'WasmLayout', 'CS0246', type('WasmLayout')],
    ['Wasm', 'SsaRows', 'CS0246', type('SsaRows')],
    ['Wasm', 'TemplateQueueLayout', 'CS0246', type('TemplateQueueLayout')],
    ['Wasm', 'Store', 'CS1061',
        'internal static void Write<T,W>(LowModule<T,W> source,T i) where W : IByteWords<T> => source.Functions.Store(i,i,i);'],
    ['Wasm', 'Drain', 'CS1061',
        'internal static void Queue<T,W>(W output) where W : IByteWords<T> => output.Drain();']
];

try {
    for (const phase of new Set(probes.map(([phase]) => phase))) {
        const assembly = active ? 'Il2Native.' + projects[phase] : 'Il2Native.Compiler.' + phase;
        const project = join('src', 'Il2Native', projects[phase], assembly + '.csproj');
        const ns = active ? 'Il2Native.IL.Ir' : 'Il2Native.Compiler.Resident';
        const batch = probes.filter(([name]) => name === phase).map(([, symbol, error, body, rejectedName = symbol], i) => {
            const name = 'Rejected_' + symbol + '.cs';
            const file = join(folder, name);
            sources.push(file);
            writeFileSync(file, 'namespace ' + ns + '; internal static class RejectedPhaseAccess' + i + ' { ' + body + ' }');
            return {name, file, symbol, error, rejectedName};
        });
        writeFileSync(targets, '<Project><ItemGroup Condition="\'$(MSBuildProjectName)\' == \'' + assembly + '\'">' +
            batch.map(({file}) => '<Compile Include="' + escapeXml(file) + '" />').join('') + '</ItemGroup></Project>');
        const result = spawnSync('dotnet', ['build', project, '-c', 'Release', '--no-restore', '--nologo', '-v:q',
            '-p:CustomBeforeMicrosoftCommonTargets=' + targets], {cwd:root, encoding:'utf8', env:environment});
        const output = [result.stdout, result.stderr].filter(Boolean).join('\n');
        const diagnostics = output.split('\n');
        for (const {name, symbol, error, rejectedName} of batch) {
            if (!result.status || !diagnostics.some(line =>
                line.includes(name) && line.includes('error ' + error) && line.includes(rejectedName))) {
                throw Error(phase + ' must reject ' + symbol + ' with ' + error + '\n' + output, {cause:result.error});
            }
            console.log('PASS: ' + phase + ' rejects ' + symbol + ' (' + error + ')');
        }
    }
} finally {
    for (const file of [...sources, targets]) {
        try { unlinkSync(file); } catch (error) { if (error.code !== 'ENOENT') throw error; }
    }
    rmdirSync(folder);
}
