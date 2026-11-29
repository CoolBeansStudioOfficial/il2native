// The Invisible API's first slice (docs/FINISH.md 9.4) as an il2wasm plugin against interface version 8 (the IL front
// end's: docs/PLUGINS.md). It reads a game written in plain C# (../Game/Arena.cs), compiled to IL, and turns it into a
// server's view of it without changing the game:
//
//  1. Classifies each write of the game's state: by the paths of calls that reach it (PathConditions), whether it
//     runs under a value from a player's input (a condition that depends on an input export's parameters), only
//     from the tick, or only while the world is set up; a member an unsure site touches (UnsureSites: a `ref`, an
//     unknown delegate, reflection) or a write no hook can follow is unknown.
//  2. Sees every input as it arrives (InterceptValue on the input exports' parameters): the server's log of inputs,
//     and the place it can replace one with the input it decided on.
//  3. Marks the interactions changed: each write that runs under input (InstrumentWrite) and each entry write under
//     input with its key, the player's id (InstrumentEntryWrite), so the server knows what to send after each input.
//     Deterministic writes (the tick's) are not marked: every client runs them itself.
//  4. Generates one gate (AddSource): whether a player's fire would be accepted now, made from the conditions the
//     game's own TryFire checks, reading the player's private fields; exported for the server with a view of a
//     player's private state.
//  5. Solves the wave timer (Solve, GenerateAdvance): the server advances it n ticks in closed form, exactly.
//
// Everything is registered from Run, before the compile: the program is compiled once, with its hooks.
using System.Text;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Plugins;
using Internal.TypeSystem;

namespace InvisibleApi;

public enum WriteClass
{
    /// <summary>Runs only while the world is set up (static initializers, constructors reached from them).</summary>
    Setup,
    /// <summary>Runs only from the tick: deterministic, every client runs it.</summary>
    Tick,
    /// <summary>Runs from an input export, with no condition on the input's values.</summary>
    Input,
    /// <summary>Runs from an input export under a condition on the input's values.</summary>
    InputGated,
    /// <summary>The member is touched where the analyses cannot follow (an unsure site), or this write has no hook.</summary>
    Unknown,
}

/// <summary>One write of the game's state and what the plugin made of it.</summary>
public sealed record WriteInfo(string Member, string Method, int Line, bool Entry, string? Key, WriteClass Class, bool Marked, string Why)
{
    public override string ToString() => $"{Member}{(Entry ? "[" + (Key ?? "") + "]" : "")} in {Method} (line {Line}): {Class}{(Marked ? ", marked" : "")}; {Why}";
}

public sealed class InvisiblePlugin : IPlugin
{
    /// <summary>The exports a player's input arrives through, and the tick's.</summary>
    public string[] InputExports { get; init; } = ["join", "input"];
    public string[] TickExports { get; init; } = ["tick"];
    /// <summary>The game's namespace: the state classified is its types' fields.</summary>
    public string GameNamespace { get; init; } = "Arena";

    public int InterfaceVersion => 8;
    public string Name => "invisible-api";

    /// <summary>What the plugin found, for its embedder (the test checks it).</summary>
    public List<WriteInfo> Writes { get; } = [];
    public List<string> UnknownMembers { get; } = [];
    public List<string> InputReads { get; } = [];
    public string Gate { get; private set; } = "";
    public string Generated { get; private set; } = "";
    public ClosedForm? Timer { get; private set; }
    public string? Problem { get; private set; }
    public int Runs { get; private set; }

    public void Run(PluginContext c)
    {
        Runs++;
        Writes.Clear(); UnknownMembers.Clear(); InputReads.Clear(); Problem = null;
        try { Build(c); }
        catch (Exception ex) { Problem = ex.ToString(); }
    }

    bool InGame(FieldDesc f) => f.OwningType is MetadataType t && t.GetNamespace() == GameNamespace;
    bool InGame(MethodDesc m) => m.OwningType is MetadataType t && t.GetNamespace() == GameNamespace;

    void Build(PluginContext c)
    {
        var exports = c.Exports;
        var inputRoots = InputExports.Select(n => exports.TryGetValue(n, out var m) ? m : throw new InvalidOperationException("no export " + n)).ToHashSet();
        var tickRoots = TickExports.Select(n => exports[n]).ToHashSet();
        string ExportName(MethodDesc m) => exports.First(e => e.Value == m).Key;

        // ---- unknown: what the analyses cannot follow
        var unsure = new HashSet<FieldDesc>();
        foreach (var u in c.UnsureSites)
            if (u.Member is { } m && InGame(m))
            {
                unsure.Add(m.GetTypicalFieldDefinition());
                UnknownMembers.Add($"{TypeOf(m)}.{m.GetName()}: {u.Kind} in {u.Method.GetName()}, {u.Reason}");
            }

        var memberNames = new List<string>();
        int Tag(FieldDesc m) { var n = TypeOf(m) + "." + m.GetName(); int i = memberNames.IndexOf(n); if (i < 0) { memberNames.Add(n); i = memberNames.Count - 1; } return i; }

        // ---- the classification
        var plan = new List<(MemberAccess access, WriteClass cls)>();
        foreach (var a in c.Accesses)
        {
            if (a.Kind == AccessKind.Read || !InGame(a.Member) || !InGame(a.Method)) continue;
            var paths = c.PathConditions(a.Method, a.Operation);
            WriteClass cls; string why;
            var fromInput = paths.Where(p => p.Start == PathStart.Entry && inputRoots.Contains(p.Root)).ToList();
            if (unsure.Contains(a.Member.GetTypicalFieldDefinition())) { cls = WriteClass.Unknown; why = "an unsure site touches the member"; }
            else if (!a.Instrumentable) { cls = WriteClass.Unknown; why = "no hook can run at this write"; }
            else if (fromInput.Count > 0)
            {
                var gate = fromInput.SelectMany(p => p.Conditions.Where(b => new Taint(c, p, inputRoots).Of(b.Test)).Select(b => Text(c, b))).Distinct().ToList();
                cls = gate.Count > 0 ? WriteClass.InputGated : WriteClass.Input;
                why = "from " + string.Join(", ", fromInput.Select(p => ExportName(p.Root)).Distinct()) + (gate.Count > 0 ? " under " + string.Join(" and ", gate) : "");
            }
            else if (paths.Count > 0 && paths.All(p => p.Start == PathStart.Entry && tickRoots.Contains(p.Root))) { cls = WriteClass.Tick; why = "from tick only"; }
            else if (paths.Count > 0 && paths.All(p => p.Root.IsStaticConstructor)) { cls = WriteClass.Setup; why = "while the world is set up"; }
            else { cls = WriteClass.Unknown; why = "reached from " + string.Join(", ", paths.Select(p => p.Start + " " + p.Root.GetName()).Distinct()); }
            plan.Add((a, cls));
            Writes.Add(new WriteInfo(TypeOf(a.Member) + "." + a.Member.GetName(), TypeOf(a.Method) + "." + a.Method.GetName(),
                c.PositionOf(a.Method, a.Operation)?.Line ?? 0, a.IsEntry, a.Key is { } k ? c.ExpressionText(a.Method, k) : null, cls, false, why));
        }

        // ---- the gate: the conditions TryFire checks before the write it gates (its _shots++), over the player's
        // private fields, as C# the server runs against any player
        var player = c.FindType(GameNamespace + ".Player")!;
        var shots = c.AccessesOf(player.GetFields().Single(f => f.GetName() == "_shots")).Single(a => a.Kind != AccessKind.Read && a.Method.GetName() == "TryFire");
        var conds = shots.Conditions.Select(b => (b.WhenTrue ? "" : "!") + "(" + c.ExpressionText(shots.Method, b.Test, n => n.Op == Opc.Arg && n.I == 0 ? "self" : null) + ")").ToList();
        Gate = conds.Count == 0 ? "true" : string.Join(" && ", conds);

        // ---- the timer
        var spawner = c.FindType(GameNamespace + ".Spawner")!;
        Timer = c.Solve(spawner.GetMethods().Single(m => m.GetName() == "Tick"));
        if (!Timer.Solved || !Timer.Exact) { Problem = "the timer is not solved exactly: " + Timer.Reason; return; }

        // ---- the marks (their tags name the members) and the input reads
        foreach (var (a, cls) in plan)
            if (cls is WriteClass.Input or WriteClass.InputGated && !a.Method.IsConstructor) Tag(a.Member);
        var inputReads = new List<(MethodDesc method, Node arg)>();
        foreach (var root in inputRoots)
            foreach (var arg in c.BodyOf(root)!.Blocks.SelectMany(b => b.Code).Where(n => n.Op == Opc.Arg).OrderBy(n => n.I))
            {
                inputReads.Add((root, arg));
                InputReads.Add(ExportName(root) + "." + c.ParameterName(root, (int)arg.I));
            }

        var src = new StringBuilder();
        src.Append("using System;\nusing System.Collections.Generic;\nusing System.Runtime.InteropServices;\nusing " + GameNamespace + ";\n\n");
        src.Append(Timer.GenerateAdvance("SpawnerAdvance"));
        src.Append("""

            /// <summary>The server's side of the game, generated by the Invisible API plugin.</summary>
            public static class InvisibleServer
            {
                static readonly List<string> s_changes = new();
                static readonly List<string> s_inputs = new();
                static int s_override = -1;

            """);
        src.Append("    static readonly string[] s_members = { " + string.Join(", ", memberNames.Select(n => "\"" + n + "\"")) + " };\n");
        src.Append("    static readonly string[] s_inputNames = { " + string.Join(", ", InputReads.Select(n => "\"" + n + "\"")) + " };\n");
        src.Append("    /// <summary>The gate: whether a player's fire is accepted now (TryFire's own conditions).</summary>\n");
        src.Append("    public static bool FireGate(Player self) => " + Gate + ";\n");
        src.Append("""
                // marks: what changed since the server last asked
                public static void Changed(object o, int tag) => s_changes.Add(s_members[tag] + (o is Player p ? " p" + p.Id : ""));
                public static void EntryChanged(object o, int key, bool keyed, int tag) => s_changes.Add(s_members[tag] + "[" + (keyed ? key.ToString() : "?") + "]");
                // each input as it arrives; the server may replace the next action
                public static int SeeInput(int value, int tag)
                {
                    if (s_inputNames[tag] == "input.action" && s_override >= 0) { value = s_override; s_override = -1; }
                    s_inputs.Add(s_inputNames[tag] + "=" + value);
                    return value;
                }

                [UnmanagedCallersOnly(EntryPoint = "server_changes")]
                static void Changes() { s_changes.Sort(StringComparer.Ordinal); Console.WriteLine("changes: " + string.Join(", ", s_changes)); s_changes.Clear(); }
                [UnmanagedCallersOnly(EntryPoint = "server_inputs")]
                static void Inputs() { Console.WriteLine("inputs: " + string.Join(", ", s_inputs)); s_inputs.Clear(); }
                [UnmanagedCallersOnly(EntryPoint = "server_override")]
                static void Override(int action) => s_override = action;

                [UnmanagedCallersOnly(EntryPoint = "gate_fire")]
                static int GateFire(int id) => Game.s_world._players.TryGetValue(id, out var p) && FireGate(p) ? 1 : 0;

                [UnmanagedCallersOnly(EntryPoint = "gate_view")]
                static void View(int id)
                {
                    var w = Game.s_world;
                    if (!w._players.TryGetValue(id, out var p)) { Console.WriteLine("view p" + id + ": none"); return; }
                    Console.WriteLine("view p" + id + ": " + p._x + "," + p._y + " v " + p._vx + "," + p._vy + " hp " + p._hp + " cd " + p._cooldown + " shots " + p._shots + " coins " + w._coins[id]);
                }

                /// <summary>The wave timer n ticks from now, in closed form, on a copy of it.</summary>
                [UnmanagedCallersOnly(EntryPoint = "server_predict")]
                static void Predict(int n)
                {
                    var live = Game.s_world._spawner;
                    var s = new Spawner();
                    s._ms = live._ms; s._waves = live._waves; s._period = live._period;
                    SpawnerAdvance.Advance(s, World.TickMs, n);
                    Console.WriteLine("predict " + n + ": " + s.Describe());
                }

                /// <summary>The live timer advanced n ticks at once (a server catching up).</summary>
                [UnmanagedCallersOnly(EntryPoint = "server_advance")]
                static void Advance(int n) => SpawnerAdvance.Advance(Game.s_world._spawner, World.TickMs, n);
            }

            """);
        Generated = src.ToString();
        var gen = c.AddSource(Generated, "invisible.g.cs") ?? throw new InvalidOperationException("the generated server code does not compile");
        MethodDesc H(string n) => PluginContext.Method(gen, "InvisibleServer", n);

        for (int i = 0; i < plan.Count; i++)
        {
            var (a, cls) = plan[i];
            if (cls is not (WriteClass.Input or WriteClass.InputGated)) continue;
            // a constructor's writes are part of the new object: the entry write that stores it is the change
            if (a.Method.IsConstructor) { Writes[i] = Writes[i] with { Why = Writes[i].Why + "; part of a new object" }; continue; }
            if (a.IsEntry) c.InstrumentEntryWrite(a, H("EntryChanged"), Tag(a.Member));
            else c.InstrumentWrite(a, H("Changed"), Tag(a.Member));
            Writes[i] = Writes[i] with { Marked = true };
        }
        foreach (var ((method, arg), i) in inputReads.Select((p, i) => (p, i))) c.InterceptValue(method, arg, H("SeeInput"), i);
    }

    static string TypeOf(FieldDesc f) => ((MetadataType)f.OwningType).GetName();
    static string TypeOf(MethodDesc m) => ((MetadataType)m.OwningType).GetName();

    /// <summary>A condition as C# a reader recognizes: the test, negated when the path takes its false side.</summary>
    static string Text(PluginContext c, BranchCondition b)
    {
        var t = c.ExpressionText(c.MethodOf(b.Test), b.Test);
        if (b.WhenTrue) return t;
        return t.StartsWith('!') && t.Skip(1).All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '.') ? t[1..] : "!(" + t + ")";
    }

    /// <summary>Whether a condition on a path depends on a value from input: it reads a parameter of the input export at
    /// the path's root, or a parameter whose argument at the call on the path does, or a local whose stores (or whose
    /// address handed to a call along with such a value) do.</summary>
    sealed class Taint(PluginContext c, ConditionPath path, HashSet<MethodDesc> inputRoots)
    {
        readonly HashSet<Node> _seen = [];
        List<MethodDesc> Chain => [path.Root, .. path.Calls.Select(s => s.Callee)];

        public bool Of(Node test)
        {
            var m = c.MethodOf(test);
            var chain = Chain;
            for (int i = chain.Count - 1; i >= 0; i--) if (chain[i] == m) return Of(test, i);
            return false;
        }

        bool Of(Node n, int at)
        {
            if (!_seen.Add(n)) return false;
            var m = Chain[at];
            switch (n.Op)
            {
                case Opc.Arg:
                    if (at == 0) return inputRoots.Contains(path.Root);
                    var call = path.Calls[at - 1].Call;
                    int index = (int)n.I - (call.Op == Opc.NewObj ? 1 : 0);
                    return index >= 0 && index < call.A.Length && Of(call.A[index], at - 1);
                case Opc.VarLd:
                {
                    var du = c.DefUseOf(m)!;
                    if (du.StoresOf((int)n.I).Any(s => Of(s.A[0], at))) return true;
                    foreach (var addr in du.AddressesOf((int)n.I))
                        foreach (var u in du.UsesOf(addr))
                            if (u.Op is Opc.Call or Opc.NewObj && u.A.Any(x => x != addr && Of(x, at))) return true;
                    return false;
                }
                default: return n.A.Any(x => Of(x, at));
            }
        }
    }
}
