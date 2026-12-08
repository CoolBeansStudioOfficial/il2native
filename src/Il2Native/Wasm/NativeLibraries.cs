#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Il2Native.IL.Ir;

namespace Il2Native.Wasm;

/// <summary>The WASM target's native libraries (SPEC 9): side modules (dylink.0) beside the program's assemblies and in
/// their runtimes/browser-wasm/native and runtimes/wasi-wasm/native folders, read for their memory, table, functions and
/// the imports nothing provides; and the host-import modules' JavaScript (`module.imports.mjs`) beside them.</summary>
public static class NativeLibraries
{
    public static NativeLibraryFiles Find(string dir)
    {
        var r = new NativeLibraryFiles();
        foreach (var sub in new[] { dir, Path.Combine(dir, "runtimes", "browser-wasm", "native"), Path.Combine(dir, "runtimes", "wasi-wasm", "native") })
        {
            if (!Directory.Exists(sub)) continue;
            var glue = Directory.GetFiles(sub, "*.imports.mjs");
            Array.Sort(glue, StringComparer.Ordinal);
            foreach (var f in glue) r.HostModules.Add((Path.GetFileName(f)[..^".imports.mjs".Length], f));
            var libs = Directory.GetFiles(sub, "*.wasm");
            Array.Sort(libs, StringComparer.Ordinal);
            foreach (var f in libs) if (Read(f) is { } lib) r.Libraries.Add(lib);
        }
        return r;
    }

    /// <summary>What the host gives a library from the module itself (module "il2native"): the module's allocator, so
    /// a library's malloc is the one heap (the module owns the memory's growth; native/libc/ is the C side).</summary>
    static readonly HashSet<string> s_providedHost = ["alloc", "free"];

    static readonly HashSet<string> s_providedEnv = ["memory", "__memory_base", "__table_base", "__stack_pointer", "__indirect_function_table"];

    /// <summary>A side module's dylink.0 memory info, functions and imports; null when the file is not a side module.</summary>
    public static NativeLibrary? Read(string path)
    {
        byte[] b;
        try { b = File.ReadAllBytes(path); } catch (IOException) { return null; }
        if (b.Length < 8 || b[0] != 0 || b[1] != 0x61 || b[2] != 0x73 || b[3] != 0x6D) return null;
        var lib = new NativeLibrary { Name = System.IO.Path.GetFileNameWithoutExtension(path), Path = path };
        if (lib.Name.StartsWith("lib", StringComparison.Ordinal) && lib.Name.Length > 3) lib.Name = lib.Name[3..];
        int pos = 8;
        bool dylink = false;
        var types = new List<LowSig>();
        var funcTypes = new List<int>();
        int importedFuncs = 0;
        var exports = new List<(string name, int index)>();
        var exportNames = new HashSet<string>(StringComparer.Ordinal);
        var gotImports = new List<string>();
        uint U() { uint r = 0; int s = 0; while (true) { byte x = b[pos++]; r |= (uint)(x & 0x7F) << s; if ((x & 0x80) == 0) return r; s += 7; } }
        string Name() { int n = (int)U(); var s = Encoding.UTF8.GetString(b, pos, n); pos += n; return s; }
        void Limits() { byte flag = b[pos++]; U(); if ((flag & 1) != 0) U(); }
        // (a value type's byte in the module to the IR's kind: i32 0x7F, i64 0x7E, f32 0x7D, f64 0x7C, v128 0x7B, exnref 0x69)
        VK Val() => b[pos++] switch
        {
            0x7F => VK.I32, 0x7E => VK.I64, 0x7D => VK.F32, 0x7C => VK.F64, 0x7B => VK.V128, 0x69 => VK.Exn,
            var x => throw new InvalidDataException($"{path}: a value type 0x{x:x2} the compiler does not read"),
        };
        while (pos < b.Length)
        {
            byte id = b[pos++];
            int size = (int)U();
            int end = pos + size;
            switch (id)
            {
                case 0:
                    {
                        var name = Name();
                        if (name == "dylink.0")
                        {
                            dylink = true;
                            while (pos < end)
                            {
                                byte sub = b[pos++]; int len = (int)U(); int subEnd = pos + len;
                                if (sub == 1) { lib.MemorySize = (int)U(); lib.MemoryAlign = (int)U(); lib.TableSize = (int)U(); U(); }
                                pos = subEnd;
                            }
                        }
                        break;
                    }
                case 1:
                    for (uint n = U(), i = 0; i < n; i++)
                    {
                        pos++; // 0x60
                        var ps = new VK[U()]; for (int k = 0; k < ps.Length; k++) ps[k] = Val();
                        var rs = new VK[U()]; for (int k = 0; k < rs.Length; k++) rs[k] = Val();
                        types.Add(new LowSig(ps, rs));
                    }
                    break;
                case 2:
                    for (uint n = U(), i = 0; i < n; i++)
                    {
                        var module = Name(); var field = Name(); byte kind = b[pos++];
                        switch (kind)
                        {
                            case 0: U(); importedFuncs++; break;
                            case 1: pos++; Limits(); break;
                            case 2: Limits(); break;
                            case 3: pos += 2; break;
                            case 4: pos++; U(); break;
                        }
                        bool ok = module == "env" && s_providedEnv.Contains(field) || module is "GOT.mem" or "GOT.func" || module == "il2native" && s_providedHost.Contains(field);
                        if (module is "GOT.mem" or "GOT.func") gotImports.Add(field);
                        if (!ok) lib.Unresolved.Add(module + "." + field);
                    }
                    break;
                case 3:
                    for (uint n = U(), i = 0; i < n; i++) funcTypes.Add((int)U());
                    break;
                case 7:
                    for (uint n = U(), i = 0; i < n; i++)
                    {
                        var name = Name(); byte kind = b[pos++]; int index = (int)U();
                        exportNames.Add(name);
                        if (kind == 0) exports.Add((name, index));
                    }
                    break;
            }
            pos = end;
        }
        if (!dylink) return null;
        // (an export's type: imported functions come first in the index space, and a side module imports none it
        // can resolve, so an exported import is not a definition of its own)
        foreach (var (name, index) in exports)
        {
            int local = index - importedFuncs;
            if (local >= 0 && local < funcTypes.Count) lib.Functions[name] = types[funcTypes[local]];
        }
        // (a GOT entry resolves to the library's own export of that name)
        foreach (var g in gotImports) if (!exportNames.Contains(g)) lib.Unresolved.Add("GOT." + g);
        return lib;
    }
}
