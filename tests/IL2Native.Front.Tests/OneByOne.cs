using Canopy;
using IL2Native.Front;

namespace IL2Native.Tests;

/// <summary>
/// Does what the front end's rules do, one method and one instruction after another. It shares nothing with the rules but the table of
/// opcodes, so that both can only agree by being right.
/// </summary>
sealed class OneByOne
{
    /// <summary>A value: the first byte of its instruction or block in all IL, its place, and whether it is a block's parameter.</summary>
    public readonly record struct Name(int At, int Slot, bool IsParameter);

    public HashSet<int> Possible { get; } = [];

    /// <summary>How much is on the stack where each block begins.</summary>
    public Dictionary<int, int> Depths { get; } = [];

    public HashSet<(int From, int To, bool IsEmpty)> Edges { get; } = [];

    public Dictionary<(int At, int Index), Name> Arguments { get; } = [];

    public HashSet<(Name To, Name From)> Incoming { get; } = [];

    /// <summary>The bodies whose stack is higher than they say.</summary>
    public int TooHigh { get; private set; }

    sealed record Step(int At, int Next, Opcode Opcode, int Operand, (int Method, int Arguments, StackKind Kind)? Token, int[] Targets);

    readonly Dictionary<(int, int), (int Method, int Arguments, StackKind Kind)> tokens;
    readonly byte[] bytes;
    readonly Opcode[] codes;

    public OneByOne(Assemblies program)
    {
        (bytes, codes) = (program.Code, Opcodes.All());
        tokens = program.Tokens.ToDictionary(t => (t.Module, t.Value), t => (t.Method, t.Arguments, t.Kind));
        var steps = program.Bodies.ToDictionary(b => b.Method, b => Decode(b.Start, b.Count, b.Module));
        var replacements = program.Replacements.ToLookup(r => r.Slot, r => r.Target);
        var pending = new Stack<int>(program.Roots);
        while (pending.TryPop(out var method))
        {
            if (!Possible.Add(method)) continue;
            foreach (var other in replacements[method]) pending.Push(other);
            if (!steps.TryGetValue(method, out var own)) continue;
            foreach (var step in own)
                if (step.Token is { Method: >= 0 and var mentioned }) pending.Push(mentioned);
        }

        foreach (var body in program.Bodies.Where(b => Possible.Contains(b.Method))) Import(body, steps[body.Method]);
    }

    List<Step> Decode(int start, int count, int module)
    {
        var steps = new List<Step>();
        for (var at = start; at < start + count;)
        {
            var opcode = bytes[at] == 0xFE ? codes[256 + bytes[at + 1]] : codes[bytes[at]];
            var next = at + opcode.Size;
            int[] targets = [];
            var operand = opcode.Operand switch
            {
                OperandKind.None => 0,
                OperandKind.One => bytes[next - 1],
                OperandKind.NearTarget => (sbyte)bytes[next - 1],
                OperandKind.Two => BitConverter.ToUInt16(bytes, next - 2),
                OperandKind.Eight => 0,
                _ => BitConverter.ToInt32(bytes, next - 4),
            };
            if (opcode.Operand is OperandKind.NearTarget or OperandKind.FarTarget) targets = [next + operand];
            if (opcode.Operand == OperandKind.Targets)
            {
                var after = next + 4 * operand;
                targets = [.. Enumerable.Range(0, operand).Select(i => after + BitConverter.ToInt32(bytes, next + 4 * i))];
                next = after;
            }

            steps.Add(new(at, next, opcode, operand, opcode.Operand == OperandKind.Token && tokens.TryGetValue((module, operand), out var token) ? token : null, targets));
            at = next;
        }

        return steps;
    }

    static (int Pops, int Pushes) EffectOf(Step step, bool returns) => step.Opcode switch
    {
        { Control: Control.Return } => (returns ? 1 : 0, 0),
        { Special: Special.Call } when step.Token is { } called => (step.Opcode.Pops + called.Arguments, called.Kind == StackKind.None ? 0 : 1),
        { Special: Special.Create } when step.Token is { } made => (made.Arguments - 1, 1),
        var other => (other.Pops, other.Pushes),
    };

    static int? VariableOf(Step step) => step.Opcode.Special switch
    {
        Special.Load or Special.Store or Special.Address => -1 - 2 * Number(step),
        Special.LoadArgument or Special.StoreArgument or Special.ArgumentAddress => -2 - 2 * Number(step),
        _ => null,
    };

    static int Number(Step step) => step.Opcode.Slot >= 0 ? step.Opcode.Slot : step.Operand;

    sealed class Block
    {
        public List<Step> Steps { get; } = [];
        public List<(int To, bool IsEmpty)> Next { get; } = [];
        public int? Depth { get; set; }

        /// <summary>What it leaves in each place it writes.</summary>
        public Dictionary<int, Name> Left { get; } = [];
        public HashSet<int> Needs { get; } = [];
        public List<(int At, int Index, Name Value)> Reads { get; } = [];
    }

    void Import(Assemblies.Written body, List<Step> steps)
    {
        var (start, clauses) = (body.Start, body.Clauses);
        // Blocks and the ways between them.
        var handlers = clauses.DistinctBy(c => c.Start).ToDictionary(c => start + c.Start, c => c.HasException);
        var leaders = new SortedSet<int>([start, .. handlers.Keys, .. steps.SelectMany(s => s.Targets), .. steps.Where(s => s.Opcode.Control != Control.Next && s.Next < start + body.Count).Select(s => s.Next)]);
        var blocks = new Dictionary<int, Block>();
        Block current = null!;
        foreach (var step in steps)
        {
            if (leaders.Contains(step.At)) blocks.Add(step.At, current = new());
            current.Steps.Add(step);
        }

        foreach (var (at, block) in blocks)
        {
            var last = block.Steps[^1];
            block.Next.AddRange(last.Targets.Distinct().Select(t => (t, last.Opcode.Control == Control.Leave)));
            if (last.Opcode.Control is Control.Next or Control.Either && blocks.ContainsKey(last.Next) && !block.Next.Contains((last.Next, false))) block.Next.Add((last.Next, false));
            foreach (var (to, isEmpty) in block.Next) Edges.Add((at, to, isEmpty));
        }

        // Depths.
        var open = new Stack<(int, int)>([(start, 0), .. handlers.Select(h => (h.Key, h.Value ? 1 : 0))]);
        while (open.TryPop(out var next))
        {
            var (at, depth) = next;
            var block = blocks[at];
            if (block.Depth is { } known)
            {
                if (known != depth) throw new InvalidOperationException($"The stack has {known} and {depth} values at {at - start}.");
                continue;
            }

            Depths[at] = depth;
            block.Depth = depth;
            var (level, highest) = (depth, depth);
            foreach (var step in block.Steps)
            {
                var (pops, pushes) = EffectOf(step, body.Returns);
                if ((level -= pops) < 0) throw new InvalidOperationException($"The stack is empty at {step.At - start}.");
                highest = Math.Max(highest, level += pushes);
            }

            if (highest > body.MaxStack) TooHigh++;
            foreach (var (to, isEmpty) in block.Next) open.Push((to, isEmpty ? 0 : level));
        }

        // Variables that are values.
        var uses = blocks.SelectMany(b => b.Value.Steps.Select(s => (Block: b.Key, Slot: VariableOf(s), s.Opcode.Special))).Where(u => u.Slot is not null).ToLookup(u => u.Slot!.Value);
        var exposed = uses.Where(u => u.Any(x => x.Special is Special.Address or Special.ArgumentAddress) || (clauses.Length > 0 && u.Select(x => x.Block).Distinct().Count() > 1)).Select(u => u.Key).ToHashSet();

        // Values within each block. Copies are looked through at once.
        foreach (var (at, block) in blocks)
        {
            if (block.Depth is not { } level) continue;
            Name Get(int slot)
            {
                if (block.Left.TryGetValue(slot, out var left)) return left;
                block.Needs.Add(slot);
                return new(at, slot, true);
            }

            foreach (var step in block.Steps)
            {
                var (pops, pushes) = EffectOf(step, body.Returns);
                level -= pops;
                var variable = VariableOf(step) is { } v && !exposed.Contains(v) ? v : (int?)null;
                switch (step.Opcode.Special)
                {
                    case Special.Copy:
                        (block.Left[level], block.Left[level + 1]) = (Get(level), Get(level));
                        break;
                    case Special.Load or Special.LoadArgument when variable is { } from: block.Left[level] = Get(from); break;
                    case Special.Store or Special.StoreArgument:
                        if (variable is { } to) block.Left[to] = Get(level);
                        else Get(level);
                        break;
                    default:
                        for (var i = 0; i < pops; i++) block.Reads.Add((step.At, i, Get(level + i)));
                        for (var i = 0; i < pushes; i++) block.Left[level + i] = new(step.At, level + i, false);
                        break;
                }

                level += pushes;
            }
        }

        // What blocks need from those before them.
        var reached = blocks.Where(b => b.Value.Depth is not null).ToList();
        for (var isChanged = true; isChanged;)
        {
            isChanged = false;
            foreach (var (_, block) in reached)
                foreach (var (to, _) in block.Next)
                    foreach (var slot in blocks[to].Needs.ToList())
                        if (!block.Left.ContainsKey(slot)) isChanged |= block.Needs.Add(slot);
        }

        // Parameters that always have one value. Null stands for several.
        var given = reached.SelectMany(b => b.Value.Next.SelectMany(n => blocks[n.To].Needs.Select(s => (To: new Name(n.To, s, true), From: b.Value.Left.TryGetValue(s, out var left) ? left : new Name(b.Key, s, true))))).Distinct().ToList();
        var always = new Dictionary<Name, Name?>();
        bool Set(Name parameter, Name? value)
        {
            if (!always.TryGetValue(parameter, out var known)) always[parameter] = value;
            else if (known is null || known == value) return false;
            else always[parameter] = null;
            return true;
        }

        foreach (var (at, block) in reached.Where(b => b.Key == start || handlers.ContainsKey(b.Key)))
            foreach (var slot in block.Needs) Set(new(at, slot, true), new(at, slot, true));
        for (var isChanged = true; isChanged;)
        {
            isChanged = false;
            foreach (var (to, from) in given)
            {
                if (!from.IsParameter) isChanged |= Set(to, from);
                else if (always.TryGetValue(from, out var one)) isChanged |= Set(to, one);
            }
        }

        Name Final(Name value) => value.IsParameter && always.TryGetValue(value, out var one) && one is { } known ? known : value;
        foreach (var (_, block) in reached)
            foreach (var (at, index, value) in block.Reads) Arguments[(at, index)] = Final(value);
        foreach (var (to, from) in given)
            if (always.TryGetValue(to, out var one) && one is null) Incoming.Add((to, Final(from)));
    }
}
