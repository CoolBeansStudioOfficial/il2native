// il2native: System.Native's environment and command line (SPEC section 10: every module gets the platform .NET's browser
// target gets: environment variables, as the host gives them). The host writes the block ("name=value", each ended by a
// zero byte, UTF-8) and the arguments (a string block); Environment reads the block once, as upstream's Unix code does
// with environ.
using System;
using System.Runtime.InteropServices;
using Il2Native.Runtime;

internal static partial class Interop
{
    internal static unsafe partial class Sys
    {
        // (the pointer array's first entry is the block itself, freed with it)
        internal static unsafe partial byte** GetEnviron()
        {
            int n = Platform.Env.Block(null, 0);
            byte* data = (byte*)NativeMemory.Alloc((nuint)(n + 1));
            if (n > 0) Platform.Env.Block(data, n);
            data[n] = 0;
            int count = 0;
            for (int i = 0; i < n; i++) if (data[i] == 0) count++;
            byte** all = (byte**)NativeMemory.Alloc((nuint)((count + 2) * sizeof(byte*)));
            all[0] = data;
            int k = 1;
            for (int i = 0; i < n; )
            {
                all[k++] = data + i;
                while (i < n && data[i] != 0) i++;
                i++;
            }
            all[k] = null;
            return all + 1;
        }

        internal static unsafe partial void FreeEnviron(byte** environ)
        {
            NativeMemory.Free(environ[-1]);
            NativeMemory.Free(environ - 1);
        }
    }
}

namespace Il2Native.Runtime
{
    internal static unsafe class CommandLine
    {
        /// <summary>Main(string[])'s argument: the command line after the program's name (never null, as .NET
        /// passes it).</summary>
        public static string[] MainArgs() { var all = Args(); return all.Length <= 1 ? [] : all[1..]; }

        /// <summary>Environment.ProcessPath: the program the host started (its name as the command line gives it, made absolute), null when the host gave none.</summary>
        public static string? ProcessPath()
        {
            var name = Args()[0];
            return string.IsNullOrEmpty(name) ? null : System.IO.Path.GetFullPath(name);
        }

        public static string[] Args()
        {
            int n = Platform.Env.Arguments(null, 0);
            if (n <= 0) return [""];
            char[] b = new char[n];
            fixed (char* p = b) Platform.Env.Arguments(p, n);
            var r = new string[b[0]];
            int k = 1;
            for (int i = 0; i < r.Length; i++) { int len = b[k++]; r[i] = new string(b, k, len); k += len; }
            return r;
        }
    }
}
