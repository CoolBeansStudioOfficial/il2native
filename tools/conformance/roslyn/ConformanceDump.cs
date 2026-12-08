// il2native's conformance dump (MIT, part of il2native's tools/conformance, not of Roslyn). tools/conformance/roslyn-tests.mjs
// copies this file into a pinned Roslyn checkout's src/Compilers/Test/Core and adds one call to it in
// CompilationVerifier.EmitAndVerify, where a CompileAndVerify with an expected output or return code runs the program
// it compiled. With IL2NATIVE_ROSLYN_DUMP set to a directory, each such run is written there as one case: the program's
// assemblies (the emitted one and every reference .NET's shared framework does not have), its arguments, the output and
// return code the test expects, and what the run gave under .NET in the test process. The test itself goes on as before.
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Microsoft.CodeAnalysis.Test.Utilities
{
    internal static class ConformanceDump
    {
        static readonly string? s_root = Environment.GetEnvironmentVariable("IL2NATIVE_ROSLYN_DUMP");
        static readonly ConcurrentDictionary<string, int> s_counts = new();
        static readonly string s_runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? "";

        /// <summary>Writes the case; returns its directory (null when dumping is off or the case cannot be written).</summary>
        public static string? Write(ModuleData main, ImmutableArray<ModuleData> modules, string? expectedOutput, bool trimOutput, int? expectedReturnCode, string[]? args)
        {
            if (string.IsNullOrEmpty(s_root)) return null;
            try
            {
                var test = TestName();
                var n = s_counts.AddOrUpdate(test, 0, (_, v) => v + 1);
                var dir = Path.Combine(s_root, Sanitize(test) + "#" + n);
                Directory.CreateDirectory(dir);
                var files = new List<object>();
                var framework = new List<string>();
                foreach (var m in modules)
                {
                    bool isMain = ReferenceEquals(m, main) || m.Mvid == main.Mvid;
                    var simple = m.Kind == OutputKind.NetModule ? m.FullName : m.SimpleName;
                    if (!isMain && !m.InMemoryModule && File.Exists(Path.Combine(s_runtimeDir, simple + ".dll"))) { framework.Add(m.FullName); continue; }
                    if (!isMain && m.IsCorLib) { framework.Add(m.FullName); continue; }
                    var file = simple + (m.Kind == OutputKind.NetModule ? "" : m.Kind == OutputKind.ConsoleApplication || m.Kind == OutputKind.WindowsApplication ? ".exe" : ".dll");
                    if (m.Kind != OutputKind.NetModule && !file.EndsWith(".dll") && !file.EndsWith(".exe")) file += ".dll";
                    File.WriteAllBytes(Path.Combine(dir, file), m.Image.ToArray());
                    files.Add(new { file, identity = m.FullName, kind = m.Kind.ToString(), main = isMain, inMemory = m.InMemoryModule });
                }
                var info = new Dictionary<string, object?>
                {
                    ["test"] = test, ["index"] = n, ["assembly"] = Path.GetFileNameWithoutExtension(TestAssembly() ?? ""),
                    ["files"] = files, ["framework"] = framework, ["args"] = args ?? Array.Empty<string>(),
                    ["expectedOutput"] = expectedOutput, ["trimOutput"] = trimOutput, ["expectedReturnCode"] = expectedReturnCode,
                };
                File.WriteAllText(Path.Combine(dir, "case.json"), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
                return dir;
            }
            catch (Exception e)
            {
                try { File.AppendAllText(Path.Combine(s_root, "dump-errors.txt"), e + "\n"); } catch { }
                return null;
            }
        }

        /// <summary>What the run in the test process gave (under the test's .NET), beside the case.</summary>
        public static void Observed(string? dir, int exitCode, string output, string errorOutput)
        {
            if (dir == null) return;
            try { File.WriteAllText(Path.Combine(dir, "observed.json"), JsonSerializer.Serialize(new { exitCode, output, errorOutput })); } catch { }
        }

        static string? TestAssembly() => s_testAssembly;
        static string? s_testAssembly;

        /// <summary>The xunit test method on the stack: the frame whose method carries a Fact or Theory attribute (by name).</summary>
        static string TestName()
        {
            foreach (var f in new StackTrace(2, false).GetFrames() ?? Array.Empty<StackFrame>())
            {
                var m = f.GetMethod();
                if (m == null) continue;
                foreach (var a in m.CustomAttributes)
                {
                    var name = a.AttributeType.Name;
                    if (name.EndsWith("FactAttribute") || name.EndsWith("TheoryAttribute"))
                    {
                        s_testAssembly ??= m.DeclaringType?.Assembly.Location;
                        return (m.DeclaringType?.FullName ?? "?") + "." + m.Name;
                    }
                }
            }
            return "unknown";
        }

        static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
            var r = sb.ToString();
            return r.Length > 150 ? r[..150] : r;
        }
    }
}
