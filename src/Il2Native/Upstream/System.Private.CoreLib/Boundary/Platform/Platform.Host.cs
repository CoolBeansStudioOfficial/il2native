// il2native: the WASM platform layer (Platform.cs): the host's event loop, its operations' completions, and its JavaScript (the browser target's interop).
using System;

namespace Il2Native.Runtime
{
    public static unsafe partial class Platform
    {
        /// <summary>The host's event loop (EventLoop.cs is over it).</summary>
        public static class Loop
        {
            /// <summary>Calls il2native_timers after ms milliseconds, in place of the call asked for before (one at a time).</summary>
            [Import("il2native", "schedule_timer")] public static extern void ScheduleTimer(int ms);
            /// <summary>Calls il2native_work from the host's loop, soon (a macrotask), once however often it is asked before.</summary>
            [Import("il2native", "schedule_work")] public static extern void ScheduleWork();
            /// <summary>Main is async: it returns now, and main_finished says when its task has ended.</summary>
            [Import("il2native", "main_async")] public static extern void MainAsync();
            /// <summary>The async Main's task has ended, with this exit code.</summary>
            [Import("il2native", "main_finished")] public static extern void MainFinished(int exitCode);
        }

        /// <summary>Completions of host operations (HostOps.cs is over it).</summary>
        public static unsafe class Completions
        {
            /// <summary>Waits for the next completion: its operation, with its result and its message's length (-1:
            /// none; else read it with CompletionMessage).</summary>
            [Import("il2native", "host_next_completion")] public static extern int NextCompletion(int* result, int* messageLength);
            /// <summary>A completion's message (UTF-16, the length NextCompletion gave) into the buffer.</summary>
            [Import("il2native", "host_completion_message")] public static extern void CompletionMessage(int op, char* buffer, int length);
        }

        /// <summary>The console's own clear and the JavaScript interop of the browser target (Natives/InternalCalls.cs is over it).</summary>
        public static unsafe class Js
        {
            [Import("il2native", "console_clear")] public static extern void ConsoleClear();
            [Import("il2native", "js_bind_import")] public static extern int BindJSImport(void* signature);
            [Import("il2native", "js_invoke_import")] public static extern void InvokeJSImport(int functionHandle, int arguments);
            [Import("il2native", "js_invoke_function")] public static extern void InvokeJSFunction(int functionHandle, int arguments);
            [Import("il2native", "js_cancel_promise")] public static extern void CancelPromise(int taskHolderGCHandle);
            [Import("il2native", "js_resolve_or_reject_promise")] public static extern void ResolveOrRejectPromise(int arguments);
            [Import("il2native", "js_release_cs_owned_object")] public static extern void ReleaseCSOwnedObject(int jsHandle);
        }
    }
}
