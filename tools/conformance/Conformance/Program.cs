// tools/conformance's extractor and runner generator (SPEC 16). tools/conformance/runtime-tests.mjs and
// roslyn-tests.mjs drive it; nothing here reads or writes the repository except its own sources.
//
//   conformance runtime-extract --checkout <dotnet/runtime> --xunitext <arcade's Microsoft.DotNet.XUnitExtensions dir> --work <dir>
//   conformance runtime-runners --work <dir> [--group-size n]
using Conformance;

string Opt(string name, string? dflt = null)
{
    var i = Array.IndexOf(args, name);
    if (i >= 0 && i + 1 < args.Length) return args[i + 1];
    return dflt ?? throw new ArgumentException($"missing {name}");
}

switch (args.FirstOrDefault())
{
    case "runtime-extract":
    {
        var work = Path.GetFullPath(Opt("--work"));
        var checkout = Path.GetFullPath(Opt("--checkout"));
        Shared.Write(checkout, Path.GetFullPath(Opt("--xunitext")), work);
        return RuntimeExtract.Run(checkout, work, args.Contains("--exclusions") ? Path.GetFullPath(Opt("--exclusions")) : null);
    }
    case "runtime-runners":
        return RuntimeRunners.Run(Path.GetFullPath(Opt("--work")), int.Parse(Opt("--group-size", "24")));
    case "roslyn-runners":
        return RoslynRunners.Run(Path.GetFullPath(Opt("--corpus")), Path.GetFullPath(Opt("--work")), int.Parse(Opt("--group-size", "40")));
    default:
        Console.Error.WriteLine("usage: conformance runtime-extract|runtime-runners ...");
        return 2;
}
