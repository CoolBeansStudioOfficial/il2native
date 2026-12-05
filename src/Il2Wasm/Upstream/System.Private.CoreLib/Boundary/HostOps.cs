// il2wasm: asynchronous operations of the host (its fetch: SPEC section 8). An operation is started through an import
// with the id Begin gives; the host reports its end as a completion, which becomes the result of the operation's task
// (completed with RunContinuationsAsynchronously: what awaits it runs from the thread pool). Two ways the completion comes:
// - a build with threads, or a host whose main thread may block: the pump (a background thread, started with the first
//   operation) waits for it through the import host_next_completion (the host's own work never waits for a thread of the
//   module: host/http.mjs);
// - a build with one thread driven by the host's event loop (a browser page, EventLoop.cs): the host calls the export
//   il2wasm_host_complete(op, result, messageLength) when the operation has ended, from its own loop, never inside a call
//   into the module. messageLength -1: the operation succeeded with result; else it failed, and the runtime reads the
//   message (UTF-16, that many chars) at once with the import host_completion_message(op, buffer, length).
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Il2Wasm.Runtime
{
    public static unsafe class HostOps
    {
        static class Host
        {
            /// <summary>Waits for the next completion: its operation, with its result and its message's length (-1:
            /// none; else read it with CompletionMessage).</summary>
            [Import("il2wasm", "host_next_completion")] public static extern int NextCompletion(int* result, int* messageLength);
            /// <summary>A completion's message (UTF-16, the length NextCompletion gave) into the buffer.</summary>
            [Import("il2wasm", "host_completion_message")] public static extern void CompletionMessage(int op, char* buffer, int length);
        }

        static readonly Dictionary<int, TaskCompletionSource<int>> s_pending = [];
        static int s_next;
        static Thread? s_pump;

        /// <summary>A new operation: its id (for the import that starts it) and the task its completion completes.</summary>
        public static int Begin(out Task<int> task)
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            int id;
            lock (s_pending)
            {
                id = ++s_next;
                s_pending[id] = tcs;
                if (EventLoop.HostDriven) EventLoop.RegisterCompletions(static (op, result, length) => Complete(op, result, length));
                else if (s_pump == null)
                {
                    s_pump = new Thread(Pump) { IsBackground = true, Name = ".NET Host Operations" };
                    s_pump.Start();
                }
            }
            task = tcs.Task;
            return id;
        }

        static void Pump()
        {
            while (true)
            {
                int result, length;
                int op = Host.NextCompletion(&result, &length);
                Complete(op, result, length);
            }
        }

        /// <summary>An operation's end: its task completed with the result, or faulted with the host's message (length chars,
        /// read now; -1: none). An operation that is not pending (ended before) is ignored.</summary>
        static void Complete(int op, int result, int length)
        {
            string? message = null;
            if (length >= 0)
            {
                message = new string('\0', length);
                fixed (char* p = message) Host.CompletionMessage(op, p, length);
            }
            TaskCompletionSource<int>? tcs;
            lock (s_pending) { s_pending.Remove(op, out tcs); }
            if (tcs == null) return;
            if (message != null) tcs.SetException(new HostOperationException(message));
            else tcs.SetResult(result);
        }
    }

    /// <summary>A host operation that failed, with the host's message (a fetch's TypeError, AbortError...).</summary>
    public sealed class HostOperationException(string message) : System.Exception(message);
}
