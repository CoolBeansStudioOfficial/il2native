using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Conformance;

/// <summary>
/// Just enough of MSBuild's evaluation to read dotnet/runtime's test projects without the repository's build (Arcade,
/// the built runtime, CMake): properties and items in document order, conditions, $(Property) expansion, the
/// Directory.Build.props chain and relative imports of .props files inside the test tree. Property functions other than
/// the few the test projects use expand to empty, which only matters for properties the harness does not read.
/// </summary>
sealed class MsbuildLite
{
    public readonly Dictionary<string, string> Props = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, List<Item>> Items = new(StringComparer.OrdinalIgnoreCase);
    readonly string _stopDir;   // imports are followed only below this directory (the test tree)
    readonly HashSet<string> _imported = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Item(string Include, Dictionary<string, string> Metadata);

    public MsbuildLite(string stopDir, IDictionary<string, string> globals)
    {
        _stopDir = Path.GetFullPath(stopDir);
        foreach (var (k, v) in globals) Props[k] = v;
    }

    /// <summary>Evaluates a project: the Directory.Build.props files from the test tree's root down to its directory, then the project.</summary>
    public void EvaluateProject(string projectPath)
    {
        projectPath = Path.GetFullPath(projectPath);
        var dir = Path.GetDirectoryName(projectPath)!;
        Props["MSBuildProjectName"] = Path.GetFileNameWithoutExtension(projectPath);
        Props["MSBuildProjectFile"] = Path.GetFileName(projectPath);
        Props["MSBuildProjectExtension"] = Path.GetExtension(projectPath);
        Props["MSBuildProjectDirectory"] = dir;
        Props["MSBuildProjectFullPath"] = projectPath;
        // the chain: the nearest Directory.Build.props imports the next one above it (GetPathOfFileAbove); evaluating the
        // files top-down below the tree's root has the same effect for the properties read here
        var chain = new List<string>();
        for (var d = dir; d != null && d.Length > _stopDir.Length; d = Path.GetDirectoryName(d))
        {
            var f = Path.Combine(d, "Directory.Build.props");
            if (File.Exists(f)) chain.Add(f);
        }
        chain.Reverse();
        Props["Language"] = projectPath.EndsWith(".ilproj", StringComparison.OrdinalIgnoreCase) ? "IL" : "C#";
        foreach (var f in chain) EvaluateFile(f, chainFile: true);
        EvaluateFile(projectPath, chainFile: false);
        // the Directory.Build.targets chain after the project: upstream puts some of its exclusions there
        for (var d = dir; d != null && d.Length > _stopDir.Length; d = Path.GetDirectoryName(d))
        {
            var t = Path.Combine(d, "Directory.Build.targets");
            if (File.Exists(t)) EvaluateFile(t, chainFile: true);
        }
    }

    void EvaluateFile(string path, bool chainFile)
    {
        if (!_imported.Add(path)) return;
        XDocument doc;
        try { doc = XDocument.Load(path); } catch { return; }
        var saveThisDir = Props.GetValueOrDefault("MSBuildThisFileDirectory");
        var saveThisName = Props.GetValueOrDefault("MSBuildThisFileName");
        var saveThisFile = Props.GetValueOrDefault("MSBuildThisFile");
        Props["MSBuildThisFileDirectory"] = Path.GetDirectoryName(path)! + Path.DirectorySeparatorChar;
        Props["MSBuildThisFileName"] = Path.GetFileNameWithoutExtension(path);
        Props["MSBuildThisFile"] = Path.GetFileName(path);
        foreach (var el in doc.Root!.Elements())
        {
            var name = el.Name.LocalName;
            if (!Cond(el)) continue;
            if (name == "PropertyGroup") foreach (var p in el.Elements()) { if (Cond(p)) Props[p.Name.LocalName] = Expand(p.Value.Trim()); }
            else if (name == "ItemGroup") foreach (var i in el.Elements()) { if (Cond(i)) ItemOp(i); }
            else if (name == "Import")
            {
                var proj = (string?)el.Attribute("Project") ?? "";
                // (the chain's own GetPathOfFileAbove imports are followed by EvaluateProject)
                if (proj.Contains("GetPathOfFileAbove")) continue;
                var target = Expand(proj);
                if (target.Length == 0) continue;
                if (!Path.IsPathRooted(target)) target = Path.Combine(Path.GetDirectoryName(path)!, target);
                target = Path.GetFullPath(target.Replace('\\', Path.DirectorySeparatorChar));
                if (target.StartsWith(_stopDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(target)
                    && (target.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".projitems", StringComparison.OrdinalIgnoreCase)))
                    EvaluateFile(target, chainFile);
            }
        }
        Props["MSBuildThisFileDirectory"] = saveThisDir ?? "";
        Props["MSBuildThisFileName"] = saveThisName ?? "";
        Props["MSBuildThisFile"] = saveThisFile ?? "";
    }

    void ItemOp(XElement i)
    {
        var type = i.Name.LocalName;
        var list = Items.TryGetValue(type, out var l) ? l : Items[type] = new List<Item>();
        var baseDir = Props["MSBuildThisFileDirectory"];
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in i.Attributes()) if (a.Name.LocalName is not ("Include" or "Remove" or "Update" or "Condition" or "Exclude")) meta[a.Name.LocalName] = Expand(a.Value);
        foreach (var m in i.Elements()) if (Cond(m)) meta[m.Name.LocalName] = Expand(m.Value.Trim());
        var include = (string?)i.Attribute("Include");
        var remove = (string?)i.Attribute("Remove");
        if (include != null)
        {
            var excl = new HashSet<string>(Split(Expand((string?)i.Attribute("Exclude") ?? "")).SelectMany(x => Glob(baseDir, x)), StringComparer.OrdinalIgnoreCase);
            foreach (var part in Split(Expand(include)))
                foreach (var f in Glob(baseDir, part))
                    if (!excl.Contains(f)) list.Add(new Item(f, meta));
        }
        else if (remove != null)
        {
            var gone = new HashSet<string>(Split(Expand(remove)).SelectMany(x => Glob(baseDir, x)), StringComparer.OrdinalIgnoreCase);
            list.RemoveAll(x => gone.Contains(x.Include));
        }
    }

    static IEnumerable<string> Split(string s) => s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>An item spec as full paths: a plain path (whether or not it exists), or a wildcard pattern matched on disk.</summary>
    static IEnumerable<string> Glob(string baseDir, string spec)
    {
        spec = spec.Replace('\\', '/');
        if (spec.StartsWith("@(") || spec.StartsWith("%(")) yield break;
        var full = Path.IsPathRooted(spec) ? spec : Path.Combine(baseDir, spec);
        if (!spec.Contains('*') && !spec.Contains('?')) { yield return Path.GetFullPath(full); yield break; }
        // the fixed directory part, then a regex over the rest
        var parts = full.Replace('\\', '/').Split('/');
        int k = 0;
        while (k < parts.Length && !parts[k].Contains('*') && !parts[k].Contains('?')) k++;
        var root = string.Join('/', parts.Take(k));
        if (root.Length == 0) root = "/";
        if (!Directory.Exists(root)) yield break;
        var rx = new Regex("^" + string.Join("/", parts.Skip(k).Select(p => p == "**" ? "\u0001" : Regex.Escape(p).Replace("\\*", "[^/]*").Replace("\\?", "[^/]")))
            .Replace("\u0001/", "(?:.*/)?").Replace("\u0001", ".*") + "$", RegexOptions.IgnoreCase);
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
            if (rx.IsMatch(rel)) yield return Path.GetFullPath(f);
        }
    }

    public string Prop(string name) => Props.TryGetValue(name, out var v) ? v : "";

    // ---- expansion ----

    public string Expand(string s)
    {
        if (!s.Contains("$(")) return s;
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '$' && i + 1 < s.Length && s[i + 1] == '(')
            {
                int depth = 0, j = i + 1;
                for (; j < s.Length; j++) { if (s[j] == '(') depth++; else if (s[j] == ')' && --depth == 0) break; }
                var inner = s.Substring(i + 2, Math.Max(0, j - i - 2));
                sb.Append(EvalProperty(inner));
                i = j;
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    string EvalProperty(string inner)
    {
        inner = inner.Trim();
        // $(Name), $(Name.ToLower()), $(Name.Replace('a','b')) and the like: the name, then ignore member calls but a few
        var m = Regex.Match(inner, @"^([A-Za-z_][A-Za-z0-9_\-]*)(.*)$", RegexOptions.Singleline);
        if (m.Success && !inner.StartsWith("["))
        {
            var v = Prop(m.Groups[1].Value);
            var rest = m.Groups[2].Value;
            if (rest.Length == 0) return v;
            var rep = Regex.Match(rest, @"^\.Replace\('([^']*)',\s*'([^']*)'\)$");
            if (rep.Success) return v.Replace(rep.Groups[1].Value, rep.Groups[2].Value);
            if (rest == ".ToLower()" || rest == ".ToLowerInvariant()") return v.ToLowerInvariant();
            if (rest == ".ToUpper()" || rest == ".ToUpperInvariant()") return v.ToUpperInvariant();
            return v;
        }
        // property functions: [MSBuild]::NormalizeDirectory/NormalizePath/Combine and [System.IO.Path]::Combine, the rest empty
        var f = Regex.Match(inner, @"^\[(MSBuild|System\.IO\.Path)\]::(\w+)\((.*)\)$", RegexOptions.Singleline);
        if (f.Success)
        {
            var args = SplitArgs(f.Groups[3].Value).Select(a => Expand(a.Trim().Trim('\'', '"'))).ToArray();
            switch (f.Groups[2].Value)
            {
                case "NormalizeDirectory": return Path.GetFullPath(Path.Combine(args.Select(a => a.Replace('\\', '/')).ToArray())).TrimEnd('/') + "/";
                case "NormalizePath": case "Combine": return Path.GetFullPath(Path.Combine(args.Select(a => a.Replace('\\', '/')).ToArray()));
                case "IsOSPlatform": return args.Length > 0 && args[0].Equals("linux", StringComparison.OrdinalIgnoreCase) ? "true" : "false";
            }
        }
        return "";
    }

    static List<string> SplitArgs(string s)
    {
        var r = new List<string>(); int depth = 0; var cur = new StringBuilder(); bool q = false;
        foreach (var c in s)
        {
            if (c == '\'') q = !q;
            if (!q && c == '(') depth++;
            if (!q && c == ')') depth--;
            if (!q && depth == 0 && c == ',') { r.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(c);
        }
        if (cur.Length > 0) r.Add(cur.ToString());
        return r;
    }

    // ---- conditions ----

    bool Cond(XElement e)
    {
        var c = (string?)e.Attribute("Condition");
        if (string.IsNullOrWhiteSpace(c)) return true;
        try { return new CondParser(this, c).Parse(); } catch { return false; }
    }

    public bool EvalCondition(string c) { try { return new CondParser(this, c).Parse(); } catch { return false; } }

    sealed class CondParser
    {
        readonly MsbuildLite _m; readonly List<string> _t; int _p;
        public CondParser(MsbuildLite m, string s) { _m = m; _t = Lex(s); }
        static List<string> Lex(string s)
        {
            var t = new List<string>();
            for (int i = 0; i < s.Length;)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '\'') { int j = s.IndexOf('\'', i + 1); if (j < 0) j = s.Length; t.Add(s.Substring(i, j - i + 1 > s.Length - i ? s.Length - i : j - i + 1)); i = j + 1; continue; }
                if (c == '(' || c == ')' || c == ',') { t.Add(c.ToString()); i++; continue; }
                if ((c == '=' || c == '!' || c == '<' || c == '>') && i + 1 < s.Length && s[i + 1] == '=') { t.Add(s.Substring(i, 2)); i += 2; continue; }
                if (c == '!' || c == '<' || c == '>') { t.Add(c.ToString()); i++; continue; }
                if (c == '$' && i + 1 < s.Length && s[i + 1] == '(')
                {
                    int depth = 0, j = i + 1;
                    for (; j < s.Length; j++) { if (s[j] == '(') depth++; else if (s[j] == ')' && --depth == 0) break; }
                    t.Add(s.Substring(i, Math.Min(j + 1, s.Length) - i)); i = j + 1; continue;
                }
                int k = i;
                while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] == '_' || s[k] == '.' || s[k] == '-')) k++;
                if (k == i) k++;
                t.Add(s.Substring(i, k - i)); i = k;
            }
            return t;
        }
        string Peek => _p < _t.Count ? _t[_p] : "";
        string Next() => _t[_p++];
        public bool Parse() { var v = Or(); return v; }
        bool Or() { var v = And(); while (Peek.Equals("or", StringComparison.OrdinalIgnoreCase)) { Next(); var r = And(); v = v || r; } return v; }
        bool And() { var v = Not(); while (Peek.Equals("and", StringComparison.OrdinalIgnoreCase)) { Next(); var r = Not(); v = v && r; } return v; }
        bool Not() { if (Peek == "!") { Next(); return !Not(); } return Cmp(); }
        bool Cmp()
        {
            if (Peek == "(") { Next(); var v = Or(); if (Peek == ")") Next(); return v; }
            var a = Value();
            var op = Peek;
            if (op is "==" or "!=" or "<" or ">" or "<=" or ">=")
            {
                Next(); var b = Value();
                if (op == "==") return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
                if (op == "!=") return !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
                if (double.TryParse(a, out var x) && double.TryParse(b, out var y))
                    return op switch { "<" => x < y, ">" => x > y, "<=" => x <= y, _ => x >= y };
                if (Version.TryParse(a, out var va) && Version.TryParse(b, out var vb))
                    return op switch { "<" => va < vb, ">" => va > vb, "<=" => va <= vb, _ => va >= vb };
                return false;
            }
            return a.Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        string Value()
        {
            var t = Next();
            if (t.StartsWith("'")) return _m.Expand(t.Trim('\''));
            if (t.StartsWith("$(")) return _m.Expand(t);
            if (Peek == "(")
            {
                // Exists('...'), HasTrailingSlash('...')
                Next(); var args = new List<string>();
                while (Peek != ")" && _p < _t.Count) { var a = Next(); if (a != ",") args.Add(a.StartsWith("'") ? _m.Expand(a.Trim('\'')) : _m.Expand(a)); }
                if (Peek == ")") Next();
                var arg = args.FirstOrDefault() ?? "";
                if (t.Equals("Exists", StringComparison.OrdinalIgnoreCase))
                {
                    if (arg.Length == 0) return "false";
                    var p = Path.IsPathRooted(arg) ? arg : Path.Combine(_m.Prop("MSBuildProjectDirectory"), arg);
                    p = p.Replace('\\', '/');
                    return File.Exists(p) || Directory.Exists(p) ? "true" : "false";
                }
                if (t.Equals("HasTrailingSlash", StringComparison.OrdinalIgnoreCase)) return arg.EndsWith('/') || arg.EndsWith('\\') ? "true" : "false";
                return "false";
            }
            return t;
        }
    }
}
