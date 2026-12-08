// il2native: the WASM platform layer (Platform.cs): the environment, the command line and the host's name.
using System;

namespace Il2Native.Runtime
{
    public static unsafe partial class Platform
    {
        /// <summary>The environment block, the command line and the host name, as the host gives them.</summary>
        public static unsafe class Env
        {
            /// <summary>The environment block into the buffer: its length in bytes (all of it when size is enough).
            /// [DeclaredEffects]: it writes only the bytes of the buffer, which every caller has just taken from NativeMemory
            /// (no object's field or element).</summary>
            [DeclaredEffects]
            [Import("il2native", "env_block")] public static extern int Block(byte* buffer, int size);
            /// <summary>The program's command line (its name first, as Environment.GetCommandLineArgs gives it) as a string
            /// block (count, then each string's length and characters) into the buffer: its length in characters.</summary>
            [Import("il2native", "args_block")] public static extern int Arguments(char* buffer, int size);
            /// <summary>The host's name (UTF-8, its length in bytes; Node's os.hostname()).</summary>
            [Import("il2native", "host_name")] public static extern int HostName(byte* buffer, int size);
        }
    }
}
