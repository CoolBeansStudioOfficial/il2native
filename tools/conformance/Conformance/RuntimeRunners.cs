using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Conformance;

/// <summary>
/// After the case projects are built: each case's test methods, read from its assembly's metadata as xunit's attributes
/// mark them (Fact, Theory with InlineData, ConditionalFact, ConditionalTheory, on the method), and the runners that call
/// them. A runner is one console program (assembly Runner) for a group of cases: it calls each test in a fixed order,
/// printing a begin line, whatever the test prints, and an end line with what the test returned or threw; its first
/// argument is the index of the test to start at, so a run that a test ended early continues after it. Cases with their
/// own entry point (mode main) run as they are, with upstream's arguments, and need no runner.
///
/// Per test, upstream's attributes say whether .NET runs it on the browser: SkipOnPlatform naming Browser, or
/// PlatformSpecific not naming it, exclude the test (SPEC 16), recorded with the attribute's reason. ActiveIssue and the
/// runtime- or mode-specific skips (SkipOnMono, SkipOnCoreClr) do not: they name a runtime's bugs, not the platform.
/// </summary>
static class RuntimeRunners
{
    const int TestPlatformsBrowser = 512;  // Microsoft.DotNet.XUnitExtensions' TestPlatforms.Browser

    public sealed class Test
    {
        public string Id { get; set; } = "";          // <case id>::<Type>.<Method>[(<data index>)]
        public string Case { get; set; } = "";
        public string? Call { get; set; }             // the C# statement that runs it (null: it cannot be called from C#)
        public string? Condition { get; set; }        // ConditionalFact: a C# expression; false skips the test
        public string? Excluded { get; set; }
        public List<string> Notes { get; set; } = new();
    }

    public sealed class Group
    {
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";        // runner | main
        public List<string> Cases { get; set; } = new();
        public List<string> Tests { get; set; } = new();
        public string Arguments { get; set; } = "";
        public Dictionary<string, string> Environment { get; set; } = new();
        public string Dll { get; set; } = "";         // what runs under .NET and what il2native compiles
        public string? From { get; set; }             // a case taken out of a group to run alone: that group (its CI shard)
        [JsonIgnore] public bool Alone { get; set; }
    }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static int Run(string work, int groupSize)
    {
        // cases whose runner did not build in a group: each gets a runner of its own (isolate.json, written by the harness)
        var isolate = File.Exists(Path.Combine(work, "isolate.json"))
            ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path.Combine(work, "isolate.json")))!) : new HashSet<string>();
        var cases = JsonSerializer.Deserialize<List<RuntimeExtract.Case>>(File.ReadAllText(Path.Combine(work, "projects.json")), Json)!;
        var built = File.Exists(Path.Combine(work, "build.json"))
            ? JsonSerializer.Deserialize<Dictionary<string, BuildStatus>>(File.ReadAllText(Path.Combine(work, "build.json")), Json)! : new();
        var tests = new List<Test>();
        var groups = new List<Group>();
        var pending = new List<(RuntimeExtract.Case Case, List<Test> Tests)>();
        foreach (var c in cases)
        {
            if (c.Helper || c.Excluded != null || c.Mode == "") continue;
            if (!(built.TryGetValue(c.Id, out var b) && b.Ok)) continue;
            var dll = CaseDll(work, c);
            if (c.Mode == "main")
            {
                var t = new Test { Id = c.Id + "::Main", Case = c.Id, Call = "main" };
                tests.Add(t);
                groups.Add(new Group { Name = "m/" + c.Id, Kind = "main", Cases = { c.Id }, Tests = { t.Id }, Arguments = c.Arguments, Environment = c.Environment, Dll = dll });
                continue;
            }
            List<Test> found;
            try { found = Discover(c, dll); }
            catch (Exception e) { found = new() { new Test { Id = c.Id + "::?", Case = c.Id, Notes = { "metadata: " + e.Message } } }; }
            if (found.Count == 0) found.Add(new Test { Id = c.Id + "::?", Case = c.Id, Notes = { "no test methods in the assembly" } });
            tests.AddRange(found);
            pending.Add((c, found));
        }
        // the runner groups: consecutive cases (by id), up to groupSize cases, no two with the same assembly name,
        // a case that asks for process isolation (arguments, environment) alone
        Group? cur = null; var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int gi = 0;
        foreach (var (c, found) in pending)
        {
            var callable = found.Where(t => t.Call != null && t.Excluded == null).ToList();
            if (callable.Count == 0) continue;
            // (a case in isolate.json is placed as if it were not, then taken out below: the other groups keep their names
            // and contents, so their recorded oracle outputs and results still hold)
            bool alone = c.ProcessIsolation || c.Arguments.Length > 0 || c.Environment.Count > 0;
            if (cur == null || alone || cur.Cases.Count >= groupSize || names.Contains(c.AssemblyName) || cur.Environment.Count > 0 || cur.Arguments.Length > 0 || cur.Alone)
            {
                cur = new Group { Name = $"r/{gi++:D4}", Kind = "runner" };
                groups.Add(cur); names.Clear();
            }
            cur.Cases.Add(c.Id); names.Add(c.AssemblyName);
            cur.Tests.AddRange(callable.Select(t => t.Id));
            if (alone) { cur.Arguments = c.Arguments; cur.Environment = c.Environment; cur.Alone = true; }
        }
        var testsOf = pending.ToDictionary(p => p.Case.Id, p => p.Tests.Where(t => t.Call != null && t.Excluded == null).Select(t => t.Id).ToList());
        foreach (var g in groups.Where(g => g.Kind == "runner" && g.Cases.Count > 1 && g.Cases.Any(isolate.Contains)).ToList())
        {
            foreach (var id in g.Cases.Where(isolate.Contains).ToList())
            {
                g.Cases.Remove(id);
                g.Tests.RemoveAll(testsOf[id].Contains);
                var h = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(id)))[..10].ToLowerInvariant();
                groups.Add(new Group { Name = $"s/{h}", Kind = "runner", Cases = { id }, Tests = testsOf[id].ToList(), From = g.Name, Alone = true });
            }
        }
        var byId = tests.ToDictionary(t => t.Id);
        var caseById = cases.ToDictionary(c => c.Id);
        var traversal = new StringBuilder("<Project>\n  <ItemGroup>\n");
        foreach (var g in groups.Where(g => g.Kind == "runner"))
        {
            var dir = Path.Combine(work, "runners", g.Name[2..]);
            Directory.CreateDirectory(dir);
            Shared.WriteIfChanged(Path.Combine(dir, "Program.cs"), RunnerSource(g, byId));
            var refs = string.Join("\n", g.Cases.Select((id, k) => $"    <ProjectReference Include=\"{ProjPath(work, caseById[id])}\" Aliases=\"c{k}\" />"));
            Shared.WriteIfChanged(Path.Combine(dir, "Runner.csproj"), $"""
<Project Sdk="Microsoft.NET.Sdk">
  <!-- generated by il2native's tools/conformance: the runner of {g.Cases.Count} runtime-test cases -->
  <PropertyGroup><AssemblyName>Runner</AssemblyName><OutputType>Exe</OutputType><Optimize>true</Optimize></PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
    <ProjectReference Include="$(ConformanceShared)TestLibrary/TestLibrary.csproj" />
{refs}
  </ItemGroup>
</Project>

""");
            g.Dll = Path.Combine(dir, "bin", "Release", "Runner.dll");
            traversal.Append($"    <P Include=\"{Path.Combine(dir, "Runner.csproj")}\" />\n");
        }
        traversal.Append("  </ItemGroup>\n  <Target Name=\"Restore\"><MSBuild Projects=\"@(P)\" Targets=\"Restore\" BuildInParallel=\"true\" ContinueOnError=\"true\" /></Target>\n  <Target Name=\"Build\"><MSBuild Projects=\"@(P)\" Targets=\"Build\" BuildInParallel=\"true\" ContinueOnError=\"true\" /></Target>\n</Project>\n");
        File.WriteAllText(Path.Combine(work, "runners.proj"), traversal.ToString());
        File.WriteAllText(Path.Combine(work, "tests.json"), JsonSerializer.Serialize(tests, Json));
        File.WriteAllText(Path.Combine(work, "groups.json"), JsonSerializer.Serialize(groups, Json));
        Console.WriteLine($"runtime tests: {tests.Count} tests ({tests.Count(t => t.Excluded != null)} excluded by attributes, {tests.Count(t => t.Call == null && t.Excluded == null)} not callable), "
            + $"{groups.Count(g => g.Kind == "runner")} runners, {groups.Count(g => g.Kind == "main")} cases with their own Main");
        return 0;
    }

    public sealed record BuildStatus(bool Ok, string? Reason);

    public static string ProjPath(string work, RuntimeExtract.Case c) => Path.Combine(work, "proj", c.Id, c.AssemblyName + (c.Kind == "il" ? ".ilproj" : ".csproj"));
    public static string CaseDll(string work, RuntimeExtract.Case c) => Path.Combine(work, "proj", c.Id, "bin", "Release", c.AssemblyName + ".dll");

    // ---- discovery ----

    static List<Test> Discover(RuntimeExtract.Case c, string dll)
    {
        using var pe = new PEReader(File.OpenRead(dll));
        var md = pe.GetMetadataReader();
        var result = new List<Test>();
        var provider = new TypeNameProvider();
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            var typeAttrs = Attributes(md, td.GetCustomAttributes());
            foreach (var mh in td.GetMethods())
            {
                var mdef = md.GetMethodDefinition(mh);
                var attrs = Attributes(md, mdef.GetCustomAttributes());
                var kind = attrs.FirstOrDefault(a => a.Name is "FactAttribute" or "TheoryAttribute" or "ConditionalFactAttribute" or "ConditionalTheoryAttribute");
                if (kind == null) continue;
                var typeName = CSharpTypeName(md, th, out var typeProblem);
                var methodName = md.GetString(mdef.Name);
                var baseId = $"{c.Id}::{DisplayType(md, th)}.{methodName}";
                var sig = mdef.DecodeSignature(provider, null);
                var isStatic = (mdef.Attributes & System.Reflection.MethodAttributes.Static) != 0;
                var problems = new List<string>();
                if (typeProblem != null) problems.Add(typeProblem);
                if (!IsIdentifier(methodName)) problems.Add($"method name {methodName} is not a C# identifier");
                if (mdef.GetGenericParameters().Count > 0) problems.Add("generic test method");
                var access = mdef.Attributes & System.Reflection.MethodAttributes.MemberAccessMask;
                bool reachable = c.Kind == "cs" ? access is System.Reflection.MethodAttributes.Public or System.Reflection.MethodAttributes.Assembly or System.Reflection.MethodAttributes.FamORAssem
                                                : access == System.Reflection.MethodAttributes.Public;
                if (!reachable) problems.Add($"method is {access}");
                if (!TypeReachable(md, th, c.Kind == "cs")) problems.Add("declaring type is not accessible from another assembly");
                if (!isStatic && (td.Attributes & System.Reflection.TypeAttributes.Abstract) != 0) problems.Add("instance test on an abstract type");
                var excluded = PlatformExclusion(attrs) ?? PlatformExclusion(typeAttrs);
                string? condition = null;
                if (kind.Name.StartsWith("Conditional"))
                {
                    condition = ConditionExpr(md, kind, out var cp);
                    if (condition != null) condition = CaseTypesAliased(md, condition);
                    if (cp != null) problems.Add(cp);
                }
                var datas = kind.Name.Contains("Theory") ? attrs.Where(a => a.Name == "InlineDataAttribute").ToList() : new List<Attr> { null! };
                if (kind.Name.Contains("Theory") && attrs.Any(a => a.Name is "MemberDataAttribute" or "ClassDataAttribute")) problems.Add("MemberData/ClassData theory");
                if (kind.Name.Contains("Theory") && datas.Count == 0 && problems.Count == 0) problems.Add("theory without InlineData");
                int k = 0;
                foreach (var data in datas)
                {
                    var t = new Test { Id = data == null ? baseId : $"{baseId}({k})", Case = c.Id, Excluded = excluded, Condition = condition };
                    string args = "";
                    if (data != null)
                    {
                        // (an argument of a type the case defines, an enum's cast or a typeof, names it through the case's alias)
                        args = CaseTypesAliased(md, InlineArgs(data, sig.ParameterTypes, out var ap));
                        if (ap != null) t.Notes.Add(ap);
                    }
                    else if (sig.ParameterTypes.Length > 0) t.Notes.Add("fact with parameters");
                    t.Notes.AddRange(problems);
                    if (t.Notes.Count == 0)
                    {
                        var target = isStatic ? $"{typeName}.@{methodName}({args})" : $"new {typeName}().@{methodName}({args})";
                        t.Call = sig.ReturnType switch
                        {
                            "void" => $"{target}; return \"ok\";",
                            "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask" => $"{target}.GetAwaiter().GetResult(); return \"ok\";",
                            var r when r.StartsWith("System.Threading.Tasks.Task<") || r.StartsWith("System.Threading.Tasks.ValueTask<") => $"return \"return \" + Show({target}.GetAwaiter().GetResult());",
                            _ => $"return \"return \" + Show({target});",
                        };
                        if (!isStatic) t.Call = $"{{ var __o = new {typeName}(); try {{ {t.Call.Replace($"new {typeName}()", "__o")} }} finally {{ (__o as System.IDisposable)?.Dispose(); }} }}";
                    }
                    result.Add(t); k++;
                }
            }
        }
        return result;
    }

    sealed record Attr(string Namespace, string Name, CustomAttribute Raw, MetadataReader Md);

    static List<Attr> Attributes(MetadataReader md, CustomAttributeHandleCollection handles)
    {
        var r = new List<Attr>();
        foreach (var h in handles)
        {
            var ca = md.GetCustomAttribute(h);
            string ns = "", name = "";
            if (ca.Constructor.Kind == HandleKind.MemberReference)
            {
                var mr = md.GetMemberReference((MemberReferenceHandle)ca.Constructor);
                if (mr.Parent.Kind == HandleKind.TypeReference) { var tr = md.GetTypeReference((TypeReferenceHandle)mr.Parent); ns = md.GetString(tr.Namespace); name = md.GetString(tr.Name); }
            }
            else if (ca.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var td = md.GetTypeDefinition(md.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType());
                ns = md.GetString(td.Namespace); name = md.GetString(td.Name);
            }
            r.Add(new Attr(ns, name, ca, md));
        }
        return r;
    }

    static CustomAttributeValue<string> Decode(Attr a) => a.Raw.DecodeValue(new AttrTypeProvider());

    /// <summary>SkipOnPlatform(platforms, reason) naming Browser, or PlatformSpecific(platforms) not naming it.</summary>
    static string? PlatformExclusion(List<Attr> attrs)
    {
        foreach (var a in attrs)
        {
            if (a.Name is not ("SkipOnPlatformAttribute" or "PlatformSpecificAttribute")) continue;
            CustomAttributeValue<string> v;
            try { v = Decode(a); } catch { continue; }
            if (v.FixedArguments.Length == 0 || v.FixedArguments[0].Value is not int platforms) continue;
            var reason = v.FixedArguments.Length > 1 ? v.FixedArguments[1].Value as string : null;
            if (a.Name == "SkipOnPlatformAttribute" && (platforms & TestPlatformsBrowser) != 0)
                return $"upstream skips it on the browser: [SkipOnPlatform({platforms:X})] {reason}".TrimEnd();
            if (a.Name == "PlatformSpecificAttribute" && (platforms & TestPlatformsBrowser) == 0)
                return $"upstream runs it only on other platforms: [PlatformSpecific(0x{platforms:X})]";
        }
        return null;
    }

    /// <summary>ConditionalFact(typeof(T), "A", "B"): T.A &amp;&amp; T.B (static bool properties, fields or methods).</summary>
    static string? ConditionExpr(MetadataReader md, Attr a, out string? problem)
    {
        problem = null;
        CustomAttributeValue<string> v;
        try { v = Decode(a); } catch (Exception e) { problem = "ConditionalFact arguments: " + e.Message; return null; }
        string? type = null; var members = new List<string>();
        foreach (var f in v.FixedArguments)
        {
            if (f.Type == "System.Type") type = f.Value as string;
            else if (f.Value is string s) members.Add(s);
            else if (f.Value is ImmutableArray<CustomAttributeTypedArgument<string>> arr) members.AddRange(arr.Select(x => x.Value as string).Where(x => x != null)!);
        }
        if (type == null) { problem = "ConditionalFact without a type"; return null; }
        // (the member's kind is not in the attribute: a property or field is read, a method called; ConditionHelper decides at compile time)
        return string.Join(" && ", members.Select(m => $"Cond(global::{type.Replace('+', '.')}.{m})"));
    }

    /// <summary>global::T in a condition or an argument becomes the case's alias when the case assembly defines T.</summary>
    static string CaseTypesAliased(MetadataReader md, string expr)
    {
        var defined = new HashSet<string>(md.TypeDefinitions.Select(h => { var t = md.GetTypeDefinition(h); var ns = md.GetString(t.Namespace); var n = md.GetString(t.Name); return ns.Length > 0 ? ns + "." + n : n; }));
        return System.Text.RegularExpressions.Regex.Replace(expr, @"global::([A-Za-z_][\w.]*)", m =>
        {
            var name = m.Groups[1].Value;
            // (the type's name may be followed by nested names and a member: the longest defined prefix decides)
            for (var t = name; t.Length > 0; t = t.Contains('.') ? t[..t.LastIndexOf('.')] : "")
                if (defined.Contains(t)) return $"{Alias}::{name}";
            return m.Value;
        });
    }

    static string InlineArgs(Attr data, ImmutableArray<string> parameterTypes, out string? problem)
    {
        problem = null;
        CustomAttributeValue<string> v;
        try { v = Decode(data); } catch (Exception e) { problem = "InlineData: " + e.Message; return ""; }
        var values = new List<CustomAttributeTypedArgument<string>>();
        foreach (var f in v.FixedArguments)
            if (f.Value is ImmutableArray<CustomAttributeTypedArgument<string>> arr) values.AddRange(arr); else values.Add(f);
        if (values.Count != parameterTypes.Length) { problem = $"InlineData has {values.Count} values for {parameterTypes.Length} parameters"; return ""; }
        return string.Join(", ", values.Select((x, i) => $"({parameterTypes[i]})({Literal(x)})"));
    }

    static string Literal(CustomAttributeTypedArgument<string> a)
    {
        var v = a.Value;
        if (v is CustomAttributeTypedArgument<string> boxed) return Literal(boxed);
        return v switch
        {
            null => "null",
            string s => SymbolDisplayString(s),
            bool b => b ? "true" : "false",
            char ch => $"(char){(int)ch}",
            float f => float.IsNaN(f) ? "float.NaN" : float.IsPositiveInfinity(f) ? "float.PositiveInfinity" : float.IsNegativeInfinity(f) ? "float.NegativeInfinity" : $"global::System.BitConverter.Int32BitsToSingle({BitConverter.SingleToInt32Bits(f)})",
            double d => double.IsNaN(d) ? "double.NaN" : double.IsPositiveInfinity(d) ? "double.PositiveInfinity" : double.IsNegativeInfinity(d) ? "double.NegativeInfinity" : $"global::System.BitConverter.Int64BitsToDouble({BitConverter.DoubleToInt64Bits(d)}L)",
            long l => $"{l}L", ulong ul => $"{ul}UL", int i => $"{i}", uint ui => $"{ui}U",
            short sh => $"(short){sh}", ushort us => $"(ushort){us}", byte by => $"(byte){by}", sbyte sb => $"(sbyte){sb}",
            ImmutableArray<CustomAttributeTypedArgument<string>> arr => $"new {a.Type.TrimEnd('[', ']')}[] {{ {string.Join(", ", arr.Select(Literal))} }}",
            _ when a.Type == "System.Type" => $"typeof(global::{v})",
            _ => $"({a.Type}){v}",
        };
    }

    static string SymbolDisplayString(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in s) sb.Append(ch switch { '"' => "\\\"", '\\' => "\\\\", _ when ch < 32 || ch > 126 => $"\\u{(int)ch:X4}", _ => ch.ToString() });
        return sb.Append('"').ToString();
    }

    static bool TypeReachable(MetadataReader md, TypeDefinitionHandle th, bool internalsVisible)
    {
        for (var h = th; !h.IsNil;)
        {
            var td = md.GetTypeDefinition(h);
            var vis = td.Attributes & System.Reflection.TypeAttributes.VisibilityMask;
            bool ok = vis switch
            {
                System.Reflection.TypeAttributes.Public or System.Reflection.TypeAttributes.NestedPublic => true,
                System.Reflection.TypeAttributes.NotPublic or System.Reflection.TypeAttributes.NestedAssembly or System.Reflection.TypeAttributes.NestedFamORAssem => internalsVisible,
                _ => false,
            };
            if (!ok) return false;
            h = td.GetDeclaringType();
        }
        return true;
    }

    static string CSharpTypeName(MetadataReader md, TypeDefinitionHandle th, out string? problem)
    {
        problem = null;
        var parts = new List<string>();
        string ns = "";
        for (var h = th; !h.IsNil;)
        {
            var td = md.GetTypeDefinition(h);
            var name = md.GetString(td.Name);
            if (name.Contains('`') || td.GetGenericParameters().Count > 0) problem = "test in a generic type";
            if (!IsIdentifier(name)) problem ??= $"type name {name} is not a C# identifier";
            parts.Insert(0, "@" + name);
            ns = md.GetString(td.Namespace);
            h = td.GetDeclaringType();
        }
        if (ns.Split('.').Any(p => !IsIdentifier(p)) && ns.Length > 0) problem ??= $"namespace {ns} is not a C# name";
        return Alias + "::" + (ns.Length > 0 ? string.Join(".", ns.Split('.').Select(p => "@" + p)) + "." : "") + string.Join(".", parts);
    }

    static string DisplayType(MetadataReader md, TypeDefinitionHandle th)
    {
        var td = md.GetTypeDefinition(th);
        var name = md.GetString(td.Name);
        var decl = td.GetDeclaringType();
        if (!decl.IsNil) return DisplayType(md, decl) + "+" + name;
        var ns = md.GetString(td.Namespace);
        return ns.Length > 0 ? ns + "." + name : name;
    }

    /// <summary>The case assembly's extern alias in the runner's source (each case is referenced under its own alias:
    /// cases of one group define the same type names); replaced per group.</summary>
    const string Alias = "__CASE__";

    static bool IsIdentifier(string s) => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(ch => char.IsLetterOrDigit(ch) || ch == '_');

    // ---- the runner's source ----

    static string RunnerSource(Group g, Dictionary<string, Test> tests)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// generated by il2native's tools/conformance: runs dotnet/runtime test methods in a fixed order (argument: the index to start at)");
        for (int k = 0; k < g.Cases.Count; k++) sb.AppendLine($"extern alias c{k};");
        sb.AppendLine("#pragma warning disable CS0618, CS0612, CS8981, CS0162");
        var aliasOf = g.Cases.Select((id, k) => (id, k)).ToDictionary(x => x.id, x => "c" + x.k);
        sb.AppendLine("static class ConformanceRunner");
        sb.AppendLine("{");
        sb.AppendLine("    static int Main(string[] args)");
        sb.AppendLine("    {");
        sb.AppendLine("        int start = args.Length > 0 ? int.Parse(args[0]) : 0;");
        sb.AppendLine($"        for (int i = start; i < {g.Tests.Count}; i++) One(i);");
        sb.AppendLine("        System.Console.Out.Flush();");
        sb.AppendLine("        return 0;");
        sb.AppendLine("    }");
        sb.AppendLine("    static void One(int i)");
        sb.AppendLine("    {");
        sb.AppendLine("        System.Console.Out.Flush();");
        sb.AppendLine("        System.Console.WriteLine(\"##[\" + i + \"] begin\");");
        sb.AppendLine("        string r;");
        sb.AppendLine("        try { r = Call(i); }");
        sb.AppendLine("        catch (System.Exception e) { r = \"throw \" + e.GetType().FullName + \": \" + e.Message; }");
        sb.AppendLine("        System.Console.Out.Flush();");
        sb.AppendLine("        System.Console.WriteLine();");
        sb.AppendLine("        System.Console.WriteLine(\"##[\" + i + \"] end \" + r);");
        sb.AppendLine("    }");
        sb.AppendLine("    static string Show(object o) => o is null ? \"null\" : o is System.IFormattable f ? f.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : o.ToString();");
        sb.AppendLine("    static bool Cond(bool b) => b;");
        sb.AppendLine("    static bool Cond(System.Func<bool> f) => f();");
        sb.AppendLine("    static string Call(int i)");
        sb.AppendLine("    {");
        sb.AppendLine("        switch (i)");
        sb.AppendLine("        {");
        for (int i = 0; i < g.Tests.Count; i++)
        {
            var t = tests[g.Tests[i]];
            sb.AppendLine($"            case {i}: // {t.Id.Replace("\n", " ")}");
            var a = aliasOf[t.Case];
            if (t.Condition != null) sb.AppendLine($"                if (!({t.Condition.Replace(Alias + "::", a + "::")})) return \"skipped: condition false\";");
            sb.AppendLine($"                {{ {t.Call!.Replace(Alias + "::", a + "::")} }}");
        }
        sb.AppendLine("            default: return \"no such test\";");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ---- signature and attribute decoding to C# type names ----

    sealed class TypeNameProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode t) => t switch
        {
            PrimitiveTypeCode.Void => "void", PrimitiveTypeCode.Boolean => "bool", PrimitiveTypeCode.Char => "char",
            PrimitiveTypeCode.SByte => "sbyte", PrimitiveTypeCode.Byte => "byte", PrimitiveTypeCode.Int16 => "short", PrimitiveTypeCode.UInt16 => "ushort",
            PrimitiveTypeCode.Int32 => "int", PrimitiveTypeCode.UInt32 => "uint", PrimitiveTypeCode.Int64 => "long", PrimitiveTypeCode.UInt64 => "ulong",
            PrimitiveTypeCode.Single => "float", PrimitiveTypeCode.Double => "double", PrimitiveTypeCode.String => "string", PrimitiveTypeCode.Object => "object",
            PrimitiveTypeCode.IntPtr => "nint", PrimitiveTypeCode.UIntPtr => "nuint", PrimitiveTypeCode.TypedReference => "System.TypedReference", _ => t.ToString(),
        };
        public string GetTypeFromDefinition(MetadataReader md, TypeDefinitionHandle h, byte k) { var td = md.GetTypeDefinition(h); var ns = md.GetString(td.Namespace); var n = md.GetString(td.Name); var d = td.GetDeclaringType(); return d.IsNil ? (ns.Length > 0 ? $"global::{ns}.{n}" : $"global::{n}") : GetTypeFromDefinition(md, d, k) + "." + n; }
        public string GetTypeFromReference(MetadataReader md, TypeReferenceHandle h, byte k) { var tr = md.GetTypeReference(h); var ns = md.GetString(tr.Namespace); var n = md.GetString(tr.Name); if (tr.ResolutionScope.Kind == HandleKind.TypeReference) return GetTypeFromReference(md, (TypeReferenceHandle)tr.ResolutionScope, k) + "." + n; var full = ns.Length > 0 ? $"{ns}.{n}" : n; return full.StartsWith("System.Threading.Tasks.") ? full : "global::" + full; }
        public string GetTypeFromSpecification(MetadataReader md, object? c, TypeSpecificationHandle h, byte k) => md.GetTypeSpecification(h).DecodeSignature(this, c);
        public string GetSZArrayType(string e) => e + "[]";
        public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
        public string GetByReferenceType(string e) => "ref " + e;
        public string GetPointerType(string e) => e + "*";
        public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g[..(g.IndexOf('`') is var i and >= 0 ? i : g.Length)] + "<" + string.Join(", ", a) + ">";
        public string GetGenericTypeParameter(object? c, int i) => "T" + i;
        public string GetGenericMethodParameter(object? c, int i) => "M" + i;
        public string GetFunctionPointerType(MethodSignature<string> s) => "delegate*<...>";
        public string GetModifiedType(string m, string u, bool r) => u;
        public string GetPinnedType(string e) => e;
    }

    sealed class AttrTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode t) => new TypeNameProvider().GetPrimitiveType(t);
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string e) => e + "[]";
        public string GetTypeFromDefinition(MetadataReader md, TypeDefinitionHandle h, byte k) => new TypeNameProvider().GetTypeFromDefinition(md, h, k).Replace("global::", "");
        public string GetTypeFromReference(MetadataReader md, TypeReferenceHandle h, byte k) => new TypeNameProvider().GetTypeFromReference(md, h, k).Replace("global::", "");
        public string GetTypeFromSerializedName(string n) => n.Split(',')[0];
        public PrimitiveTypeCode GetUnderlyingEnumType(string t) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string t) => t == "System.Type";
    }
}
