using System.Diagnostics;
using Il2Wasm.IL.Lower;

namespace Il2Wasm.IL.Tests;

/// <summary>Lower/IdSwitch.cs: a switch on a type id means what the chain of tests means, case by case in order.
/// Overlapping cases (an id listed by two) take the first, as the chain's first match does; an id no case lists, below,
/// inside or above the table, falls through past the switch. The module is run in node and every id from 0 to 40 is
/// compared with the chain's answer computed here. A second switch, too short for a table, must stay the chain.</summary>
static class IdSwitchChecks
{
    public static void Run(Checks c)
    {
        c.Section("id switch: a br_table on the type id, the chain's meaning");
        int[][] longCases = [[3, 4, 5], [5, 6, 7, 8, 9, 10, 11, 12], [14, 16, 18, 20], [2], [22, 4], [24, 14], [30, 31]];
        int[][] shortCases = [[3, 4], [4, 9]];
        var bytes = IlCompiler.IdSwitchProbe([("long", longCases), ("short", shortCases)], out var tables);
        bool tableLong = tables[0], tableShort = tables[1];
        c.True("a long chain becomes a br_table", tableLong);
        c.True("a short one stays the chain", !tableShort);
        var file = Path.Combine(Build.Dir, "idswitch.wasm");
        Directory.CreateDirectory(Build.Dir);
        File.WriteAllBytes(file, bytes);
        const string js = """
            const fs = require('fs');
            const mem = new WebAssembly.Memory({ initial: 256, maximum: 16384, shared: true });
            const instance = new WebAssembly.Instance(new WebAssembly.Module(fs.readFileSync(process.argv[1])), { env: { memory: mem } });
            const out = [];
            for (const f of ['long', 'short']) { const r = []; for (let i = 0; i <= 40; i++) r.push(instance.exports[f](i)); out.push(r.join(',')); }
            out.push(instance.exports.long(-1), instance.exports.long(0x7fffffff));
            console.log(out.join('\n'));
            """;
        var psi = new ProcessStartInfo("node", ["-e", js, file]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd(); var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (p.ExitCode != 0 || lines.Length < 4) { c.True("the module runs: " + stderr.Trim(), false); return; }
        c.Eq("every id 0-40 takes the chain's first match (overlaps: 5 -> case 0, 4 -> case 0, 14 -> case 2)", lines[0], Expected(longCases));
        c.Eq("the short switch, the same", lines[1], Expected(shortCases));
        c.Eq("an id below every case (-1, unsigned past the table) falls through", lines[2], "-1");
        c.Eq("an id far above the table falls through", lines[3], "-1");
    }

    /// <summary>The chain's answer: the first case that lists the id.</summary>
    static string Expected(int[][] cases) =>
        string.Join(",", Enumerable.Range(0, 41).Select(i => Array.FindIndex(cases, cs => cs.Contains(i))));
}
