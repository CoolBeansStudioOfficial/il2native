// The IL front end's build of a tools/ program (bench.mjs, frames.mjs): the sources plus a Main, as one .cs, compiled
// to IL by Roslyn and then to WebAssembly by the IL front end (il2native's compiler), through the IL tests' `framework`
// mode against the framework directory (--fw, $IL2NATIVE_FRAMEWORK, else artifacts/framework; tools/build-corelib.mjs
// makes it). The compiler's switches come from the environment (IL2NATIVE_NO_..., IL2NATIVE_MEM_NAIVE, ...).
// A module, not a command: import { ilBuild } from './il-build.mjs'; ilBuild(root, { sources, main, out, fw, build, env }).
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

export function ilBuild(root, { sources, main, out, fw, build = true, env = process.env }) {
  const tests = join(root, 'tests', 'Il2Native.IL.Tests', 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
  if (build) execFileSync('dotnet', ['build', join(root, 'tests', 'Il2Native.IL.Tests'), '-c', 'Release', '-v', 'q', '--nologo'], { stdio: ['ignore', 'ignore', 'inherit'] });
  const framework = fw ?? env.IL2NATIVE_FRAMEWORK ?? join(root, 'artifacts', 'framework');
  if (!existsSync(join(framework, 'System.Private.CoreLib.dll'))) throw new Error(`no framework at ${framework}: node tools/build-corelib.mjs, or --fw <dir>`);
  const cs = out.replace(/\.wasm$/, '.cs');
  writeFileSync(cs, sources.map((f) => readFileSync(f, 'utf8')).join('\n') + '\n' + main + '\n');
  const t0 = Date.now();
  execFileSync('dotnet', [tests, 'framework', framework, cs, out], { stdio: ['ignore', 'ignore', 'inherit'], env });
  return Date.now() - t0;
}
