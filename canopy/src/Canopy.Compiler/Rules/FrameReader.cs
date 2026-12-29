using System.Text;

namespace Canopy.Compiler.Rules;

/// <summary>What fillers of each role have, by the names that frames have for it.</summary>
static class Roles
{
    /// <summary>
    /// What A to F are for each role, then what its texts are, and then what may be so of it. A number may be a column that gets a name, or whose
    /// size gets one too ("sized"), or that of a row count ("rows"). The index of a filler has the name of its role.
    /// </summary>
    static (string Numbers, string Texts, string Traits) Of(Role role) => role switch
    {
        Role.Apply => ("rows rows", "", "stops, prepares, asks"),
        Role.Stream => ("", "", "prepares, asks, finds"),
        Role.Along => ("", "", "prepares"),
        Role.Ahead => ("column starts, column members", "", ""),
        Role.Direct => ("column starts, column members", "", ""),
        Role.Parts => ("column numbers", "", "counts"),
        Role.Climb => ("column link, column done", "", ""),
        Role.Ascend => ("column link, column waits, column start, column members", "", ""),
        Role.Rise => ("column link, column words, number begin", "combined, next, going, own", ""),
        Role.Function => ("", "", "writes, several"),
        Role.Sizes or Role.Emplace or Role.Compact => ("rows rows", "", ""),
        Role.Stage => ("rows rows, column made", "", "counts"),
        Role.Chain => ("column next, sized heads", "hash", ""),
        Role.Links => ("", "from, to, first, least, most", ""),
        Role.Count => ("rows all, column numbers, number tables", "", ""),
        Role.Begin => ("rows all, column changed", "", ""),
        Role.Push => ("column changed", "", ""),
        Role.Spread => ("number facts, number passing", "", ""),
        Role.Folding or Role.Carrying or Role.Finishing => ("rows rows, number states, number threads, number words, number group", "first, moved, made", ""),
        Role.Advance => ("number stage, number record, number uses, number sources", "", "begins, goes, gives"),
        Role.Adding or Role.Claiming or Role.Placing => ("number record, number facts", "first, count, others", ""),
        Role.Flow => ("column control, number facts, number sources, number uses, number begun, number rules", "room, size, numbers, usual", "counts, awaits, improves"),
        Role.Part => ("rows rows", "", ""),
        Role.Fact => ("column known, column words, rows rows, column next, column other", "", "awaited, valued, least"),
        Role.Use => ("column start, column members, number target, number to", "", "own, marks, itself"),
        Role.Result => ("", "", "writes, stacked"),
        Role.Write => ("number column", "", ""),
        Role.State => ("column known", "first, next", ""),
        Role.Given or Role.Parameter or Role.Found or Role.Passed => ("", "text", ""),
        Role.Set => ("number grown, sized slots_of", "", ""),
        Role.Held => ("column column, number register", "", ""),
        Role.Cleared or Role.Kept or Role.Live => ("column column", "", ""),
        Role.Listed => ("number given, column start, column column", "", ""),
        Role.Case => ("", "at, which", "many"),
        Role.Total => ("number offset", "moved, made", ""),
        Role.Library => ("", "text, shared", ""),
        Role.Counted => ("number script, number by", "", ""),
        Role.Bounded => ("sized column", "", ""),
        Role.Delayed => ("sized column, number by", "", "itself"),
        Role.Grown => ("sized slots_of, column index, sized ready, column first, column count_of, column follower", "one, two, depth, deepest", "keyed, hashed, placed, paired, listed, nested, awaited"),
        Role.Index => ("column next, sized heads", "hash", ""),
        Role.Word or Role.Other => ("column column, number register", "", ""),
        Role.Source => ("number first_use, rows rows", "", "stated"),
        Role.Task => ("number label, number next, column after", "", "begins, lists, goes, shared, follows, leads"),
        Role.Array => ("", "name", ""),
        Role.Renamed => ("number name, number like", "", ""),
        Role.Branch => ("number label, number next, column after, number below", "", "shared, follows, leads, opens, turns, closes, alone"),
        Role.Better => ("column value, number given, column pending, sized list", "type", "awaited, least"),
        Role.Step => ("number label, number next, column after, number met", "", "begins, lists, goes"),
        Role.Wait or Role.Table => ("column ready, number below, column pending, column list", "", "opens, turns, closes, alone, listed"),
        Role.Told => ("number name, column column, sized length", "", "checked"),
        _ => ("", "", ""),
    };

    /// <summary>Whether a role has those of another, or else they are the kernel's. A lookup in a table is one of its kernel's bodies, so it has no names of its own.</summary>
    public static bool Has(Role outer, Role inner) => ((inner is Role.Name or Role.Size) && outer != Role.Direct) || (outer, inner) is (Role.Fact, Role.Use) or (Role.Result, Role.Write) or (Role.Start, Role.Given)
        or (Role.Function, Role.Result or Role.Parameter or Role.Body) or (Role.Set, Role.Held) or (Role.Grown, Role.Word or Role.Other or Role.Held or Role.Index or Role.Found or Role.Better) or (Role.Task, Role.Found or Role.Passed) or (Role.Branch, Role.Told);

    static string[] Split(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static readonly IReadOnlyList<IReadOnlyDictionary<string, (Filling Filling, int Field)>> fields = [.. Enum.GetValues<Role>().Select(Read)];

    /// <summary>What a name stands for: how it is written, and which field it is.</summary>
    public static IReadOnlyDictionary<string, (Filling Filling, int Field)> FieldsOf(Role role) => fields[(int)role];

    static IReadOnlyDictionary<string, (Filling, int)> Read(Role role)
    {
        var (numbers, texts, _) = Of(role);
        var result = new Dictionary<string, (Filling, int)>();
        if (role != Role.None) result.Add(role.ToString().ToLowerInvariant(), (Filling.Number, Index));
        foreach (var (number, field) in Split(numbers).Index())
            result[field.Split(' ')[1]] = (field.Split(' ')[0] switch { "number" => Filling.Number, "rows" => Filling.Rows, _ => Filling.Column }, number);
        foreach (var (number, field) in Split(texts).Index()) result[field] = (Filling.Text, number);
        return result;
    }

    /// <summary>The field that says which of its role a filler is.</summary>
    public const int Index = 6;

    static readonly IReadOnlyList<int> columns = [.. Enum.GetValues<Role>().Select(role => Split(Of(role).Numbers).Select((f, i) => f.Split(' ')[0] switch { "column" => 1 << i, "sized" => 1 << i | 1 << (i + Index), _ => 0 }).Sum())];

    /// <summary>A bit for each of A to F that is a column, and further on one for those whose size has a name.</summary>
    public static int ColumnsOf(Role role) => columns[(int)role];

    /// <summary>Whether fillers of a role have a kind.</summary>
    public static bool HasKind(Role role) => role is Role.State or Role.Given or Role.Parameter or Role.Result or Role.Cleared or Role.Kept or Role.Delayed or Role.Total or Role.Register or Role.Held;

    /// <summary>Whether something of a role can have a trait. What is so of its kind, and whether it is the first, can be so of all that kernels have, and any kernel can be atomic.</summary>
    public static bool MayBe(Role role, string trait) => trait == "first" ? role >= Role.Body : trait == "atomic" ? role is > Role.None and < Role.Body : trait is "truth" or "wide" ? HasKind(role) : Split(Of(role).Traits).Contains(trait);
}

/// <summary>A place of a frame, before it is in a table.</summary>
sealed record ReadSpot(string Text, Filling Filling, int Depth, Role Outer, Role Inner, bool IsOfKernel, int Section, int Step, int Level, int Field, long Mask, long Value);

/// <summary>
/// Reads frames. A place is a word between two paragraph signs:
/// <list type="bullet">
/// <item><c>for role</c> repeats what follows it for each filler with that role, and <c>if trait</c> has it there only if that holds, up to <c>end</c>.
/// <c>unless</c> and <c>else</c> say the opposite.</item>
/// <item><c>lines</c> is what the body that is repeated does, and <c>lines role</c> what the only one with that role does. <c>before</c> and <c>after</c> are what it has around all rows.</item>
/// <item><c>names</c> and <c>sizes</c> give columns their names, and <c>find names</c> and <c>find sizes</c> find what they stand for.</item>
/// <item>Any other is a value of what is repeated, or else of the kernel, as <see cref="Roles"/> names them. After <c>#</c> it is the number itself, and after <c>stored</c>, <c>size</c> or <c>pointer</c> how that column is stored, how many values it has, and the type of what points to it.
/// The name of a role is the number of the one that is repeated.</item>
/// </list>
/// A line that has nothing but words that write nothing is not there, and neither is anything else of a line of lines.
/// </summary>
static class FrameReader
{
    /// <summary>A frame that is asked for: the kernel that it is for, its text, and how deep all of it is in blocks.</summary>
    public readonly record struct Asked(Role Kernel, string Text, int Depth);

    static long CodeOf(string word) => word.Select((letter, i) => (letter == '_' ? 27L : letter & 31L) << (5 * i)).Sum();

    /// <summary>What words mean, which is the same for every frame.</summary>
    static readonly IReadOnlyList<FrameTerm> terms =
    [
        .. Enum.GetValues<FrameWord>().Skip(1).Select(w => new FrameTerm(TermKind.Word, Role.None, CodeOf(Lower(w)), default, (int)w)),
        .. Enum.GetValues<Role>().Skip(1).Select(r => new FrameTerm(TermKind.Role, Role.None, CodeOf(Lower(r)), default, (int)r)),
        .. Enum.GetValues<Role>().Skip(1).SelectMany(role => Roles.FieldsOf(role).Select(f => new FrameTerm(TermKind.Field, role, CodeOf(f.Key), f.Value.Filling, f.Value.Field))),
        .. Enum.GetValues<Role>().Where(Roles.HasKind).Select(role => new FrameTerm(TermKind.Field, role, CodeOf("kind"), Filling.Kind, 0)),
        .. Enum.GetValues<Role>().Where(r => r is > Role.None and < Role.Body).SelectMany(role => ((string, Filling)[])[("slots", Filling.Slots), ("number", Filling.Kernel)], (role, word) => (role, word))
            .Where(p => !Roles.FieldsOf(p.role).ContainsKey(p.word.Item1)).Select(p => new FrameTerm(TermKind.Field, p.role, CodeOf(p.word.Item1), p.word.Item2, Roles.Index)),
        .. Enum.GetValues<Role>().Skip(1).SelectMany(_ => Enum.GetNames<Traits>().Skip(1), (role, trait) => (role, trait: trait.ToLowerInvariant())).Where(p => Roles.MayBe(p.role, p.trait))
            .Select(p => new FrameTerm(TermKind.Trait, p.role, CodeOf(p.trait), default, System.Numerics.BitOperations.TrailingZeroCount((int)Enum.Parse<Traits>(p.trait, ignoreCase: true)))),
    ];

    static string Lower(object word) => word.ToString()!.ToLowerInvariant();

    /// <summary>The places of each frame, in their order.</summary>
    public static IReadOnlyList<IReadOnlyList<ReadSpot>> Read(IReadOnlyList<Asked> frames)
    {
        var input = new FrameFinding.Input();
        var texts = frames.Select(f => Encoding.UTF8.GetBytes("\n" + string.Join('\n', f.Text.Replace("\r", "").TrimEnd('\n').Split('\n').Select(l => l.Length == 0 ? l : new string(' ', 4 * f.Depth) + l)).Replace('§', (char)FrameReading.Sign) + "\n")).ToList();
        var depths = input.LevelNumber.AddRange([.. Enumerable.Range(0, 12).Select(i => new LevelNumber(i))]);
        for (var i = 0; i < frames.Count; i++) input.FrameText.Add(new(frames[i].Kernel, input.Bytes.AddRange(texts[i]), depths));
        input.FrameTerm.AddRange([.. terms]);
        var result = OwnRules.Finish(options => FrameFinding.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        foreach (var fault in output.FrameFault)
            throw new FormatException($"The frame of {frames[fault.In.Index].Kernel} has a word without a meaning, or a block without an end: {Encoding.UTF8.GetString(texts[fault.In.Index], fault.From + 1, fault.To - fault.From - 1)}");
        var spots = output.FoundSpot.ToLookup(s => s.In.Index);
        return [.. frames.Select((_, i) => (IReadOnlyList<ReadSpot>)[.. spots[i].Select(s => new ReadSpot(
            Encoding.UTF8.GetString(texts[i], s.From, s.Count), s.Filling, s.Depth, s.Outer, s.Inner, s.Inner != Role.None && !Roles.Has(s.Outer, s.Inner), s.Section, s.Step, s.Level, s.Field, s.Mask, s.Value))])];
    }
}
