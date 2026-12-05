// Fails (exit 1) if the retired cs2wasm compiler comes back. cs2wasm compiled C# source (Roslyn syntax trees, the
// "operation tree" front end) to WebAssembly; it was replaced by il2wasm's IL front end on 2026-11-23 and removed on
// 2026-12-04 (SPEC 12). It must not be revived, restored from history or used as a fallback: every fix goes into the
// IL front end. See docs/STATUS.md, "The retired compiler". CI runs this first.
// usage: node tools/retired-check.mjs
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const files = execFileSync('git', ['ls-files'], { cwd: root, encoding: 'utf8' }).split('\n').filter(Boolean);

// the retired compiler's projects and test runner, and the IL front end's old separate command line (the C# programs
// of tests/Conformance, tests/Load and tests/selfhost/csc stay: they are programs to compile, not the compiler)
const retiredPaths = [
  /^src\/Cs2Wasm/i, /^tests\/Cs2Wasm/i, /^tests\/Il2Wasm\.Tests\//, /^src\/Il2Wasm\.IL\.Cli\//,
];
// code that would reach for it: a project or namespace named Cs2Wasm, or the switch that picked the front end
const retiredCode = /\bCs2Wasm\b|IL2WASM_FRONTEND/;
const codeFile = /\.(cs|csproj|props|targets|sln|mjs|js|sh|ps1|yml)$/;

const problems = [];
for (const f of files) {
  if (retiredPaths.some((r) => r.test(f))) problems.push(`${f}: a path of the retired cs2wasm compiler`);
  else if (codeFile.test(f) && f !== 'tools/retired-check.mjs') {
    if (!existsSync(join(root, f))) continue;
    const text = readFileSync(join(root, f), 'utf8');
    const m = text.match(retiredCode);
    if (m) problems.push(`${f}: names "${m[0]}" (the retired cs2wasm compiler)`);
  }
}
if (problems.length) {
  console.error('cs2wasm is retired and must not come back (docs/STATUS.md, "The retired compiler"):');
  for (const p of problems) console.error('  ' + p);
  process.exit(1);
}
console.log(`retired-check: ${files.length} files, none of the retired compiler`);
