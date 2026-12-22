using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Il2Native.IL.Lower;
using Il2Native.IL.Types;
using InvisibleApi;

namespace Il2Native.IL.Tests;

/// <summary>Plugins (SPEC 12.1, interface version 8): the Invisible API's first slice
/// (samples/invisible-api), the game compiled from IL by il2native with the plugin, played from the
/// script by the driver, against .NET playing the same game without the plugin.
///  - the plugin's classification of every write (samples/invisible-api/expected-writes.txt), everything registered
///    before the compile and the plugin run once;
///  - the game's own output (its dumps) equal to .NET's: the plugin changes nothing the game does (the server's
///    override aside, which .NET is given as the input it replaced);
///  - each gate answer equal to whether the fire happened under .NET; each view equal to the private fields .NET has;
///  - each prediction and catch-up of the closed-form timer equal to running its ticks under .NET;
///  - after each input, every member or entry whose value changed under .NET marked (but for the members the plugin
///    calls unknown), and no tick marking anything;
///  - the inputs the plugin saw equal to the script's.
/// And the programs' size without a plugin equal to what it was (a plugin that is not loaded costs nothing).</summary>
static class PluginChecks
{
    // (a Main the exports-only game does not have: the entry the compile starts from)
    const string Stub = "static class EntryStub { static void Main() { } }";

    public static void Run(Checks c)
    {
        c.Section("plugins: the Invisible API sample (interface version 8) against .NET");
        var dir = RuntimePrograms.Dir();
        if (dir == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }
        var sample = Path.Combine(EndToEnd.RepoRoot, "samples", "invisible-api");
        var failure = Invisible(dir, sample, false);
        c.True("invisible-api slice: plays as .NET does; gate, marks and solved timer agree" + (failure != null ? "\n     " + failure.Replace("\n", "\n     ") : ""), failure == null);
        // (the same game built in Debug: its IL materializes conditions as 0/1 in locals, keeps the source's variables and adds nops; plugins
        // see the same program, so the same classification but for the variables' names: expected-writes.debug.txt)
        failure = Invisible(dir, sample, true);
        c.True("invisible-api slice built in Debug: the same classification (variables as the source names them), the same play" + (failure != null ? "\n     " + failure.Replace("\n", "\n     ") : ""), failure == null);
        failure = State(dir, sample);
        c.True("snapshot, restore and partial runs (SPEC 12.2): the Arena game with state exports" + (failure != null ? "\n     " + failure.Replace("\n", "\n     ") : ""), failure == null);
        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_THREAD_STATE") != "1")
        {
            failure = State(dir, Path.Combine(EndToEnd.RepoRoot, "tests", "Il2Native.IL.Tests", "StateCheck", "ThreadGame.cs"), "thread_game", "state-check-threads.mjs");
            c.True("snapshot, restore and parking with a worker thread: a threaded module with state exports" + (failure != null ? "\n     " + failure.Replace("\n", "\n     ") : ""), failure == null);
            // (a worker that only computes: parked at the safe point in its loop)
            failure = State(dir, Path.Combine(EndToEnd.RepoRoot, "tests", "Il2Native.IL.Tests", "StateCheck", "SpinGame.cs"), "spin_game", "state-check-threads.mjs");
            c.True("snapshot, restore and parking with a worker that only computes (a safe point in its loop)" + (failure != null ? "\n     " + failure.Replace("\n", "\n     ") : ""), failure == null);
        }
    }

    /// <summary>SPEC 12.2: the game built with the state exports, kept and restored by host/state.mjs (the memory in use and
    /// the mutable globals), re-run from a restored state on the same instance and on a fresh one.</summary>
    static string? State(string fw, string sample) => State(fw, Path.Combine(sample, "Game", "Arena.cs"), "arena_state", "state-check.mjs");

    static string? State(string fw, string gameFile, string name, string script)
    {
        var game = File.ReadAllText(gameFile);
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(name, [game, Stub], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var entry = ctx.Load(name).EntryPoint!;
        var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked) { StateExports = true };
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        byte[] wasm;
        try { wasm = comp.Compile(entry); }
        catch (Exception e) { return "il2native failed: " + e; }
        Directory.CreateDirectory(Build.Dir);
        var file = Path.Combine(Build.Dir, "state_" + name + ".wasm");
        File.WriteAllBytes(file, wasm);
        var psi = new ProcessStartInfo("node", [Path.Combine(EndToEnd.RepoRoot, "tests", "Il2Native.IL.Tests", "StateCheck", script), file]) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var er = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60000)) { p.Kill(); return "the state check timed out"; }
        var text = o.Result.Replace("\r\n", "\n");
        if (Environment.GetEnvironmentVariable("IL2NATIVE_PLUGIN_VERBOSE") == "1") Console.WriteLine(text);
        return p.ExitCode == 0 ? null : text + er.Result;
    }

    static string? Invisible(string fw, string sample, bool debug)
    {
        var game = File.ReadAllText(Path.Combine(sample, "Game", "Arena.cs"));
        var refs = Directory.GetFiles(fw, "*.dll");
        string asm = debug ? "arenadbg" : "arena";
        var dll = Build.Compile(asm, [game, Stub], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray(), debug: debug);
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var entry = ctx.Load(asm).EntryPoint!;
        var plugin = new InvisiblePlugin();
        var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
        comp.Plugins.Add(plugin);
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        byte[] wasm;
        try { wasm = comp.Compile(entry); }
        catch (Exception e) { if (plugin.Generated != null) File.WriteAllText(Path.Combine(EndToEnd.RepoRoot, "tests", "out", debug ? "invisible-generated.debug.cs" : "invisible-generated.cs"), plugin.Generated); return "il2native failed: " + e + (plugin.Problem != null ? "\nplugin: " + plugin.Problem : ""); }
        if (plugin.Problem != null && plugin.Generated != null) File.WriteAllText(Path.Combine(EndToEnd.RepoRoot, "tests", "out", debug ? "invisible-generated.debug.cs" : "invisible-generated.cs"), plugin.Generated);
        if (plugin.Problem != null) return "plugin: " + plugin.Problem;
        if (plugin.Runs != 1) return $"the plugin ran {plugin.Runs} times";
        EndToEnd.Dump("plugin.invisible", wasm);

        // the classification
        var report = new StringBuilder();
        foreach (var w in plugin.Writes.OrderBy(w => w.Line).ThenBy(w => w.Member, StringComparer.Ordinal)) report.Append(w).Append('\n');
        foreach (var u in plugin.UnknownMembers.Distinct().Order(StringComparer.Ordinal)) report.Append("unknown: ").Append(u).Append('\n');
        report.Append("gate: ").Append(plugin.Gate).Append('\n');
        report.Append("input reads: ").Append(string.Join(", ", plugin.InputReads)).Append('\n');
        report.Append("timer: ").Append(plugin.Timer!.Pieces.Count).Append(" pieces, exact ").Append(plugin.Timer.Exact).Append('\n');
        var expectedFile = Path.Combine(sample, debug ? "expected-writes.debug.txt" : "expected-writes.txt");
        var expected = File.Exists(expectedFile) ? File.ReadAllText(expectedFile).Replace("\r\n", "\n") : "";
        if (report.ToString() != expected)
        {
            File.WriteAllText(Path.Combine(Build.Dir, debug ? "invisible-writes.debug.txt" : "invisible-writes.txt"), report.ToString());
            if (Environment.GetEnvironmentVariable("IL2NATIVE_PLUGIN_ACCEPT") == "1") File.WriteAllText(expectedFile, report.ToString());
            else return "the classification differs from " + Path.GetFileName(expectedFile) + " (written to " + Path.Combine(Build.Dir, debug ? "invisible-writes.debug.txt" : "invisible-writes.txt") + "):\n" + Diff(expected, report.ToString());
        }

        // the play
        Directory.CreateDirectory(Build.Dir);
        var file = Path.Combine(Build.Dir, debug ? "invisible_arena_debug.wasm" : "invisible_arena.wasm");
        File.WriteAllBytes(file, wasm);
        var script = Path.Combine(sample, "script.txt");
        var psi = new ProcessStartInfo("node", [Path.Combine(sample, "driver.mjs"), file, script]) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        string got, err;
        using (var p = Process.Start(psi)!)
        {
            var o = p.StandardOutput.ReadToEndAsync(); var er = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60000)) { p.Kill(); return "the driver timed out"; }
            got = o.Result.Replace("\r\n", "\n"); err = er.Result;
            if (p.ExitCode != 0) return $"the driver failed (exit {p.ExitCode}):\n{err}\n{got}";
        }
        File.WriteAllText(file + ".play.txt", got);
        var unknown = plugin.Writes.Where(w => w.Class == WriteClass.Unknown).Select(w => w.Member).ToHashSet();
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var netDll = Build.Compile("arena.net", [game, Stub], tpa.Where(p => Path.GetFileName(p).StartsWith("System.") || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll").ToArray());
        var want = Oracle.Play(netDll, File.ReadAllLines(script));
        File.WriteAllText(file + ".oracle.txt", string.Join("\n", want) + "\n");
        var lines = got.TrimEnd('\n').Split('\n');
        for (int i = 0; i < Math.Max(lines.Length, want.Count); i++)
        {
            var a = i < lines.Length ? lines[i] : "<missing>";
            var b = i < want.Count ? want[i] : "<missing>";
            if (b.StartsWith("changes: ") && a.StartsWith("changes: "))
            {
                // what changed under .NET (but for the unknown members) is marked
                static HashSet<string> Set(string l) => l[9..].Split(", ", StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                var marked = Set(a);
                var missing = Set(b).Where(x => !marked.Contains(x) && !unknown.Contains(x.Split(' ', '[')[0])).ToList();
                if (missing.Count > 0) return $"line {i + 1}: changed under .NET and not marked: {string.Join(", ", missing)}\n  marked: {a}\n  {Context(lines, i)}";
                continue;
            }
            if (a != b) return $"line {i + 1}: expected «{b}»\n  actual «{a}»\n  {Context(lines, i)}";
        }
        return null;
    }

    static string Context(string[] lines, int i) => string.Join("\n  ", lines.Skip(Math.Max(0, i - 6)).Take(7));

    static string Diff(string expected, string actual)
    {
        var a = expected.Split('\n'); var b = actual.Split('\n');
        var sb = new StringBuilder();
        for (int i = 0, shown = 0; i < Math.Max(a.Length, b.Length) && shown < 30; i++)
        {
            var x = i < a.Length ? a[i] : "<missing>"; var y = i < b.Length ? b[i] : "<missing>";
            if (x != y) { sb.AppendLine($"line {i + 1}: expected «{x}»\n           actual   «{y}»"); shown++; }
        }
        return sb.ToString();
    }

    /// <summary>.NET plays the script on the game compiled without the plugin, and writes what the driver should
    /// print: the game's own output as it is; what the plugin's server code prints computed from the game's private
    /// state by reflection, by running the ticks (the predictions) and by comparing the state before and after each
    /// input (the changes: every member and entry whose value differs).</summary>
    static class Oracle
    {
        public static unsafe List<string> Play(string dll, string[] script)
        {
            var alc = new AssemblyLoadContext("invisible-oracle", isCollectible: true);
            var oldOut = Console.Out;
            var outText = new StringWriter { NewLine = "\n" };
            try
            {
                // (from its bytes: a path load holds the file on Windows until the context is collected, and the debug pass writes it again)
                var asm = alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(dll)));
                const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                var gameT = asm.GetType("Arena.Game")!; var worldT = asm.GetType("Arena.World")!; var playerT = asm.GetType("Arena.Player")!; var spawnerT = asm.GetType("Arena.Spawner")!;
                IntPtr Export(string name) => gameT.GetMethods(All).Single(m => m.GetCustomAttributesData().Any(a => a.NamedArguments.Any(n => (string?)n.TypedValue.Value == name))).MethodHandle.GetFunctionPointer();
                var join = (delegate* unmanaged<int, void>)Export("join");
                var input = (delegate* unmanaged<int, int, void>)Export("input");
                var tick = (delegate* unmanaged<void>)Export("tick");
                var dump = (delegate* unmanaged<void>)Export("dump");
                var world = gameT.GetField("s_world", All)!.GetValue(null)!;
                object F(object o, string f) => o.GetType().GetField(f, All)!.GetValue(o)!;
                var players = (System.Collections.IDictionary)F(world, "_players");
                var coins = (System.Collections.IDictionary)F(world, "_coins");
                var owner = (int[])F(world, "_owner");
                var spawner = F(world, "_spawner");
                var tickMs = (int)worldT.GetField("TickMs")!.GetValue(null)!;
                var spawnerTick = spawnerT.GetMethod("Tick")!;
                var describe = spawnerT.GetMethod("Describe")!;
                var playerFields = playerT.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                // every value the server may have to send, by the names the plugin's marks use
                Dictionary<string, string> Snapshot()
                {
                    var s = new Dictionary<string, string>();
                    foreach (System.Collections.DictionaryEntry e in players)
                    {
                        s["World._players[" + e.Key + "]"] = "present";
                        foreach (var f in playerFields) s[$"Player.{f.Name} p{((int)e.Key)}"] = f.GetValue(e.Value)!.ToString()!;
                    }
                    foreach (System.Collections.DictionaryEntry e in coins) s["World._coins[" + e.Key + "]"] = e.Value!.ToString()!;
                    for (int i = 0; i < owner.Length; i++) s["World._owner[" + i + "]"] = owner[i].ToString();
                    foreach (var f in spawnerT.GetFields(All)) s["Spawner." + f.Name] = f.GetValue(spawner)!.ToString()!;
                    s["World._tick"] = F(world, "_tick").ToString()!;
                    return s;
                }
                List<string> Changes(Dictionary<string, string> before, Dictionary<string, string> after)
                {
                    var newPlayers = after.Keys.Where(k => k.StartsWith("World._players[") && !before.ContainsKey(k)).Select(k => " p" + k[15..^1]).ToList();
                    return after.Where(kv => !(before.TryGetValue(kv.Key, out var v) && v == kv.Value))
                        // (a new player's fields are part of the new object: its entry is the change)
                        .Where(kv => !(kv.Key.StartsWith("Player.") && newPlayers.Any(np => kv.Key.EndsWith(np))))
                        .Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
                }

                Console.SetOut(outText);
                var lines = new List<string>();
                void Flush() { var t = outText.ToString(); outText.GetStringBuilder().Clear(); if (t.Length > 0) lines.AddRange(t.TrimEnd('\n').Split('\n')); }
                int overrideAction = -1;
                foreach (var raw in script)
                {
                    var line = (raw.Contains('#') ? raw[..raw.IndexOf('#')] : raw).Trim();
                    if (line.Length == 0) continue;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var n = parts.Skip(1).Select(int.Parse).ToArray();
                    lines.Add("> " + line);
                    switch (parts[0])
                    {
                        case "join":
                        {
                            var before = Snapshot();
                            join(n[0]); Flush();
                            lines.Add("changes: " + string.Join(", ", Changes(before, Snapshot())));
                            lines.Add("inputs: join.id=" + n[0]);
                            break;
                        }
                        case "input":
                        {
                            int action = overrideAction >= 0 ? overrideAction : n[1];
                            overrideAction = -1;
                            var before = Snapshot();
                            string shotsKey = $"Player._shots p{n[0]}";
                            int at = lines.Count;
                            input(n[0], action); Flush();
                            var after = Snapshot();
                            // the gate's answer is whether the fire happened
                            if ((n[1] & 16) != 0) lines.Insert(at, "gate " + (before.GetValueOrDefault(shotsKey) != after.GetValueOrDefault(shotsKey) ? 1 : 0));
                            lines.Add("changes: " + string.Join(", ", Changes(before, after)));
                            lines.Add($"inputs: input.id={n[0]}, input.action={action}");
                            break;
                        }
                        case "tick":
                            for (int k = 0; k < (n.Length > 0 ? n[0] : 1); k++) { tick(); Flush(); }
                            break;
                        case "dump": dump(); Flush(); break;
                        case "view":
                        {
                            if (!players.Contains(n[0])) { lines.Add($"view p{n[0]}: none"); break; }
                            var p = players[n[0]]!;
                            lines.Add($"view p{n[0]}: {F(p, "_x")},{F(p, "_y")} v {F(p, "_vx")},{F(p, "_vy")} hp {F(p, "_hp")} cd {F(p, "_cooldown")} shots {F(p, "_shots")} coins {coins[n[0]]}");
                            break;
                        }
                        case "predict":
                        {
                            var copy = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(spawner, null)!;
                            for (int k = 0; k < n[0]; k++) spawnerTick.Invoke(copy, [tickMs]);
                            lines.Add($"predict {n[0]}: {describe.Invoke(copy, null)}");
                            break;
                        }
                        case "advance":
                            for (int k = 0; k < n[0]; k++) spawnerTick.Invoke(spawner, [tickMs]);
                            break;
                        case "override": overrideAction = n[0]; break;
                        default: throw new Exception("unknown script line: " + line);
                    }
                }
                return lines;
            }
            finally { Console.SetOut(oldOut); alc.Unload(); }
        }
    }
}
