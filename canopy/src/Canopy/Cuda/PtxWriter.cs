using System.Globalization;
using System.Text;

namespace Canopy.Cuda;

/// <summary>
/// Writes a kernel as PTX, which NVIDIA's driver translates for the card. Calls are written where they happen, so values stay
/// in registers. Only arrays that are too long for that have memory.
/// </summary>
/// <remarks>
/// A step of a run has the same number of blocks however much there is to do, and blocks take one group after another until
/// none is left. So nobody has to know in advance how much there is, and none waits for another.
/// </remarks>
sealed class PtxWriter
{
    /// <summary>The most numbers of an array that registers hold. An index that is not known then chooses among all of them.</summary>
    const int InRegisters = 12;

    static readonly string[] BufferNames = ["heap", "state", "script", "second"];

    const int Script = 2;

    /// <summary>A value: a register or a constant for each number.</summary>
    sealed record Value(KernelType Type, IReadOnlyList<string> Parts);

    /// <summary>Where something can be stored.</summary>
    abstract record Place(KernelType Type)
    {
        public sealed record Registers(KernelType Type, IReadOnlyList<string> Parts) : Place(Type);

        /// <summary>An element of an array in registers.</summary>
        public sealed record Chosen(KernelType Type, IReadOnlyList<string> Parts, string Index) : Place(Type);

        public sealed record Memory(KernelType Type, string Space, string Address, int Offset) : Place(Type);

        /// <summary>One of the run's buffers, of which only single words are used.</summary>
        public sealed record Buffer(int Number) : Place(KernelType.Unsigned);
    }

    sealed class Scope(Scope? outer)
    {
        readonly Dictionary<string, object> names = [];

        public object? Find(string name) => names.TryGetValue(name, out var known) ? known : outer?.Find(name);

        public void Add(string name, object what) => names[name] = what;
    }

    readonly KernelText kernel;
    readonly StringBuilder code = new(), memory = new();
    readonly Scope global = new(null);
    readonly Stack<string> breaks = new(), continues = new();
    int words, truths, longs, labels, arrays;
    (Place.Registers? Result, string End) returning;

    PtxWriter(KernelText kernel) => this.kernel = kernel;

    /// <summary>What every module begins with.</summary>
    public const string Header = ".version 7.0\n.target sm_60\n.address_size 64\n";

    /// <summary>A kernel for a module, and how many threads work together in it.</summary>
    public static (string Text, int GroupSize) Write(string text, string name)
    {
        var kernel = new KernelText(text);
        return (new PtxWriter(kernel).Write(name), kernel.GroupSize);
    }

    /// <summary>How many words of its part of the script a kernel gets with its launch. Reading those costs nothing.</summary>
    public const int WordsGiven = 32;

    string Word() => $"%r{words++}";

    string Truth() => $"%p{truths++}";

    string Long() => $"%d{longs++}";

    string Label() => $"L{labels++}";

    void Line(string line) => code.Append("    ").Append(line).Append(";\n");

    void At(string label) => code.Append(label).Append(":\n");

    string Write(string name)
    {
        var isAlone = kernel.GroupSize == 1;
        foreach (var (buffer, number) in kernel.Buffers) global.Add(buffer, new Place.Buffer(number));
        var sharedWords = 0;
        foreach (var (shared, type) in kernel.Shared)
        {
            var address = Long();
            memory.Append($"    .shared .align 4 .b8 {shared}_[{4 * type.Leaves.Count}];\n");
            Line($"mov.u64 {address}, {shared}_");
            global.Add(shared, new Place.Memory(type, "shared", address, 0));
            sharedWords += type.Leaves.Count;
        }

        // The buffers, the group's thread, and how much there is to do.
        for (var i = 0; i < 4; i++)
        {
            Line($"ld.param.u64 %{BufferNames[i]}, [{BufferNames[i]}]");
            Line($"ld.param.u32 %{BufferNames[i]}Last, [{BufferNames[i]}Last]");
        }

        var (thread, counter, work, all, across, up) = (Word(), Long(), Long(), Word(), Word(), Word());
        Line($"mov.u32 {thread}, %tid.x");
        Line($"ld.param.u64 {counter}, [counter]");
        Line($"ld.param.u64 {work}, [work]");
        Line($"mov.b32 {all}, 1");
        Line($"mov.b32 {across}, 1");
        Line($"mov.b32 {up}, 1");
        var (isOnce, begin, end) = (Truth(), Label(), Label());
        Line($"setp.eq.u64 {isOnce}, {work}, 0");
        Line($"@{isOnce} bra {begin}");
        var deep = Word();
        Line($"ld.global.u32 {across}, [{work}]");
        Line($"ld.global.u32 {up}, [{work}+4]");
        Line($"ld.global.u32 {deep}, [{work}+8]");
        Line($"mul.lo.u32 {all}, {across}, {up}");
        Line($"mul.lo.u32 {all}, {all}, {deep}");
        At(begin);

        // One thread takes a group for all.
        var (taken, group) = (Word(), Word());
        if (isAlone)
        {
            Line($"atom.global.add.u32 {group}, [{counter}], 1");
        }
        else
        {
            var (isFirst, wait) = (Truth(), Label());
            memory.Append("    .shared .align 4 .b8 group_[4];\n");
            Line("bar.sync 0");
            Line($"setp.ne.u32 {isFirst}, {thread}, 0");
            Line($"@{isFirst} bra {wait}");
            Line($"atom.global.add.u32 {taken}, [{counter}], 1");
            Line($"st.shared.u32 [group_], {taken}");
            At(wait);
            Line("bar.sync 0");
            Line($"ld.shared.u32 {group}, [group_]");
        }

        var isDone = Truth();
        Line($"setp.ge.u32 {isDone}, {group}, {all}");
        Line($"@{isDone} bra {end}");
        Clear(thread, sharedWords);
        foreach (var (own, (type, value)) in kernel.Own)
        {
            // Every group begins anew, but the registers stay.
            if (global.Find(own) is null) global.Add(own, NewVariable(type));
            Store((Place)global.Find(own)!, value is null ? Zero(type) : Evaluate(value, global));
        }

        var (x, y, z) = (Word(), Word(), Word());
        Line($"rem.u32 {x}, {group}, {across}");
        Line($"div.u32 {y}, {group}, {across}");
        Line($"rem.u32 {z}, {y}, {up}");
        Line($"mov.b32 {y}, {z}");
        Line($"mov.b32 {z}, 0");
        var main = kernel.Functions["main"];
        var inner = new Scope(global);
        foreach (var (parameter, type) in main.Parameters)
            inner.Add(parameter, type is KernelType.Vector ? new Value(type, [x, y, z]) : new Value(type, [thread]));
        returning = (null, begin);
        Write(main.Body, inner);
        Line($"bra {begin}");
        At(end);
        Line("ret");
        var text = new StringBuilder($".visible .entry {name}(");
        foreach (var buffer in BufferNames) text.Append($".param .u64 {buffer}, .param .u32 {buffer}Last, ");
        text.Append($".param .u64 counter, .param .u64 work, .param .align 4 .b8 given[{4 * WordsGiven}])\n{{\n");
        foreach (var buffer in BufferNames) text.Append($"    .reg .b64 %{buffer};\n    .reg .b32 %{buffer}Last;\n");
        text.Append($"    .reg .b32 %r<{words + 1}>;\n    .reg .pred %p<{truths + 1}>;\n    .reg .b64 %d<{longs + 1}>;\n");
        return text.Append(memory).Append(code).Append("}\n").ToString();
    }

    /// <summary>Sets the memory that a group shares to zero, as every group may expect.</summary>
    void Clear(string thread, int count)
    {
        if (count == 0) return;
        foreach (var (name, type) in kernel.Shared)
        {
            var (place, isOver, address, top, end) = (Word(), Truth(), Long(), Label(), Label());
            Line($"mov.b32 {place}, {thread}");
            At(top);
            Line($"setp.ge.u32 {isOver}, {place}, {type.Leaves.Count}");
            Line($"@{isOver} bra {end}");
            Line($"mad.wide.u32 {address}, {place}, 4, {((Place.Memory)global.Find(name)!).Address}");
            Line($"st.shared.b32 [{address}], 0");
            Line($"add.u32 {place}, {place}, {kernel.GroupSize}");
            Line($"bra {top}");
            At(end);
        }

        if (kernel.GroupSize > 1) Line("bar.sync 0");
    }

    // Values.

    static bool IsTruth(KernelType type) => type is KernelType.Number { Kind: 'b' };

    static string Constant(uint value, bool isSigned) => isSigned ? unchecked((int)value).ToString(CultureInfo.InvariantCulture) : value > int.MaxValue ? $"0x{value:X}" : value.ToString(CultureInfo.InvariantCulture);

    string TruthOf(bool value)
    {
        var result = Truth();
        Line($"setp.{(value ? "eq" : "ne")}.u32 {result}, 0, 0");
        return result;
    }

    Value Zero(KernelType type) => new(type, [.. type.Leaves.Select(l => IsTruth(l) ? TruthOf(false) : "0")]);

    Place NewVariable(KernelType type)
    {
        var leaves = type.Leaves;
        if (leaves.Count <= InRegisters || type is not KernelType.Array) return new Place.Registers(type, [.. leaves.Select(l => IsTruth(l) ? Truth() : Word())]);
        var (name, address) = ($"array{arrays++}_", Long());
        memory.Append($"    .local .align 4 .b8 {name}[{4 * leaves.Count}];\n");
        Line($"mov.u64 {address}, {name}");
        return new Place.Memory(type, "local", address, 0);
    }

    void Move(string to, string from, bool isTruth)
    {
        if (to == from) return;
        Line(isTruth ? $"and.pred {to}, {from}, {from}" : $"mov.b32 {to}, {from}");
    }

    static string Address(Place.Memory memory, int leaf) => $"[{memory.Address}+{4 * (memory.Offset + leaf)}]";

    void Store(Place place, Value value)
    {
        var leaves = place.Type.Leaves;
        switch (place)
        {
            case Place.Registers registers:
                // A value may be made of the very registers that change.
                var from = value.Parts.ToList();
                for (var i = 0; i < leaves.Count; i++)
                    if (leaves.Count > 1 && registers.Parts.Contains(from[i]) && from[i] != registers.Parts[i])
                    {
                        var kept = IsTruth(leaves[i]) ? Truth() : Word();
                        Move(kept, from[i], IsTruth(leaves[i]));
                        from[i] = kept;
                    }

                for (var i = 0; i < leaves.Count; i++) Move(registers.Parts[i], from[i], IsTruth(leaves[i]));
                break;

            case Place.Chosen chosen:
                for (var at = 0; at < chosen.Parts.Count / leaves.Count; at++)
                {
                    var isHere = Truth();
                    Line($"setp.eq.u32 {isHere}, {chosen.Index}, {at}");
                    for (var i = 0; i < leaves.Count; i++) Select(chosen.Parts[at * leaves.Count + i], value.Parts[i], chosen.Parts[at * leaves.Count + i], isHere, IsTruth(leaves[i]));
                }

                break;

            case Place.Memory memory:
                for (var i = 0; i < leaves.Count; i++) Line($"st.{memory.Space}.b32 {Address(memory, i)}, {Whole(value.Parts[i], IsTruth(leaves[i]))}");
                break;
        }
    }

    string Whole(string part, bool isTruth)
    {
        if (!isTruth) return part;
        var word = Word();
        Line($"selp.b32 {word}, 1, 0, {part}");
        return word;
    }

    Value Load(Place place, bool isAtomic = false)
    {
        var leaves = place.Type.Leaves;
        switch (place)
        {
            case Place.Registers registers: return new(place.Type, registers.Parts);
            case Place.Chosen chosen:
                var parts = chosen.Parts.Take(leaves.Count).ToList();
                for (var at = 1; at < chosen.Parts.Count / leaves.Count; at++)
                {
                    var isHere = Truth();
                    Line($"setp.eq.u32 {isHere}, {chosen.Index}, {at}");
                    for (var i = 0; i < leaves.Count; i++)
                    {
                        var result = IsTruth(leaves[i]) ? Truth() : Word();
                        Select(result, chosen.Parts[at * leaves.Count + i], parts[i], isHere, IsTruth(leaves[i]));
                        parts[i] = result;
                    }
                }

                return new(place.Type, parts);

            case Place.Memory memory:
                return new(place.Type, [.. leaves.Select((leaf, i) =>
                {
                    var word = Word();
                    Line($"ld{(isAtomic ? ".volatile" : "")}.{memory.Space}.b32 {word}, {Address(memory, i)}");
                    if (!IsTruth(leaf)) return word;
                    var truth = Truth();
                    Line($"setp.ne.u32 {truth}, {word}, 0");
                    return truth;
                })]);
            default: throw new NotSupportedException(place.GetType().Name);
        }
    }

    void Select(string result, string ifTrue, string ifFalse, string condition, bool isTruth)
    {
        if (!isTruth)
        {
            Line($"selp.b32 {result}, {ifTrue}, {ifFalse}, {condition}");
            return;
        }

        var (first, second, not) = (Truth(), Truth(), Truth());
        Line($"and.pred {first}, {condition}, {ifTrue}");
        Line($"not.pred {not}, {condition}");
        Line($"and.pred {second}, {not}, {ifFalse}");
        Line($"or.pred {result}, {first}, {second}");
    }

    /// <summary>A value in registers of its own, which nothing changes.</summary>
    Value Kept(Value value)
    {
        var leaves = value.Type.Leaves;
        return new(value.Type, [.. value.Parts.Select((part, i) =>
        {
            if (!part.StartsWith('%')) return part;
            var kept = IsTruth(leaves[i]) ? Truth() : Word();
            Move(kept, part, IsTruth(leaves[i]));
            return kept;
        })]);
    }

    // Statements.

    void Write(KernelStatement statement, Scope scope)
    {
        switch (statement)
        {
            case KernelStatement.Block block:
                var inner = new Scope(scope);
                foreach (var one in block.Statements) Write(one, inner);
                break;

            case KernelStatement.Declare declare:
            {
                var value = declare.Value is null ? null : Evaluate(declare.Value, scope, declare.Type);
                var type = declare.Type ?? (value!.Type == KernelType.Plain ? KernelType.Signed : value.Type);
                if (!declare.IsVariable && type is not KernelType.Array)
                {
                    scope.Add(declare.Name, Kept(value! with { Type = type }));
                    break;
                }

                var variable = NewVariable(type);
                Store(variable, value ?? Zero(type));
                scope.Add(declare.Name, variable);
                break;
            }

            case KernelStatement.Assign assign:
            {
                var place = PlaceOf(assign.Target, scope);
                var value = Evaluate(assign.Value, scope, place.Type);
                Store(place, assign.Operator == "" ? value : Operate(assign.Operator, Load(place), value));
                break;
            }

            case KernelStatement.Do run: Evaluate(run.Call, scope); break;

            case KernelStatement.If choice:
            {
                var (condition, otherwise, end) = (Evaluate(choice.Condition, scope).Parts[0], Label(), Label());
                Line($"@!{condition} bra {otherwise}");
                Write(choice.Then, scope);
                if (choice.Else is not null) Line($"bra {end}");
                At(otherwise);
                if (choice.Else is null) break;
                Write(choice.Else, scope);
                At(end);
                break;
            }

            case KernelStatement.Loop loop:
            {
                var outer = new Scope(scope);
                if (loop.First is not null) Write(loop.First, outer);
                var (top, next, end) = (Label(), Label(), Label());
                At(top);
                if (loop.Condition is not null) Line($"@!{Evaluate(loop.Condition, outer).Parts[0]} bra {end}");
                breaks.Push(end);
                continues.Push(next);
                Write(loop.Body, outer);
                breaks.Pop();
                continues.Pop();
                At(next);
                if (loop.Next is not null) Write(loop.Next, outer);
                Line($"bra {top}");
                At(end);
                break;
            }

            case KernelStatement.Switch choice:
            {
                var (value, end) = (Evaluate(choice.Value, scope).Parts[0], Label());
                var parts = choice.Parts.Select(p => (p.Cases, p.Body, Label: Label())).ToList();
                foreach (var part in parts)
                    foreach (var one in part.Cases)
                    {
                        var isIt = Truth();
                        Line($"setp.eq.u32 {isIt}, {value}, {Evaluate(one, scope).Parts[0]}");
                        Line($"@{isIt} bra {part.Label}");
                    }

                Line($"bra {parts.FirstOrDefault(p => p.Cases.Count == 0).Label ?? end}");
                breaks.Push(end);
                foreach (var part in parts)
                {
                    At(part.Label);
                    Write(part.Body, scope);
                    Line($"bra {end}");
                }

                breaks.Pop();
                At(end);
                break;
            }

            case KernelStatement.Return end:
                if (end.Value is not null) Store(returning.Result!, Evaluate(end.Value, scope, returning.Result!.Type));
                Line($"bra {returning.End}");
                break;
            case KernelStatement.Break: Line($"bra {breaks.Peek()}"); break;
            case KernelStatement.Continue: Line($"bra {continues.Peek()}"); break;
            default: throw new NotSupportedException(statement.GetType().Name);
        }
    }

    // Expressions.

    Place PlaceOf(KernelExpr expr, Scope scope)
    {
        switch (expr)
        {
            case KernelExpr.Name name:
                return scope.Find(name.Text) switch
                {
                    Place place => place,
                    Value value => new Place.Registers(value.Type, value.Parts),
                    _ => throw new NotSupportedException($"A kernel uses {name.Text}, which it does not have."),
                };

            case KernelExpr.Field field:
            {
                var of = PlaceOf(field.Of, scope);
                var (type, first) = FieldOf(of.Type, field.Text);
                return Part(of, type, first);
            }

            case KernelExpr.Index index:
            {
                var of = PlaceOf(index.Of, scope);
                var at = Evaluate(index.At, scope).Parts[0];
                if (of is Place.Buffer { Number: Script } && int.TryParse(at, out var known) && known < WordsGiven) return new Place.Memory(KernelType.Unsigned, "param", "given", known);
                if (of is Place.Buffer buffer)
                {
                    // What lies outside is taken to be the last word, as everywhere.
                    var (inside, address) = (Word(), Long());
                    Line($"min.u32 {inside}, {at}, %{BufferNames[buffer.Number]}Last");
                    Line($"mad.wide.u32 {address}, {inside}, 4, %{BufferNames[buffer.Number]}");
                    return new Place.Memory(KernelType.Unsigned, "global", address, 0);
                }

                var (element, count) = of.Type is KernelType.Array array ? (array.Of, array.Count) : (KernelType.Unsigned, ((KernelType.Vector)of.Type).Count);
                var size = element.Leaves.Count;
                if (!at.StartsWith('%')) return Part(of, element, (int)Math.Min(ulong.Parse(at, CultureInfo.InvariantCulture), (ulong)count - 1) * size);
                switch (of)
                {
                    case Place.Memory memory:
                        var (within, place) = (Word(), Long());
                        Line($"min.u32 {within}, {at}, {count - 1}");
                        Line($"mad.wide.u32 {place}, {within}, {4 * size}, {memory.Address}");
                        return memory with { Type = element, Address = place };
                    case Place.Registers registers: return new Place.Chosen(element, registers.Parts, at);
                    default: throw new NotSupportedException("An array of arrays in registers.");
                }
            }

            default:
                var made = Evaluate(expr, scope);
                return new Place.Registers(made.Type, made.Parts);
        }
    }

    static Place Part(Place of, KernelType type, int first) => of switch
    {
        Place.Registers registers => new Place.Registers(type, [.. registers.Parts.Skip(first).Take(type.Leaves.Count)]),
        Place.Memory memory => memory with { Type = type, Offset = memory.Offset + first },
        Place.Chosen chosen => new Place.Chosen(type, [.. chosen.Parts.Chunk(chosen.Type.Leaves.Count).SelectMany(p => p.Skip(first).Take(type.Leaves.Count))], chosen.Index),
        _ => throw new NotSupportedException(of.GetType().Name),
    };

    static (KernelType Type, int First) FieldOf(KernelType type, string name)
    {
        if (type is KernelType.Vector) return (KernelType.Unsigned, "xyzw".IndexOf(name[0]));
        var first = 0;
        foreach (var field in ((KernelType.Struct)type).Fields)
        {
            if (field.Name == name) return (field.Type, first);
            first += field.Type.Leaves.Count;
        }

        throw new NotSupportedException($"A kernel uses the field {name}, which {type} does not have.");
    }

    static Value As(Value value, KernelType? type) => type is not null && value.Type == KernelType.Plain && type is KernelType.Number ? value with { Type = type } : value;

    Value Evaluate(KernelExpr expr, Scope scope, KernelType? wanted = null) => As(Evaluated(expr, scope), wanted);

    Value Evaluated(KernelExpr expr, Scope scope)
    {
        switch (expr)
        {
            case KernelExpr.Literal literal:
                return new(literal.Type, [IsTruth(literal.Type) ? TruthOf(literal.Value != 0) : Constant(literal.Value, literal.Type == KernelType.Signed)]);

            case KernelExpr.Name name when scope.Find(name.Text) is null && kernel.Constants.TryGetValue(name.Text, out var constant): return Evaluated(constant, global);

            case KernelExpr.Field { Text.Length: > 1 } swizzle when PlaceOf(swizzle.Of, scope) is { Type: KernelType.Vector } of && swizzle.Text.All(c => "xyzw".Contains(c)):
                var from = Load(of);
                return new(new KernelType.Vector(swizzle.Text.Length), [.. swizzle.Text.Select(c => from.Parts["xyzw".IndexOf(c)])]);

            case KernelExpr.Name or KernelExpr.Field or KernelExpr.Index: return Load(PlaceOf(expr, scope));

            case KernelExpr.Unary unary:
            {
                var value = Evaluated(unary.Value, scope);
                return new(value.Type, [.. value.Parts.Select(part =>
                {
                    var result = IsTruth(value.Type) ? Truth() : Word();
                    Line(unary.Operator switch
                    {
                        '!' => $"not.pred {result}, {part}",
                        '~' => $"not.b32 {result}, {part}",
                        _ => $"neg.s32 {result}, {part}",
                    });
                    return result;
                })]);
            }

            case KernelExpr.Binary { Operator: "&&" or "||" } both when CanWait(both.Right):
            {
                // The right side has an effect, and may have it only if it is needed.
                var (result, end) = (Truth(), Label());
                Move(result, Evaluate(both.Left, scope).Parts[0], true);
                Line($"@{(both.Operator == "&&" ? "!" : "")}{result} bra {end}");
                Move(result, Evaluate(both.Right, scope).Parts[0], true);
                At(end);
                return new(KernelType.Truth, [result]);
            }

            case KernelExpr.Binary binary:
            {
                // What the left side read must not change while the right side is found.
                var left = Evaluated(binary.Left, scope);
                if (CanWait(binary.Right)) left = Kept(left);
                return Operate(binary.Operator, left, Evaluated(binary.Right, scope));
            }

            case KernelExpr.Call call: return Call(call, scope);
            default: throw new NotSupportedException(expr.GetType().Name);
        }
    }

    /// <summary>Whether an expression calls a function of the kernel or changes something.</summary>
    bool CanWait(KernelExpr expr) => expr switch
    {
        KernelExpr.Call call => kernel.Functions.ContainsKey(call.Function) || (call.Function.StartsWith("atomic", StringComparison.Ordinal) && call.Function != "atomicLoad") || call.Arguments.Any(CanWait),
        KernelExpr.Binary binary => CanWait(binary.Left) || CanWait(binary.Right),
        KernelExpr.Unary unary => CanWait(unary.Value),
        KernelExpr.Field field => CanWait(field.Of),
        KernelExpr.Index index => CanWait(index.Of) || CanWait(index.At),
        _ => false,
    };

    Value Operate(string operation, Value left, Value right)
    {
        // A vector and a number together are done number by number.
        var type = left.Type is KernelType.Vector ? left.Type : right.Type is KernelType.Vector ? right.Type : operation is "<<" or ">>" || left.Type != KernelType.Plain ? left.Type : right.Type;
        var isCompared = operation is "==" or "!=" or "<" or "<=" or ">" or ">=";
        var suffix = type == KernelType.Signed || type == KernelType.Plain ? "s32" : "u32";
        var parts = Enumerable.Range(0, type.Leaves.Count).Select(i =>
        {
            var (a, b) = (left.Parts[left.Parts.Count == 1 ? 0 : i], right.Parts[right.Parts.Count == 1 ? 0 : i]);
            var result = isCompared || IsTruth(type) ? Truth() : Word();
            if (IsTruth(type))
            {
                if (operation is "==")
                {
                    var differs = Truth();
                    Line($"xor.pred {differs}, {a}, {b}");
                    Line($"not.pred {result}, {differs}");
                }
                else
                {
                    Line($"{(operation switch { "&" or "&&" => "and", "|" or "||" => "or", _ => "xor" })}.pred {result}, {a}, {b}");
                }

                return result;
            }

            if (operation is "<<" or ">>" && b.StartsWith('%'))
            {
                var count = Word();
                Line($"and.b32 {count}, {b}, 31");
                b = count;
            }

            Line(operation switch
            {
                "+" => $"add.{suffix} {result}, {a}, {b}",
                "-" => $"sub.{suffix} {result}, {a}, {b}",
                "*" => $"mul.lo.{suffix} {result}, {a}, {b}",
                "/" => $"div.{suffix} {result}, {a}, {b}",
                "%" => $"rem.{suffix} {result}, {a}, {b}",
                "&" => $"and.b32 {result}, {a}, {b}",
                "|" => $"or.b32 {result}, {a}, {b}",
                "^" => $"xor.b32 {result}, {a}, {b}",
                "<<" => $"shl.b32 {result}, {a}, {b}",
                ">>" => $"shr.{suffix} {result}, {a}, {b}",
                _ => $"setp.{operation switch { "==" => "eq", "!=" => "ne", "<" => "lt", "<=" => "le", ">" => "gt", _ => "ge" }}.{suffix} {result}, {a}, {b}",
            });
            return result;
        }).ToList();
        return new(isCompared ? KernelType.Truth : type, parts);
    }

    Value Call(KernelExpr.Call call, Scope scope)
    {
        if (kernel.Functions.TryGetValue(call.Function, out var function)) return Call(function, call, scope);
        if (call.Function.StartsWith("atomic", StringComparison.Ordinal)) return Change(call, scope);
        switch (call.Function)
        {
            case "workgroupBarrier" or "storageBarrier":
                Line("membar.gl");
                if (kernel.GroupSize > 1) Line("bar.sync 0");
                return new(KernelType.Truth, []);

            case "any" or "all":
                return new(KernelType.Truth, [Evaluate(call.Arguments[0], scope).Parts.Aggregate((a, b) =>
                {
                    var both = Truth();
                    Line($"{(call.Function == "any" ? "or" : "and")}.pred {both}, {a}, {b}");
                    return both;
                })]);

            case "workgroupUniformLoad":
            {
                if (kernel.GroupSize > 1) Line("bar.sync 0");
                var same = Load(PlaceOf(call.Arguments[0], scope), isAtomic: true);
                if (kernel.GroupSize > 1) Line("bar.sync 0");
                return same;
            }

            case "":
            {
                // A new value from its parts, from one number for all of them, or a number from another.
                var leaves = call.Type!.Leaves;
                var given = call.Arguments.SelectMany(a => Evaluate(a, scope) is var value ? value.Parts.Zip(value.Type.Leaves, (p, t) => (Part: p, Type: t)) : []).ToList();
                if (given.Count == 0) return Zero(call.Type);
                if (call.Type is KernelType.Number to && !IsTruth(to) && IsTruth(given[0].Type)) return new(to, [Whole(given[0].Part, true)]);
                return new(call.Type, [.. leaves.Select((_, i) => given[given.Count == 1 ? 0 : i].Part)]);
            }

            case "bitcast": return Evaluate(call.Arguments[0], scope) with { Type = call.Type! };

            case "select":
            {
                var (ifFalse, ifTrue) = (Evaluate(call.Arguments[0], scope), Evaluate(call.Arguments[1], scope));
                var condition = Evaluate(call.Arguments[2], scope).Parts[0];
                var type = ifFalse.Type == KernelType.Plain ? ifTrue.Type : ifFalse.Type;
                return new(type, [.. type.Leaves.Select((leaf, i) =>
                {
                    var result = IsTruth(leaf) ? Truth() : Word();
                    Select(result, ifTrue.Parts[i], ifFalse.Parts[i], condition, IsTruth(leaf));
                    return result;
                })]);
            }

            case "min" or "max":
            {
                var (a, b, result) = (Evaluate(call.Arguments[0], scope), Evaluate(call.Arguments[1], scope), Word());
                var type = a.Type == KernelType.Plain ? b.Type : a.Type;
                Line($"{call.Function}.{(type == KernelType.Signed ? "s32" : "u32")} {result}, {a.Parts[0]}, {b.Parts[0]}");
                return new(type, [result]);
            }

            case "countOneBits" or "countLeadingZeros" or "countTrailingZeros" or "firstTrailingBit":
            {
                var (value, result) = (Evaluate(call.Arguments[0], scope), Word());
                var part = value.Parts[0];
                if (call.Function is "countTrailingZeros" or "firstTrailingBit")
                {
                    var turned = Word();
                    Line($"brev.b32 {turned}, {part}");
                    part = turned;
                }

                Line($"{(call.Function == "countOneBits" ? "popc" : "clz")}.b32 {result}, {part}");
                if (call.Function != "firstTrailingBit") return new(value.Type, [result]);

                // Without any bit the answer is all ones.
                var isNone = Truth();
                Line($"setp.eq.u32 {isNone}, {part}, 0");
                Line($"selp.b32 {result}, -1, {result}, {isNone}");
                return new(value.Type, [result]);
            }

            case "extractBits":
            {
                var (value, result) = (Evaluate(call.Arguments[0], scope), Word());
                Line($"bfe.{(value.Type == KernelType.Signed ? "s32" : "u32")} {result}, {value.Parts[0]}, {Evaluate(call.Arguments[1], scope).Parts[0]}, {Evaluate(call.Arguments[2], scope).Parts[0]}");
                return new(value.Type, [result]);
            }

            default: throw new NotSupportedException($"The CUDA back end does not have {call.Function}.");
        }
    }

    static readonly KernelType.Struct Swapped = new("Swapped", [("old_value", KernelType.Unsigned), ("exchanged", KernelType.Truth)]);

    Value Change(KernelExpr.Call call, Scope scope)
    {
        var place = PlaceOf(call.Arguments[0], scope);
        if (call.Function == "atomicLoad") return Load(place, isAtomic: true);
        var memory = (Place.Memory)place;
        var values = call.Arguments.Skip(1).Select(a => Evaluate(a, scope, place.Type).Parts[0]).ToList();
        if (call.Function == "atomicStore")
        {
            Line($"st.volatile.{memory.Space}.b32 {Address(memory, 0)}, {values[0]}");
            return new(KernelType.Truth, []);
        }

        var result = Word();
        if (call.Function == "atomicCompareExchangeWeak")
        {
            var isSwapped = Truth();
            Line($"atom.{memory.Space}.cas.b32 {result}, {Address(memory, 0)}, {values[0]}, {values[1]}");
            Line($"setp.eq.u32 {isSwapped}, {result}, {values[0]}");
            return new(Swapped, [result, isSwapped]);
        }

        if (call.Function == "atomicSub")
        {
            var negative = Word();
            Line($"neg.s32 {negative}, {values[0]}");
            values[0] = negative;
        }

        Line($"atom.{memory.Space}.{call.Function switch
        {
            "atomicAdd" or "atomicSub" => "add.u32",
            "atomicMax" => "max.u32",
            "atomicMin" => "min.u32",
            "atomicOr" => "or.b32",
            "atomicAnd" => "and.b32",
            "atomicExchange" => "exch.b32",
            _ => throw new NotSupportedException($"The CUDA back end does not have {call.Function}."),
        }} {result}, {Address(memory, 0)}, {values[0]}");
        return new(place.Type, [result]);
    }

    Value Call(KernelFunction function, KernelExpr.Call call, Scope scope)
    {
        var inner = new Scope(global);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var (name, type) = function.Parameters[i];
            var value = Kept(Evaluate(call.Arguments[i], scope, type)) with { Type = type };
            if (type is KernelType.Array)
            {
                var array = NewVariable(type);
                Store(array, value);
                inner.Add(name, array);
            }
            else
            {
                inner.Add(name, value);
            }
        }

        var before = returning;
        var (outerBreaks, outerContinues) = (breaks.Count, continues.Count);
        var result = function.Result is null ? null : new Place.Registers(function.Result, [.. function.Result.Leaves.Select(l => IsTruth(l) ? Truth() : Word())]);
        returning = (result, Label());
        Write(function.Body, inner);
        At(returning.End);
        returning = before;
        System.Diagnostics.Debug.Assert(breaks.Count == outerBreaks && continues.Count == outerContinues);
        return result is null ? new(KernelType.Truth, []) : new(result.Type, result.Parts);
    }
}
