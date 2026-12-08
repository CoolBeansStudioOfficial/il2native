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
using Roslyn.Test.Utilities;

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
                var files = new List<string>();
                var framework = new List<string>();
                foreach (var m in modules)
                {
                    bool isMain = ReferenceEquals(m, main) || m.Mvid == main.Mvid;
                    var simple = m.Kind == OutputKind.NetModule ? m.FullName : m.SimpleName;
                    if (!isMain && !m.InMemoryModule && File.Exists(Path.Combine(s_runtimeDir, simple + ".dll"))) { framework.Add(m.FullName); continue; }
                    if (!isMain && m.IsCorLib) { framework.Add(m.FullName); continue; }
                    var file = simple + (m.Kind == OutputKind.NetModule ? "" : m.Kind == OutputKind.ConsoleApplication || m.Kind == OutputKind.WindowsApplication ? ".exe" : ".dll");
                    if (m.Kind != OutputKind.NetModule && !file.EndsWith(".dll") && !file.EndsWith(".exe")) file += ".dll";
                    // (a reference is written once per dump directory, by its MVID: many tests share the same references)
                    string rel;
                    if (isMain) { rel = file; File.WriteAllBytes(Path.Combine(dir, file), m.Image.ToArray()); }
                    else
                    {
                        var shared = Path.Combine(s_root, "_deps", m.Mvid.ToString("N"));
                        Directory.CreateDirectory(shared);
                        var to = Path.Combine(shared, file);
                        if (!File.Exists(to)) File.WriteAllBytes(to, m.Image.ToArray());
                        rel = "../_deps/" + m.Mvid.ToString("N") + "/" + file;
                    }
                    files.Add($"{{\"file\": {Str(rel)}, \"bytes\": {m.Image.Length}, \"identity\": {Str(m.FullName)}, \"kind\": {Str(m.Kind.ToString())}, \"main\": {(isMain ? "true" : "false")}, \"inMemory\": {(m.InMemoryModule ? "true" : "false")}}}");
                }
                var json = new StringBuilder("{\n");
                json.Append("  \"test\": ").Append(Str(test)).Append(",\n");
                json.Append("  \"index\": ").Append(n).Append(",\n");
                json.Append("  \"assembly\": ").Append(Str(Path.GetFileNameWithoutExtension(TestAssembly() ?? ""))).Append(",\n");
                json.Append("  \"files\": [").Append(string.Join(", ", files)).Append("],\n");
                json.Append("  \"framework\": [").Append(string.Join(", ", framework.Select(Str))).Append("],\n");
                json.Append("  \"args\": [").Append(string.Join(", ", (args ?? Array.Empty<string>()).Select(Str))).Append("],\n");
                json.Append("  \"expectedOutput\": ").Append(expectedOutput == null ? "null" : Str(expectedOutput)).Append(",\n");
                json.Append("  \"trimOutput\": ").Append(trimOutput ? "true" : "false").Append(",\n");
                json.Append("  \"expectedReturnCode\": ").Append(expectedReturnCode?.ToString() ?? "null").Append("\n}\n");
                File.WriteAllText(Path.Combine(dir, "case.json"), json.ToString());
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
            try { File.WriteAllText(Path.Combine(dir, "observed.json"), $"{{\"exitCode\": {exitCode}, \"output\": {Str(output)}, \"errorOutput\": {Str(errorOutput)}}}\n"); } catch { }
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

        /// <summary>A JSON string literal.</summary>
        static string Str(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || (c >= 0xD800 && c <= 0xDFFF)) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
            var r = sb.ToString();
            return r.Length > 150 ? r.Substring(0, 150) : r;
        }
    }
}
