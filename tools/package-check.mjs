// The NuGet package end to end (SPEC 13.1): a fresh `dotnet new console` project in a temporary directory references
// the package from a local feed, `dotnet publish` compiles it to WASM, and the published module, run by the host the
// publish directory carries (node publish/host/run.mjs), must print what `dotnet run` of the same project prints and
// exit with the same code.
// usage: node tools/package-check.mjs [feed=artifacts/packages] [--keep]
//   (make the package first: dotnet pack src/Il2Native.Package -c Release -o artifacts/packages)
// The packages restore into a NuGet folder of their own, so a package of the same version restored before is not used.
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readdirSync, writeFileSync, readFileSync, existsSync, statSync, rmSync, appendFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const args = process.argv.slice(2);
const keep = args.includes('--keep');
const feed = resolve(args.find((a) => !a.startsWith('--')) ?? 'artifacts/packages');
const packages = readdirSync(feed).filter((f) => /^Il2Native\.\d.*\.nupkg$/.test(f)).sort();
if (packages.length !== 1) { console.error(`package-check: expected one Il2Native.<version>.nupkg in ${feed}, found ${packages.length}`); process.exit(2); }
const version = packages[0].slice('Il2Native.'.length, -'.nupkg'.length);
const nupkgBytes = statSync(join(feed, packages[0])).size;

const root = mkdtempSync(join(tmpdir(), 'il2native-package-'));
const app = join(root, 'App');
const env = { ...process.env, NUGET_PACKAGES: join(root, 'nuget'), DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_NOLOGO: '1' };
const run = (file, argv, cwd = app) => {
  console.log(`> ${file} ${argv.join(' ')}`);
  const r = spawnSync(file, argv, { cwd, env, encoding: 'utf8', maxBuffer: 1 << 28 });
  if (r.error) throw r.error;
  return r;
};
const must = (file, argv, cwd) => {
  const r = run(file, argv, cwd);
  if (r.status !== 0) { console.error(r.stdout + r.stderr); throw new Error(`${file} ${argv.join(' ')} exited with ${r.status}`); }
  return r;
};

let ok = false;
try {
  must('dotnet', ['new', 'console', '-n', 'App', '-o', app], root);
  // (the template's line, then a little more of the language and the libraries, all deterministic)
  appendFileSync(join(app, 'Program.cs'), `
var squares = System.Linq.Enumerable.Range(1, 10).Select(i => i * i).ToList();
Console.WriteLine($"sum of squares: {squares.Sum()}, evens: {string.Join(",", squares.Where(s => s % 2 == 0))}");
var words = new Dictionary<string, int>();
foreach (var w in "the quick brown fox jumps over the lazy dog the end".Split(' ')) words[w] = words.GetValueOrDefault(w) + 1;
Console.WriteLine(string.Join(" ", words.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}")));
try { throw new InvalidOperationException("caught"); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
Console.WriteLine($"args: {args.Length}");
return 3;
`);
  writeFileSync(join(app, 'nuget.config'), `<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="${feed}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
`);
  must('dotnet', ['add', 'package', 'Il2Native', '--version', version]);

  const expected = run('dotnet', ['run', '-c', 'Release']); // (exits with 3: the exit code is compared too)
  const published = run('dotnet', ['publish', '-c', 'Release']);
  if (published.status !== 0) { console.error(published.stdout + published.stderr); throw new Error(`dotnet publish exited with ${published.status}`); }
  const publishDir = readdirSync(join(app, 'bin', 'Release')).map((tfm) => join(app, 'bin', 'Release', tfm, 'publish')).find((d) => existsSync(join(d, 'App.wasm')));
  if (!publishDir) { console.error(published.stdout); throw new Error('dotnet publish wrote no App.wasm'); }
  const runner = join(publishDir, 'host', 'run.mjs');
  if (!existsSync(runner)) throw new Error(`no host in the publish directory (${runner})`);
  if (!existsSync(join(publishDir, 'host', 'web', 'run-page.mjs'))) throw new Error('no page host in the publish directory');
  const actual = run(process.execPath, [runner, join(publishDir, 'App.wasm')], publishDir);

  // the version section (SPEC 11.1.1) names the package's version
  const wasm = readFileSync(join(publishDir, 'App.wasm'));
  const section = wasm.toString('latin1').match(/il2native ([^\n]+)\nabi (\d+)\n/);

  console.log(`\npackage: Il2Native ${version}, ${nupkgBytes} bytes`);
  console.log(`module: ${wasm.length} bytes; version section: ${section ? `il2native ${section[1]}, abi ${section[2]}` : 'missing'}`);
  console.log(`dotnet run: exit ${expected.status}\n${expected.stdout}`);
  console.log(`node host/run.mjs: exit ${actual.status}\n${actual.stdout}${actual.stderr ? `(stderr)\n${actual.stderr}` : ''}`);
  const norm = (s) => s.replace(/\r\n/g, '\n');
  if (norm(actual.stdout) !== norm(expected.stdout)) throw new Error('the module printed something else than dotnet run');
  if (actual.status !== expected.status) throw new Error(`the module exited with ${actual.status}, dotnet run with ${expected.status}`);
  if (!section || section[1] !== version) throw new Error(`the version section does not name ${version}`);
  ok = true;
  console.log('package-check: the published module matches dotnet run');
} catch (e) {
  console.error(`package-check: ${e.message}`);
} finally {
  if (keep || !ok) console.log(`(project kept in ${root})`);
  else rmSync(root, { recursive: true, force: true });
}
process.exit(ok ? 0 : 1);
