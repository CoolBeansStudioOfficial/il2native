// Checks of host/nuget.mjs, the self-hosted toolchain's NuGet client (docs/SELFHOST-PROJECT.md): versions, ranges and
// frameworks as NuGet orders them, then a live restore of samples/selfhost-project from nuget.org into a temporary
// folder, whose lock file must equal the committed one (which is what NuGet itself writes for the project, content
// hashes included), and whose packages must give the assemblies the build reads. No .NET needed. CI runs it first.
// usage: node tools/nuget-check.mjs [--offline]
import { mkdtempSync, rmSync, readFileSync } from 'node:fs';
import * as fs from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compareVersions, parseRange, satisfies, normalizeVersion, nearestFramework, formatRange, lowestSatisfying,
  parseNuspec, dependenciesFor, assetsFor, Feed, contentHash } from '../host/nuget.mjs';
import { planBuild, frameworkDefines } from '../host/project.mjs';

const root = join(fileURLToPath(import.meta.url), '..', '..');
let bad = 0;
const eq = (what, got, want) => {
  const g = JSON.stringify(got), w = JSON.stringify(want);
  if (g !== w) { console.log(`FAILED ${what}: ${g}, expected ${w}`); bad++; }
};

// versions: SemVer 2.0 order, a release after its prereleases, numeric prerelease parts below alphanumeric ones
const order = ['1.0.0-alpha', '1.0.0-alpha.1', '1.0.0-alpha.beta', '1.0.0-beta', '1.0.0-beta.2', '1.0.0-beta.11', '1.0.0-rc.1', '1.0.0', '1.0.0.1', '1.0.1', '1.10.0', '2.0.0'];
for (let i = 0; i + 1 < order.length; i++) eq(`${order[i]} < ${order[i + 1]}`, compareVersions(order[i], order[i + 1]), -1);
eq('1.0 == 1.0.0.0', compareVersions('1.0', '1.0.0.0'), 0);
eq('normalize 1.02.0.0', normalizeVersion('1.02.0.0'), '1.2.0');
eq('normalize 1.0.0.4+meta', normalizeVersion('1.0.0.4+meta'), '1.0.0.4');
// ranges
eq('1.2 satisfies 1.2.0', satisfies(parseRange('1.2'), '1.2.0'), true);
eq('[1.0,2.0) excludes 2.0', satisfies(parseRange('[1.0,2.0)'), '2.0.0'), false);
eq('(,2.0] holds 0.1', satisfies(parseRange('(,2.0]'), '0.1'), true);
eq('[1.5] is exact', satisfies(parseRange('[1.5]'), '1.5.1'), false);
eq('lowest of [1.0,2.0)', lowestSatisfying(['0.9.0', '1.0.0-beta', '1.1.0', '1.0.1', '2.0.0'], parseRange('[1.0,2.0)')), '1.0.1');
eq('lowest with a prerelease bound', lowestSatisfying(['1.0.0-beta', '1.0.0'], parseRange('1.0.0-alpha')), '1.0.0-beta');
eq('range format', [formatRange('0.37.0'), formatRange('[1.0,2.0)'), formatRange('[1.5]'), formatRange('8.0.0', true)], ['[0.37.0, )', '[1.0.0, 2.0.0)', '[1.5.0]', '8.0.0']);
// frameworks: the nearest compatible one, as NuGet picks it for a net11.0 project
eq('nearest net', nearestFramework('net11.0', ['netstandard2.0', 'net6.0', 'net8.0', 'net462']), 'net8.0');
eq('no newer net', nearestFramework('net8.0', ['net9.0', 'netstandard2.1']), 'netstandard2.1');
eq('nuspec names', nearestFramework('net11.0', ['.NETStandard2.0', '.NETFramework4.6.2', 'net8.0-windows7.0']), '.NETStandard2.0');
eq('netcoreapp over netstandard', nearestFramework('net11.0', ['netstandard2.1', 'netcoreapp3.1']), 'netcoreapp3.1');
eq('netstandard2.1 is the highest', nearestFramework('net11.0', ['netstandard2.2', 'netstandard1.3']), 'netstandard1.3');
eq('defines', frameworkDefines('net6.0').slice(0, 5), ['NET', 'NET6_0', 'NETCOREAPP', 'NET5_0_OR_GREATER', 'NET6_0_OR_GREATER']);
// nuspec
const ns = parseNuspec(`<?xml version="1.0"?><package xmlns="x"><metadata><id>A</id><version>1.0.0</version><dependencies>
  <group targetFramework=".NETStandard2.0"><dependency id="B" version="1.0.0" exclude="Build,Analyzers" /><dependency id="C" version="[2.0,3.0)" /></group>
  <group targetFramework="net8.0" /></dependencies></metadata></package>`);
eq('nuspec net8 group is empty', dependenciesFor(ns, 'net11.0'), []);
eq('nuspec netstandard group', dependenciesFor(ns, 'net7.0').map((d) => [d.id, d.range, d.exclude]), [['B', '1.0.0', 'build,analyzers'], ['C', '[2.0,3.0)', '']]);
eq('nuspec without groups', dependenciesFor(parseNuspec('<package><metadata><id>A</id><version>1</version><dependencies><dependency id="X" version="1"/></dependencies></metadata></package>'), 'net11.0').map((d) => d.id), ['X']);
// assets: ref/ for compiling, lib/ (or runtimes/browser-wasm/lib/) for running, the nearest framework of each
eq('assets', assetsFor(['lib/netstandard2.0/A.dll', 'lib/net8.0/A.dll', 'lib/net8.0/A.xml', 'ref/net8.0/A.dll', 'lib/net462/A.dll'], 'net11.0'),
  { compile: ['ref/net8.0/A.dll'], runtime: ['lib/net8.0/A.dll'] });
eq('placeholder', assetsFor(['lib/net8.0/_._', 'lib/netstandard2.0/A.dll'], 'net11.0'), { compile: [], runtime: [] });
// the content hash of an unsigned archive is the file's own hash
{
  const z = new Uint8Array([0x50, 0x4b, 5, 6, ...new Array(18).fill(0)]);
  const h = await contentHash(z);
  const want = Buffer.from(await crypto.subtle.digest('SHA-512', z)).toString('base64');
  eq('unsigned content hash', h, want);
}

if (!process.argv.includes('--offline')) {
  // a live restore of the sample: the lock file NuGet writes, byte for byte
  const sample = join(root, 'samples', 'selfhost-project');
  const tmp = mkdtempSync(join(tmpdir(), 'nuget-check-'));
  try {
    for (const f of ['selfhost-project.csproj', 'Program.cs']) fs.copyFileSync(join(sample, f), join(tmp, f));
    const v = (p) => p.replaceAll('\\', '/');
    const io = {
      exists: async (p) => fs.existsSync(p), readFile: async (p) => new Uint8Array(fs.readFileSync(p)),
      writeFile: async (p, b) => fs.writeFileSync(p, b), mkdir: async (p) => fs.mkdirSync(p, { recursive: true }),
      list: async (d) => fs.readdirSync(d, { recursive: true, withFileTypes: true }).filter((e) => e.isFile())
        .map((e) => v(join(e.parentPath ?? e.path, e.name)).slice(v(d).length + 1)),
    };
    const plan = await planBuild(v(join(tmp, 'selfhost-project.csproj')), { io, packagesRoot: v(join(tmp, 'packages')) });
    eq('lock file', readFileSync(join(tmp, 'packages.lock.json'), 'utf8'), readFileSync(join(sample, 'packages.lock.json'), 'utf8'));
    eq('packages', plan.packages.map((p) => `${p.id} ${p.version}${p.direct ? '' : ' (transitive)'}`),
      ['ColorCode.Core 2.0.15 (transitive)', 'ColorCode.HTML 2.0.15 (transitive)', 'Markdig 0.41.3 (transitive)', 'Markdown.ColorCode 3.0.1']);
    eq('runtime assemblies', plan.runtimeFiles.map((f) => f.from.split('/').slice(-3).join('/')),
      ['lib/netstandard2.0/ColorCode.Core.dll', 'lib/netstandard2.0/ColorCode.HTML.dll', 'lib/net9.0/Markdig.dll', 'lib/net9.0/Markdown.ColorCode.dll']);
    eq('references', plan.references.length, 5);
    // a second restore takes the lock file's versions and finds the packages in place
    const again = await planBuild(v(join(tmp, 'selfhost-project.csproj')), { io, packagesRoot: v(join(tmp, 'packages')), feed: 'http://invalid.invalid/index.json' });
    eq('restore from the lock and the packages folder', again.packages.map((p) => p.contentHash), plan.packages.map((p) => p.contentHash));
  } catch (e) {
    console.log(`FAILED the live restore: ${e.stack}`); bad++;
  } finally { rmSync(tmp, { recursive: true, force: true }); }
}
console.log(bad ? `nuget-check: ${bad} failed` : 'nuget-check: all passed');
process.exit(bad ? 1 : 0);
