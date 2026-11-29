// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// (dotnet/runtime v11.0.0, AsyncHelpers.NonBrowser.cs, in place of AsyncHelpers.Browser.cs: an async Main is waited for.
// The browser file registers a continuation with the page's JavaScript event loop (SystemJS_ResolveMainPromise), which an
// il2wasm module does not have: its host runs Main to its end, as the host of a native program does.)

using System.Diagnostics;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices
{
    public static partial class AsyncHelpers
    {
        /// <summary>This method is intended to be used by a compiler-generated async entry point.</summary>
        [StackTraceHidden]
        public static void HandleAsyncEntryPoint(Task task)
        {
            task.GetAwaiter().GetResult();
        }

        /// <summary>This method is intended to be used by a compiler-generated async entry point.</summary>
        [StackTraceHidden]
        public static int HandleAsyncEntryPoint(Task<int> task)
        {
            return task.GetAwaiter().GetResult();
        }
    }
}
