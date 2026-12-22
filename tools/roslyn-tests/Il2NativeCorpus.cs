// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
//
// Added to a pinned dotnet/roslyn checkout by il2native's tools/roslyn-tests.mjs (never shipped, never part of
// il2native's build). CompilationVerifier.EmitAndVerify calls Record for every CompileAndVerify that executes the
// program (an expected output or an expected return code): with IL2NATIVE_ROSLYN_CORPUS set, the case is written to
// <corpus>/cases/<hash of id>/: the emitted assembly, the non-framework assemblies Roslyn's own CoreCLR test runner
// loads beside it (TestExecutionLoadContext's filter: System.*, Microsoft.*, mscorlib, System and netstandard come
// from the shared framework), and case.json (id, expectation, and what the program did in Roslyn's own run).

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Test.Utilities;

namespace Roslyn.Test.Utilities
{
    internal static class Il2NativeCorpus
    {
        private static readonly string? s_root = Environment.GetEnvironmentVariable("IL2NATIVE_ROSLYN_CORPUS");
        private static readonly ConcurrentDictionary<string, int> s_counters = new ConcurrentDictionary<string, int>();

        internal static bool Enabled => s_root != null;

        private static bool IsFrameworkName(string name) =>
            name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "System", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase);

        internal static void Record(
            Compilation compilation,
            ModuleData mainModule,
            IEnumerable<ModuleData> modules,
            string? expectedOutput,
            bool trimOutput,
            int? expectedReturnCode,
            string[]? args,
            int? exitCode,
            string? output,
            string? errorOutput,
            Exception? exception)
        {
            if (s_root == null)
                return;
            try
            {
                RecordCore(compilation, mainModule, modules, expectedOutput, trimOutput, expectedReturnCode, args, exitCode, output, errorOutput, exception);
            }
            catch (Exception e)
            {
                try { File.AppendAllText(Path.Combine(s_root, "record-errors.txt"), e + Environment.NewLine); } catch { }
            }
        }

        private static void RecordCore(
            Compilation compilation,
            ModuleData mainModule,
            IEnumerable<ModuleData> modules,
            string? expectedOutput,
            bool trimOutput,
            int? expectedReturnCode,
            string[]? args,
            int? exitCode,
            string? output,
            string? errorOutput,
            Exception? exception)
        {
            var (testClass, testMethod) = FindTest();
            var assemblyName = Assembly.GetEntryAssembly()?.GetName().Name ?? "";
            var testAssembly = FindTestAssembly() ?? assemblyName;
            var key = testAssembly + ":" + testClass + "." + testMethod;
            var index = s_counters.AddOrUpdate(key, 0, (_, i) => i + 1);
            var id = key + "#" + index.ToString(CultureInfo.InvariantCulture);

            string hash;
            using (var sha = SHA256.Create())
                hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(id)).Take(8).Select(b => b.ToString("x2")));
            var dir = Path.Combine(s_root!, "cases", hash);
            Directory.CreateDirectory(dir);

            var files = new List<string>();
            var frameworkNamed = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string mainFile = "";
            foreach (var module in new[] { mainModule }.Concat(modules))
            {
                string simple = module.Kind == OutputKind.NetModule
                    ? module.FullName
                    : (AssemblyIdentity.TryParseDisplayName(module.FullName, out var identity) ? identity.Name : module.SimpleName);
                bool isMain = ReferenceEquals(module, mainModule);
                if (!isMain && module.Kind != OutputKind.NetModule && IsFrameworkName(simple))
                {
                    // (a test-emitted assembly with a framework name is loaded from the shared framework by Roslyn's runner too)
                    if (!module.IsCorLib) frameworkNamed.Add(module.FullName);
                    continue;
                }
                string fileName = module.Kind == OutputKind.NetModule ? simple : simple + (isMain ? module.Kind.GetDefaultExtension() : ".dll");
                if (!seen.Add(fileName))
                    continue;
                File.WriteAllBytes(Path.Combine(dir, fileName), module.Image.ToArray());
                if (isMain)
                {
                    mainFile = fileName;
                    if (!module.Pdb.IsDefaultOrEmpty)
                        File.WriteAllBytes(Path.Combine(dir, Path.ChangeExtension(fileName, ".pdb")), module.Pdb.ToArray());
                }
                else
                {
                    files.Add(fileName);
                }
            }

            bool passed = exception == null;
            if (passed && expectedReturnCode.HasValue && expectedReturnCode.Value != exitCode)
                passed = false;
            if (passed && expectedOutput != null)
            {
                var e = trimOutput ? expectedOutput.Trim() : expectedOutput;
                var o = trimOutput ? (output ?? "").Trim() : (output ?? "");
                passed = e == o && string.IsNullOrEmpty(errorOutput);
            }

            var corlib = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly.Identity;
            var refs = compilation.References
                .Select(r => compilation.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol a ? a.Identity.Name : null)
                .Where(n => n != null && IsFrameworkName(n!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var sb = new StringBuilder();
            sb.Append("{\n");
            Prop(sb, "id", id); sb.Append(",\n");
            Prop(sb, "testAssembly", testAssembly); sb.Append(",\n");
            Prop(sb, "testClass", testClass); sb.Append(",\n");
            Prop(sb, "testMethod", testMethod); sb.Append(",\n");
            sb.Append(" \"index\": ").Append(index.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            Prop(sb, "language", compilation.Language); sb.Append(",\n");
            Prop(sb, "outputKind", compilation.Options.OutputKind.ToString()); sb.Append(",\n");
            Prop(sb, "platform", compilation.Options.Platform.ToString()); sb.Append(",\n");
            sb.Append(" \"optimized\": ").Append(compilation.Options.OptimizationLevel == OptimizationLevel.Release ? "true" : "false").Append(",\n");
            Prop(sb, "main", mainFile); sb.Append(",\n");
            sb.Append(" \"dependencies\": [").Append(string.Join(", ", files.Select(Str))).Append("],\n");
            sb.Append(" \"frameworkNamedEmitted\": [").Append(string.Join(", ", frameworkNamed.Select(Str))).Append("],\n");
            Prop(sb, "corlib", corlib.Name + " " + corlib.Version); sb.Append(",\n");
            sb.Append(" \"frameworkReferences\": [").Append(string.Join(", ", refs.Select(n => Str(n!)))).Append("],\n");
            Prop(sb, "expectedOutput", expectedOutput); sb.Append(",\n");
            sb.Append(" \"trimOutput\": ").Append(trimOutput ? "true" : "false").Append(",\n");
            sb.Append(" \"expectedReturnCode\": ").Append(expectedReturnCode.HasValue ? expectedReturnCode.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",\n");
            sb.Append(" \"args\": ").Append(args == null ? "null" : "[" + string.Join(", ", args.Select(Str)) + "]").Append(",\n");
            Prop(sb, "culture", CultureInfo.CurrentCulture.Name); sb.Append(",\n");
            Prop(sb, "uiCulture", CultureInfo.CurrentUICulture.Name); sb.Append(",\n");
            sb.Append(" \"roslyn\": {");
            sb.Append("\"passed\": ").Append(passed ? "true" : "false");
            sb.Append(", \"exitCode\": ").Append(exitCode.HasValue ? exitCode.Value.ToString(CultureInfo.InvariantCulture) : "null");
            sb.Append(", \"output\": ").Append(Str(output));
            sb.Append(", \"errorOutput\": ").Append(Str(errorOutput));
            sb.Append(", \"exception\": ").Append(Str(exception?.ToString()));
            sb.Append("}\n}\n");
            File.WriteAllText(Path.Combine(dir, "case.json"), sb.ToString(), new UTF8Encoding(false));
        }

        // The test method: the first frame (from the top) of a method carrying an xunit Fact or Theory attribute (a
        // state machine's MoveNext stands for its async method).
        private static (string, string) FindTest()
        {
            var frames = new System.Diagnostics.StackTrace(false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>();
            (string, string)? fallback = null;
            foreach (var f in frames)
            {
                var m = f.GetMethod();
                if (m == null || m.DeclaringType == null) continue;
                var type = m.DeclaringType;
                var method = m;
                if (m.Name == "MoveNext" && type.Name.StartsWith("<", StringComparison.Ordinal) && type.DeclaringType != null)
                {
                    var name = type.Name.Substring(1, type.Name.IndexOf('>') - 1);
                    var outer = type.DeclaringType.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(x => x.Name == name);
                    if (outer != null) { method = outer; type = type.DeclaringType; }
                }
                if (IsTestMethod(method))
                    return (type.FullName ?? type.Name, method.Name);
                if (fallback == null && (type.Assembly.GetName().Name ?? "").EndsWith("UnitTests", StringComparison.Ordinal))
                    fallback = (type.FullName ?? type.Name, method.Name);
            }
            return fallback ?? ("unknown", "unknown");
        }

        private static bool IsTestMethod(MethodBase m)
        {
            foreach (var a in m.GetCustomAttributes(false))
                for (var t = a.GetType(); t != null; t = t.BaseType)
                    if (t.FullName == "Xunit.FactAttribute") return true;
            return false;
        }

        private static string? FindTestAssembly()
        {
            foreach (var f in new System.Diagnostics.StackTrace(false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>())
            {
                var n = f.GetMethod()?.DeclaringType?.Assembly.GetName().Name;
                if (n != null && n.EndsWith("UnitTests", StringComparison.Ordinal)) return n;
            }
            return null;
        }

        private static void Prop(StringBuilder sb, string name, string? value) => sb.Append(' ').Append(Str(name)).Append(": ").Append(Str(value));

        private static string Str(string? s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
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
            sb.Append('"');
            return sb.ToString();
        }
    }
}
