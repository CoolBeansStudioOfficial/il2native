// Proof 5 (SPEC section 13): a game made with stock Godot 4.7.2 .NET, its C# compiled by il2native and played in stock
// Godot's web export through a JavaScript bridge. The steps, each a command (tests/Godot/proof5_hello2d/README.md):
//   node tools/proof5.mjs fetch              the stock .NET editor and the stock web export template from Godot's GitHub
//                                            release (checked), and the engine's extension_api.json, into the cache
//   node tools/proof5.mjs oracle [dir]       the game under the stock editor (.NET), headless: its engine-call logs
//                                            (oracle-calls.txt and oracle-calls-panic.txt, default in
//                                            tests/Godot/proof5_hello2d)
//   node tools/proof5.mjs stub [--panic]     the game's project compiled by il2native (tests/out/proof5/game-net.wasm),
//                                            run in Node on the bridge with the oracle's answers replayed; the calls
//                                            must be the oracle's (--module m.wasm: no compile)
//   node tools/proof5.mjs web                the web variant of the Godot project exported by the stock editor with the
//                                            stock template, the module beside it, the page (tests/out/proof5/site)
//                                            (--module m.wasm: no compile)
//   node tools/proof5.mjs check [--panic]    server + headless Chrome: the module played in the engine with the fixed
//                                            input, the engine-call log compared with the oracle's
//   node tools/proof5.mjs serve [--port n]   the site for a browser; stays up
//   node tools/proof5.mjs ci [--oracle]      fetch, (oracle and its logs compared with the committed ones,) web, stub
//                                            and stub --panic on that module, check and check --panic: the whole proof
// Environment: IL2NATIVE_GODOT_EDITOR (the stock editor's executable), IL2NATIVE_GODOT_TEMPLATES (the export templates'
// directory), IL2NATIVE_GODOT_WEB_TEMPLATE (another web template archive), IL2NATIVE_CACHE, IL2NATIVE_BROWSER.
import { mkdirSync, mkdtempSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { tmpdir } from 'node:os';
import { project, outDir, api, frames, editor, run } from '../tests/Godot/proof5_hello2d/check/common.mjs';

async function oracle(dir) {
  // (the Debug build stock Godot's editor runs a project with)
  if (run('dotnet', ['build', '-c', 'Debug', '-v', 'q', '--nologo'], { cwd: project }) !== 0) return 1;
  run(editor(), ['--headless', '--path', project, '--import']);
  // two fixed inputs: the game played, and the same with the key that makes the script throw
  for (const [file, extra] of [['oracle-calls.txt', []], ['oracle-calls-panic.txt', ['--proof5-panic']]]) {
    const out = resolve(dir ?? project, file);
    const status = run(editor(), ['--headless', '--path', project, '--fixed-fps', String(frames), '--', '--proof5-drive', ...extra],
      { env: { ...process.env, IL2NATIVE_CALL_LOG: out, IL2NATIVE_GODOT_API: api } });
    console.log(`oracle: stock Godot exited ${status}; log at ${out}`);
    if (status !== 0) return 1;
  }
  return 0;
}

async function main() {
  const [step, ...rest] = process.argv.slice(2);
  mkdirSync(outDir, { recursive: true });
  if (step === 'fetch') {
    process.exit(await (await import('../tests/Godot/proof5_hello2d/check/fetch.mjs')).fetchGodot(rest));
  } else if (step === 'oracle') {
    process.exit(await oracle(rest[0]));
  } else if (step === 'stub') {
    process.exit(await (await import('../tests/Godot/proof5_hello2d/check/stub.mjs')).stub(rest));
  } else if (step === 'web') {
    process.exit(await (await import('../tests/Godot/proof5_hello2d/check/web.mjs')).web(rest));
  } else if (step === 'check') {
    process.exit(await (await import('../tests/Godot/proof5_hello2d/check/browser.mjs')).check(rest));
  } else if (step === 'serve') {
    const { site } = await import('../tests/Godot/proof5_hello2d/check/web.mjs');
    const { serve } = await import('../host/web/server.mjs');
    const { existsSync } = await import('node:fs');
    if (!existsSync(join(site, 'godot', 'index.wasm')) || !existsSync(join(site, 'game.wasm'))) { console.error('serve: no site: node tools/proof5.mjs web'); process.exit(1); }
    const i = rest.indexOf('--port');
    const s = await serve(site, i >= 0 ? +rest[i + 1] : 8085);
    console.log(`serve: ${site} at ${s.url}\n  ${s.url}?module=game.wasm&drive=1      the fixed input (the page compares the log with stock Godot's)\n  ${s.url}?module=game.wasm              played by the keyboard`);
  } else if (step === 'ci') {
    // the whole proof, each step's failure the run's
    const { fetchGodot } = await import('../tests/Godot/proof5_hello2d/check/fetch.mjs');
    const { stub, gameModule } = await import('../tests/Godot/proof5_hello2d/check/stub.mjs');
    const { web } = await import('../tests/Godot/proof5_hello2d/check/web.mjs');
    const { check } = await import('../tests/Godot/proof5_hello2d/check/browser.mjs');
    const results = [];
    const step1 = async (name, f) => { console.log(`\n=== proof5 ci: ${name}`); const code = await f(); results.push([name, code]); if (code !== 0) { console.log(`=== proof5 ci: ${name} FAILED (${code})`); } return code; };
    if (await step1('fetch', () => fetchGodot([])) !== 0) process.exit(1);
    process.env.IL2NATIVE_GODOT_EDITOR ??= editor();
    if (rest.includes('--oracle')) {
      // stock Godot on this machine must give the committed logs (they were recorded on Windows)
      await step1('oracle', async () => {
        const dir = mkdtempSync(join(tmpdir(), 'proof5-oracle-'));
        if (await oracle(dir) !== 0) return 1;
        let code = 0;
        for (const f of ['oracle-calls.txt', 'oracle-calls-panic.txt']) {
          const same = readFileSync(join(dir, f), 'utf8').replaceAll('\r\n', '\n') === readFileSync(join(project, f), 'utf8').replaceAll('\r\n', '\n');
          console.log(`oracle: ${f} ${same ? 'equals' : 'DIFFERS from'} the committed one`);
          if (!same) code = 1;
        }
        return code;
      });
    }
    if (await step1('web (compile the game, export the engine)', () => web([])) !== 0) process.exit(1);
    await step1('stub', () => stub(['--module', gameModule]));
    await step1('stub --panic', () => stub(['--module', gameModule, '--panic']));
    await step1('check (the web export, headless Chrome)', () => check([]));
    await step1('check --panic', () => check(['--panic']));
    console.log('\n=== proof5 ci:\n' + results.map(([n, c]) => `  ${c === 0 ? 'passed' : 'FAILED'}  ${n}`).join('\n'));
    process.exit(results.every(([, c]) => c === 0) ? 0 : 1);
  } else {
    console.error('usage: node tools/proof5.mjs fetch|oracle|stub|web|check|serve|ci');
    process.exit(2);
  }
}
await main();
