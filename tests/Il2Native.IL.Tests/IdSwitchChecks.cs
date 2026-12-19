using System.Diagnostics;
using Il2Native.IL.Lower;

namespace Il2Native.IL.Tests;

/// <summary>Lower/IdSwitch.cs: a switch on a type id means what the chain of tests means, case by case in order.
/// Overlapping cases (an id listed by two) take the first, as the chain's first match does; an id no case lists, below,
/// inside or above the table, falls through past the switch. The module is run in node and every id from 0 to 3,010 is
/// compared with the chain's answer computed here. A second switch, too short for a table, must stay the chain.</summary>
static class IdSwitchChecks
{
    public static void Run(Checks c)
    {
        c.Section("id switch: a br_table on the type id, the chain's meaning");
        int[][] longCases = [[3, 4, 5], [5, 6, 7, 8, 9, 10, 11, 12], [14, 16, 18, 20], [2], [22, 4], [24, 14], [30, 31]];
        int[][] shortCases = [[3, 4], [4, 9]];
        // (sparse: 300 single ids ten apart, span 2,991 > 8 x 300 ranges, but 256 ranges or more: the table; the last two
        // cases list an earlier case's id again, which stays the earlier case's)
        int[][] sparseCases = [.. Enumerable.Range(0, 300).Select(k => new[] { 10 * k + 1 }), [11], [21, 2]];
        // (the rule's choice, and each form forced: every one must give the chain's answers)
        (string Name, int[][] Cases, bool? Force)[] sw = [("long", longCases, null), ("short", shortCases, null),
            ("long_chain", longCases, false), ("long_table", longCases, true), ("short_table", shortCases, true),
            ("sparse", sparseCases, null), ("sparse_chain", sparseCases, false)];
        var bytes = Il2Native.Wasm.WasmBackEnd.Compile(IlCompiler.IdSwitchProbe(sw, out var tables).ForEncoding(), new Il2Native.Wasm.WasmOptions { Optimize = false }).Bytes;
        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_ID_SWITCH") != "1" && Environment.GetEnvironmentVariable("IL2NATIVE_ID_SWITCH_ALWAYS") != "1")
        {
            c.True("by the rule, a long chain becomes a br_table", tables[0]);
            c.True("by the rule, a short one stays the chain", !tables[1]);
            c.True("by the rule, a sparse one of 256 ranges or more becomes a br_table", tables[5]);
        }
        c.True("forced, the chains are chains and the tables are tables", !tables[2] && tables[3] && tables[4] && !tables[6]);
        // (the back end's largest branch table bounds it: the WASM target's is V8's 65,520; a back end of 2,000 keeps the sparse
        // switch, span 2,991, a chain even when forced)
        c.True("the WASM back end's largest branch table is V8's (65,520)", TestConfiguration.BuildTarget().MaxBranchTableTargets == 65520);
        IlCompiler.IdSwitchProbe([("sparse_capped", sparseCases, true), ("long_capped", longCases, true)], out var capped, maxTargets: 2000);
        c.True("a span wider than the back end's largest branch table stays the chain, a narrower one does not", !capped[0] && capped[1]);
        var file = Path.Combine(Build.Dir, "idswitch.wasm");
        Directory.CreateDirectory(Build.Dir);
        File.WriteAllBytes(file, bytes);
        const string js = """
            const fs = require('fs');
            const mem = new WebAssembly.Memory({ initial: 256, maximum: 16384, shared: true });
            const instance = new WebAssembly.Instance(new WebAssembly.Module(fs.readFileSync(process.argv[1])), { env: { memory: mem } });
            for (const f of process.argv.slice(2)) {
              const r = []; for (let i = 0; i <= 3010; i++) r.push(instance.exports[f](i));
              console.log(f + ' ' + r.join(',') + ' ' + instance.exports[f](-1) + ' ' + instance.exports[f](0x7fffffff));
            }
            """;
        var psi = new ProcessStartInfo("node", ["-e", js, file, .. sw.Select(x => x.Name)]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd(); var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (p.ExitCode != 0 || lines.Length != sw.Length) { c.True("the module runs: " + stderr.Trim(), false); return; }
        for (int k = 0; k < sw.Length; k++)
            c.Eq($"{sw[k].Name}: ids 0-3010 take the chain's first match (overlaps: 4 and 5 -> case 0, 14 -> case 2), -1 and 2^31-1 fall through",
                lines[k], $"{sw[k].Name} {Expected(sw[k].Cases)} -1 -1");
    }

    /// <summary>The chain's answer: the first case that lists the id.</summary>
    static string Expected(int[][] cases) =>
        string.Join(",", Enumerable.Range(0, 3011).Select(i => Array.FindIndex(cases, cs => cs.Contains(i))));
}
