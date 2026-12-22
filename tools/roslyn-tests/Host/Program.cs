// The oracle's host for one Roslyn conformance case (tools/roslyn-tests.mjs): runs the case's emitted program under
// .NET as Roslyn's own CoreCLR test runner does (TestExecutionLoadContext): the main assembly and its non-framework
// dependencies loaded from their bytes into a load context of their own, the framework (System.*, Microsoft.*,
// mscorlib, System, netstandard) from the shared framework, then the entry point invoked. Unlike Roslyn's runner the
// program owns the process: an exception that escapes Main is unhandled, as .NET reports it, and the exit code is
// Main's return value (or Environment.ExitCode). Built for win-x86 by default: the target's pointers are 32-bit.
// Windows' fault dialogs are off (SetErrorMode) and the console's code pages are UTF-8.
//   host <case directory>/<main assembly> [arguments...]
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (OperatingSystem.IsWindows())
{
    NativeMethods.SetErrorMode(0x0001 | 0x0002 | 0x8000);
    NativeMethods.SetConsoleOutputCP(65001);
    NativeMethods.SetConsoleCP(65001);
}
var mainPath = Path.GetFullPath(args[0]);
var context = new CaseLoadContext(Path.GetDirectoryName(mainPath)!);
var main = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(mainPath)));
var entry = main.EntryPoint ?? throw new InvalidOperationException("the case has no entry point");
object?[] parameters = entry.GetParameters().Length == 0 ? [] : [args.Skip(1).ToArray()];
object? result;
try
{
    result = entry.Invoke(null, parameters);
}
catch (TargetInvocationException e) when (e.InnerException != null)
{
    ExceptionDispatchInfo.Capture(e.InnerException).Throw();
    throw;
}
Console.Out.Flush();
return result is int code ? code : Environment.ExitCode;

sealed class CaseLoadContext(string directory) : AssemblyLoadContext("case")
{
    protected override Assembly? Load(AssemblyName name)
    {
        var n = name.Name!;
        if (n.StartsWith("System.", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
            n.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) || n.Equals("System", StringComparison.OrdinalIgnoreCase) || n.Equals("netstandard", StringComparison.OrdinalIgnoreCase))
            return null;
        var file = Path.Combine(directory, n + ".dll");
        return File.Exists(file) ? LoadFromStream(new MemoryStream(File.ReadAllBytes(file))) : null;
    }
}

static partial class NativeMethods
{
    [LibraryImport("kernel32.dll")]
    internal static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll")]
    internal static partial int SetConsoleOutputCP(uint codePage);

    [LibraryImport("kernel32.dll")]
    internal static partial int SetConsoleCP(uint codePage);
}
