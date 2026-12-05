// The network of a module in Node (SPEC section 8: every module gets HTTP and WebSockets as .NET's browser target
// does): the il2wasm.http_* and il2wasm.ws_* imports, served by io-core.mjs (the browser runtime's http.ts and
// web-socket.ts, ported) in one I/O worker (io.mjs) over Node's global fetch and WebSocket. Every thread's import is a
// synchronous call into the worker; a settled operation is a completion in a shared ring, which the module's pump
// thread (Il2Wasm.Runtime.HostOps) takes through host_next_completion. io-core.mjs says how.
import { Worker } from 'node:worker_threads';
import { IO, IO_BYTES, usesNet, netImports, ioCaller, completionImports } from './io-core.mjs';

export { IO };

/** The process's I/O state (shared with every thread: worker.mjs). */
export function ioShared() {
  return globalThis.__il2wasmIo ??= { ctl: new SharedArrayBuffer(IO_BYTES) };
}

/** Starts the I/O worker for a module that imports the network (once, on the engine thread). */
export function startIo(module, memory) {
  if (!usesNet(module)) return;
  const shared = ioShared();
  if (shared.started) return;
  shared.started = true;
  const w = new Worker(new URL('./io.mjs', import.meta.url), { workerData: { memory, ctl: shared.ctl } });
  w.on('error', (e) => { process.stderr.write(String(e && e.stack || e) + '\n'); process.exit(4); });
  w.unref(); // (pending operations do not keep the process alive once the program is done)
}

export function httpImports(getMemory) {
  const call = (fn, ...args) => ioCaller(ioShared().ctl)(fn, ...args);
  return {
    ...netImports(call),
    host_next_completion: (r, l) => completionImports(ioShared().ctl, getMemory, call).host_next_completion(r, l),
    host_completion_message: (op, buf, len) => { call(IO.message, op, buf, len); },
  };
}
