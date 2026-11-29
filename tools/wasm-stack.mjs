// The stack of a spinning node process: attach to its inspector, pause it, print the call frames (wasm functions by name when
// the module has names), resume. usage: node tools/wasm-stack.mjs <port> [samples] [ms between]
// Start the process with: node --inspect=<port> ... (it prints nothing until a client attaches; it runs on).
const port = process.argv[2] ?? '9229', samples = +(process.argv[3] ?? 3), gap = +(process.argv[4] ?? 2000);
const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const ws = new WebSocket(list[0].webSocketDebuggerUrl);
let id = 0; const pending = new Map(); let paused;
const send = (method, params = {}) => new Promise((res) => { const i = ++id; pending.set(i, res); ws.send(JSON.stringify({ id: i, method, params })); });
ws.onmessage = (m) => {
  const d = JSON.parse(m.data);
  if (d.id && pending.has(d.id)) { pending.get(d.id)(d.result); pending.delete(d.id); }
  else if (d.method === 'Debugger.paused') paused?.(d.params);
};
await new Promise((r) => (ws.onopen = r));
await send('Debugger.enable');
for (let s = 0; s < samples; s++) {
  const p = new Promise((r) => (paused = r));
  await send('Debugger.pause');
  const ev = await p;
  console.log(`--- sample ${s + 1}`);
  for (const f of ev.callFrames.slice(0, 40)) console.log(`  ${f.functionName || '(anonymous)'}  ${f.url.split('/').pop()}:${f.location.lineNumber}:${f.location.columnNumber}`);
  await send('Debugger.resume');
  await new Promise((r) => setTimeout(r, gap));
}
ws.close();
process.exit(0);
