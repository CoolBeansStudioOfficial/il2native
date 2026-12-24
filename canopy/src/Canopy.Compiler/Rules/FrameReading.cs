namespace Canopy.Compiler.Rules;

// Reads frames: finds the words between signs, what blocks they are in, whose value each stands for, and what text is before it.

/// <summary>A frame as it is written, with one byte for each sign and the end of a line before it, and the kernel that it is for.</summary>
/// <param name="Depths">A number for each depth that blocks may have.</param>
[Table] public readonly partial record struct FrameText(Role Kernel, Range<byte> Text, Range<LevelNumber> Depths);

/// <summary>What a word can be.</summary>
public enum TermKind
{
    /// <summary>A word of the language of frames. Its number is a <see cref="FrameWord"/>.</summary>
    Word,

    /// <summary>The name of a role, a value that a role has, and what may be so of it.</summary>
    Role, Field, Trait,
}

public enum FrameWord { Other, For, If, Unless, Else, End, Names, Sizes, Find, Lines, Before, After, Stored, Size, Pointer, Place }

/// <summary>A word that means something.</summary>
/// <param name="Of">For a value or a trait: the role that has it.</param>
/// <param name="Code">Its letters as one number.</param>
/// <param name="Number">The word, the role, the number of the value or that of the trait's bit.</param>
[Table] public readonly partial record struct FrameTerm(TermKind Kind, Role Of, long Code, Filling Filling, int Number);

[Table] public readonly partial record struct LevelNumber(int Number);

/// <summary>A sign or the end of a line.</summary>
[Fact(Combine.Any)] public readonly partial record struct FrameEvent(Ref<FrameText> In, int At, bool IsLine);

/// <summary>How many signs come before one, and how many lines have ended.</summary>
[Fact(Combine.Only)] public readonly partial record struct SignsBefore(Ref<FrameEvent> Event, long Count);

[Fact(Combine.Only)] public readonly partial record struct LinesBefore(Ref<FrameEvent> Event, long Count);

/// <summary>A word between two signs, with them.</summary>
/// <param name="Line">The number of the line's end after it, among those of all frames.</param>
[Fact(Combine.Any)] public readonly partial record struct FramePlace(Ref<FrameText> In, int From, int To, long Line);

[Fact(Combine.Only)] public readonly partial record struct PlaceNumber(Ref<FramePlace> Place, int Number);

[Fact(Combine.Max)] public readonly partial record struct LastWord(Ref<FrameText> In, Ref<FramePlace> Place);

/// <summary>The words after and before one, in the same frame.</summary>
[Fact(Combine.Only)] public readonly partial record struct PlaceAfter(Ref<FramePlace> Place, Ref<FramePlace> Next);

[Fact(Combine.Only)] public readonly partial record struct PlaceBefore(Ref<FramePlace> Place, Ref<FramePlace> Previous);

/// <summary>Where a word has a space, and the letters before and after it as numbers.</summary>
[Fact(Combine.Min)] public readonly partial record struct SpaceIn(Ref<FramePlace> Place, int At);

[Fact(Combine.Sum)] public readonly partial record struct FirstCode(Ref<FramePlace> Place, long Code);

[Fact(Combine.Sum)] public readonly partial record struct SecondCode(Ref<FramePlace> Place, long Code);

/// <summary>Which word of the language it is, if it is one.</summary>
[Fact(Combine.Max)] public readonly partial record struct WordOf(Ref<FramePlace> Place, int Word);

/// <summary>That a line has something besides words that write nothing by themselves.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasMore(Ref<FrameEvent> LineEnd);

/// <summary>That a line is there only for its words. What is around them is not written.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSilentLine(Ref<FramePlace> Place);

/// <summary>The ends of lines before and after a word.</summary>
[Fact(Combine.Only)] public readonly partial record struct EndBefore(Ref<FramePlace> Place, Ref<FrameEvent> Line);

[Fact(Combine.Only)] public readonly partial record struct EndAfter(Ref<FramePlace> Place, Ref<FrameEvent> Line);

/// <summary>In how many blocks a word is, itself not counted.</summary>
[Fact(Combine.Only)] public readonly partial record struct BlocksAround(Ref<FramePlace> Place, long Count);

/// <summary>The words that begin the blocks that one is in.</summary>
[Fact(Combine.Max)] public readonly partial record struct BlockAt(Ref<FramePlace> Place, int Level, Ref<FramePlace> Begin);

/// <summary>Where the other side of a condition begins.</summary>
[Fact(Combine.Min)] public readonly partial record struct OtherSide(Ref<FramePlace> Begin, int From);

/// <summary>The outermost repetition that a word is in, and the innermost.</summary>
[Fact(Combine.Min)] public readonly partial record struct OuterLoop(Ref<FramePlace> Place, Ref<FramePlace> Begin);

[Fact(Combine.Max)] public readonly partial record struct InnerLoop(Ref<FramePlace> Place, Ref<FramePlace> Begin);

[Fact(Combine.Sum)] public readonly partial record struct LoopCount(Ref<FramePlace> Place, int Count);

/// <summary>The role that a word names after its space.</summary>
[Fact(Combine.Max)] public readonly partial record struct RoleNamed(Ref<FramePlace> Place, int Role);

/// <summary>Whose value a word can mean: the kernel's, or that of what is repeated.</summary>
[Fact(Combine.Any)] public readonly partial record struct RoleAt(Ref<FramePlace> Place, int Level, Role Role);

/// <summary>The innermost level that has what a word says, and what that is.</summary>
[Fact(Combine.Max)] public readonly partial record struct FoundAt(Ref<FramePlace> Place, int Level);

[Fact(Combine.Max)] public readonly partial record struct Means(Ref<FramePlace> Place, Ref<FrameTerm> FrameTerm);

/// <summary>Which traits have to hold around a word or must not, and which of these have to.</summary>
[Fact(Combine.Sum)] public readonly partial record struct AskedAround(Ref<FramePlace> Place, long Mask);

[Fact(Combine.Sum)] public readonly partial record struct HoldAround(Ref<FramePlace> Place, long Value);

/// <summary>A place of a frame, with where the text before it is. What repeats together has the place of the word that repeats it as its section or step.</summary>
/// <param name="Order">Twice where it is, and one more for what comes after the text there.</param>
[Fact(Combine.Any)] public readonly partial record struct FoundSpot(
    Ref<FrameText> In, int Order, int From, int Count, Filling Filling, int Depth, Role Outer, Role Inner, int Section, int Step, int Level, int Field, long Mask, long Value);

/// <summary>A word that means nothing where it is, a repetition that is too deep, or blocks that do not end.</summary>
[Fact(Combine.Any)] public readonly partial record struct FrameFault(Ref<FrameText> In, int From, int To);

[Stage(Reads = [typeof(FrameText), typeof(FrameTerm), typeof(LevelNumber), typeof(byte)])]
public static class FrameReading
{
    /// <summary>What stands for a sign in the text.</summary>
    public const byte Sign = 1;

    const byte NewLine = 10, Space = 32, Hash = 35, Underscore = 95;

    // Lines and words.

    [Rule]
    static Facts<FrameEvent> Events(Table<FrameText> frames) =>
        from frame in frames.Rows from letter in frame.Text.Rows where letter.Value is Sign or NewLine select new FrameEvent(frame, frame.Text.IndexOf(letter) ?? 0, letter.Value == NewLine);

    [Rule] static Facts<SignsBefore> Signs(Table<FrameEvent> events) => from one in (from e in events.Rows orderby e select e).RunningTotal(e => e.IsLine ? 0 : 1) select new SignsBefore(one.Row, one.Before);

    [Rule] static Facts<LinesBefore> Lines(Table<FrameEvent> events) => from one in (from e in events.Rows orderby e select e).RunningTotal(e => e.IsLine ? 1 : 0) select new LinesBefore(one.Row, one.Before);

    [Rule]
    static Facts<FramePlace> Places(Table<FrameEvent> events) =>
        from begin in events.Rows
        where !begin.IsLine && ((begin.SignsBefore ?? 0) & 1) == 0
        join end in events.Rows on new { begin.In, Signs = (begin.SignsBefore ?? 0) + 1, IsLine = false } equals new { end.In, Signs = end.SignsBefore ?? 0, end.IsLine }
        select new FramePlace(begin.In, begin.At, end.At, begin.LinesBefore ?? 0);

    [Rule] static Facts<PlaceNumber> Numbers(Table<FramePlace> places) => from one in (from place in places.Rows orderby place select place).Number() select new PlaceNumber(one.Row, one.Position);

    [Rule]
    static Facts<EndBefore> Before(Table<FramePlace> places, Table<FrameEvent> events) =>
        from place in places.Rows join end in events.Rows on new { Line = place.Line - 1, IsLine = true } equals new { Line = end.LinesBefore ?? 0, end.IsLine } select new EndBefore(place, end);

    [Rule]
    static Facts<EndAfter> After(Table<FramePlace> places, Table<FrameEvent> events) =>
        from place in places.Rows join end in events.Rows on new { place.Line, IsLine = true } equals new { Line = end.LinesBefore ?? 0, end.IsLine } select new EndAfter(place, end);

    // Letters. Words have no more than ten, so all of one fit into a number.

    static Range<byte> TextOf(Ref<FramePlace> place) => place.In.Text.Part(place.From + 1, place.To - place.From - 1);

    [Rule]
    static Facts<SpaceIn> Spaces(Table<FramePlace> places) =>
        from place in places.Rows from letter in TextOf(place).Rows where letter.Value == Space select new SpaceIn(place, TextOf(place).IndexOf(letter) ?? 0);

    static long Coded(byte letter, int at) => at is < 0 or > 11 ? 0 : (letter == Underscore ? 27L : letter & 31L) << (5 * at);

    static bool IsHash(Ref<FramePlace> place) => place.In.Text.At(place.From + 1) is { } first && first.Value == Hash;

    // Before a word there may be a sign that its number is meant.
    [Rule]
    static Facts<FirstCode> First(Table<FramePlace> places) =>
        from place in places.Rows
        from letter in TextOf(place).Rows
        let at = TextOf(place).IndexOf(letter) ?? 0
        where letter.Value != Hash && at < (place.SpaceIn ?? 1000)
        select new FirstCode(place, Coded(letter.Value, IsHash(place) ? at - 1 : at));

    [Rule]
    static Facts<SecondCode> Second(Table<FramePlace> places) =>
        from place in places.Rows
        from space in place.SpaceIn
        from letter in TextOf(place).Rows
        let at = TextOf(place).IndexOf(letter) ?? 0
        where at > space
        select new SecondCode(place, Coded(letter.Value, at - space - 1));

    // Some words are values if nothing follows them, and others only then are words of the language.
    static bool IsWord(FrameWord word, bool hasSecond) => word switch
    {
        FrameWord.Lines => true,
        FrameWord.Else or FrameWord.End or FrameWord.Names or FrameWord.Sizes => !hasSecond,
        _ => hasSecond,
    };

    [Rule]
    static Facts<WordOf> Words(Table<FramePlace> places, Table<FrameTerm> terms) =>
        from place in places.Rows
        join term in terms.Rows on new { Kind = TermKind.Word, Code = place.FirstCode } equals new { term.Kind, term.Code }
        where !IsHash(place) && IsWord((FrameWord)term.Number, place.SpaceIn is not null)
        select new WordOf(place, term.Number);

    static FrameWord Word(Ref<FramePlace> place) => (FrameWord)(place.WordOf ?? 0);

    static bool IsBlock(FrameWord word) => word is FrameWord.For or FrameWord.If or FrameWord.Unless;

    /// <summary>Whether a word stands for whole lines.</summary>
    static bool IsLines(FrameWord word) => word is FrameWord.Lines or FrameWord.Before or FrameWord.After or FrameWord.Names or FrameWord.Sizes or FrameWord.Find;

    static bool IsSilent(FrameWord word) => IsBlock(word) || word is FrameWord.Else or FrameWord.End;

    [Rule] static Facts<HasMore> Writing(Table<FramePlace> places) => from place in places.Rows where !IsSilent(Word(place)) && !IsLines(Word(place)) from end in place.EndAfter select new HasMore(end);

    [Rule]
    static Facts<PlaceAfter> Following(Table<FramePlace> places) =>
        from place in places.Rows
        join next in places.Rows on new { place.In, Number = (place.PlaceNumber ?? 0) + 1 } equals new { next.In, Number = next.PlaceNumber ?? 0 }
        select new PlaceAfter(place, next);

    [Rule] static Facts<PlaceBefore> Preceding(Table<PlaceAfter> all) => from one in all select new PlaceBefore(one.Next, one.Place);

    /// <summary>Whether the next word is on the same line.</summary>
    static bool IsFollowed(Ref<FramePlace> place) => place.PlaceAfter is { } next && next.Line == place.Line;

    static int EndOfLine(Ref<FramePlace> place) => place.EndAfter is { } end ? end.At : place.To;

    static int BeginOfLine(Ref<FramePlace> place) => place.EndBefore is { } end ? end.At + 1 : 0;

    [Rule]
    static Facts<HasMore> TextAfter(Table<FramePlace> places) =>
        from place in places.Rows
        from end in place.EndAfter
        from letter in place.In.Text.Part(place.To + 1, (IsFollowed(place) && place.PlaceAfter is { } next ? next.From : end.At) - place.To - 1).Rows
        where letter.Value != Space
        select new HasMore(end);

    [Rule]
    static Facts<HasMore> TextBefore(Table<FramePlace> places) =>
        from place in places.Rows
        where !(place.PlaceBefore is { } before && before.Line == place.Line)
        from end in place.EndAfter
        from letter in place.In.Text.Part(BeginOfLine(place), place.From - BeginOfLine(place)).Rows
        where letter.Value != Space
        select new HasMore(end);

    [Rule] static Facts<IsSilentLine> Silent(Table<FramePlace> places) => from place in places.Rows from end in place.EndAfter where !end.HasMore select new IsSilentLine(place);

    // Blocks.

    [Rule]
    static Facts<BlocksAround> Depths(Table<FramePlace> places) =>
        from one in (from place in places.Rows orderby place select place).RunningTotal(place => IsBlock(Word(place)) ? 1 : Word(place) == FrameWord.End ? -1 : 0) select new BlocksAround(one.Row, one.Before);

    [Rule]
    static Facts<BlockAt> Blocks(Table<FramePlace> places) =>
        from place in places.Rows
        from level in place.In.Depths.Part(0, (int)(place.BlocksAround ?? 0)).Rows
        join begin in places.Rows on new { place.In, Depth = (long)level.Number, IsBlock = true } equals new { begin.In, Depth = begin.BlocksAround ?? 0, IsBlock = IsBlock(Word(begin)) }
        where begin.From < place.From
        select new BlockAt(place, level.Number, begin);

    [Rule]
    static Facts<OtherSide> Others(Table<BlockAt> blocks) =>
        from one in blocks where Word(one.Place) == FrameWord.Else && one.Level == (one.Place.BlocksAround ?? 0) - 1 select new OtherSide(one.Begin, one.Place.From);

    [Rule] static Facts<OuterLoop> Outer(Table<BlockAt> blocks) => from one in blocks where Word(one.Begin) == FrameWord.For select new OuterLoop(one.Place, one.Begin);

    [Rule] static Facts<InnerLoop> Inner(Table<BlockAt> blocks) => from one in blocks where Word(one.Begin) == FrameWord.For select new InnerLoop(one.Place, one.Begin);

    [Rule] static Facts<LoopCount> Loops(Table<BlockAt> blocks) => from one in blocks where Word(one.Begin) == FrameWord.For select new LoopCount(one.Place, 1);

    // Roles. Columns that are named and bodies that are the only ones of their role repeat something themselves.

    [Rule]
    static Facts<RoleNamed> ByName(Table<FramePlace> places, Table<FrameTerm> terms) =>
        from place in places.Rows
        where Word(place) is FrameWord.For or FrameWord.Lines or FrameWord.Before or FrameWord.After && place.SpaceIn is not null
        join term in terms.Rows on new { Kind = TermKind.Role, Code = place.SecondCode } equals new { term.Kind, term.Code }
        select new RoleNamed(place, term.Number);

    [Rule]
    static Facts<RoleNamed> OfNames(Table<FramePlace> places, Table<FrameTerm> terms) =>
        from place in places.Rows
        where Word(place) is FrameWord.Names or FrameWord.Sizes or FrameWord.Find
        join term in terms.Rows on new { Kind = TermKind.Word, Code = place.SpaceIn is null ? place.FirstCode : place.SecondCode } equals new { term.Kind, term.Code }
        select new RoleNamed(place, (FrameWord)term.Number == FrameWord.Sizes ? (int)Role.Size : (int)Role.Name);

    static Role Named(Ref<FramePlace>? place) => place is { } one ? (Role)(one.RoleNamed ?? 0) : Role.None;

    /// <summary>The outer or the inner repetition that something is in, if there is such.</summary>
    static Ref<FramePlace>? LoopOf(Ref<FramePlace> place, int level) => place.LoopCount < level ? null : level == 1 ? place.OuterLoop : place.InnerLoop;

    [Rule] static Facts<RoleAt> OfKernels(Table<FramePlace> places) => from place in places.Rows where !IsLines(Word(place)) select new RoleAt(place, 0, place.In.Kernel);

    [Rule] static Facts<RoleAt> OfOuter(Table<FramePlace> places) => from place in places.Rows where !IsLines(Word(place)) && place.LoopCount >= 1 select new RoleAt(place, 1, Named(place.OuterLoop));

    [Rule] static Facts<RoleAt> OfInner(Table<FramePlace> places) => from place in places.Rows where !IsLines(Word(place)) && place.LoopCount == 2 select new RoleAt(place, 2, Named(place.InnerLoop));

    // Values and traits are those of the innermost level that has them.

    static bool IsCondition(FrameWord word) => word is FrameWord.If or FrameWord.Unless;

    static bool HasMeaning(FrameWord word) => IsCondition(word) || !(IsSilent(word) || IsLines(word));

    static long Asked(Ref<FramePlace> place) => Word(place) == FrameWord.Other ? place.FirstCode : place.SecondCode;

    [Rule]
    static Facts<FoundAt> Levels(Table<RoleAt> roles, Table<FrameTerm> terms) =>
        from role in roles
        where HasMeaning(Word(role.Place))
        join term in terms.Rows on new { Kind = IsCondition(Word(role.Place)) ? TermKind.Trait : TermKind.Field, Of = role.Role, Code = Asked(role.Place) } equals new { term.Kind, term.Of, term.Code }
        select new FoundAt(role.Place, role.Level);

    [Rule]
    static Facts<Means> Meanings(Table<RoleAt> roles, Table<FrameTerm> terms) =>
        from role in roles
        where role.Place.FoundAt == role.Level
        join term in terms.Rows on new { Kind = IsCondition(Word(role.Place)) ? TermKind.Trait : TermKind.Field, Of = role.Role, Code = Asked(role.Place) } equals new { term.Kind, term.Of, term.Code }
        select new Means(role.Place, term);

    static long BitOf(Ref<FramePlace> condition) => condition.Means is { } trait ? 1L << (20 * (condition.FoundAt ?? 0) + trait.Number) : 0;

    /// <summary>Whether the trait has to hold there. On the other side it is the other way round.</summary>
    static bool MustHold(Ref<FramePlace> condition, Ref<FramePlace> at) => (Word(condition) == FrameWord.If) == ((condition.OtherSide ?? int.MaxValue) >= at.From);

    [Rule] static Facts<AskedAround> Masks(Table<BlockAt> blocks) => from one in blocks where IsCondition(Word(one.Begin)) select new AskedAround(one.Place, BitOf(one.Begin));

    [Rule] static Facts<HoldAround> Holding(Table<BlockAt> blocks) => from one in blocks where IsCondition(Word(one.Begin)) && MustHold(one.Begin, one.Place) select new HoldAround(one.Place, BitOf(one.Begin));

    // Spots. A silent line is not there, and neither is anything else of a line of lines.

    static int EndOfText(Ref<FramePlace> place) => place.IsSilentLine ? BeginOfLine(place) : place.From;

    static int BeginOfText(Ref<FramePlace> place) => place.PlaceBefore is not { } before ? 1 : before.IsSilentLine ? EndOfLine(before) + 1 : before.To + 1;

    static int SizeOfText(Ref<FramePlace> place) => EndOfText(place) - BeginOfText(place);

    static int SectionOf(Ref<FramePlace> place, int own) => place.OuterLoop is { } loop ? 2 * loop.From + 1 : own;

    static int StepOf(Ref<FramePlace> place, int own) => place.LoopCount == 0 ? 0 : place.LoopCount == 1 ? own : place.InnerLoop is { } loop ? 2 * loop.From + 1 : own;

    static bool IsBeforeText(Ref<FramePlace> place) => IsSilent(Word(place)) || IsLines(Word(place));

    [Rule]
    static Facts<FoundSpot> Texts(Table<FramePlace> places) =>
        from place in places.Rows
        where IsBeforeText(place) && SizeOfText(place) > 0
        select new FoundSpot(
            place.In, 2 * place.From, BeginOfText(place), SizeOfText(place), Filling.Nothing, 0, Named(LoopOf(place, 1)), Named(LoopOf(place, 2)), SectionOf(place, 2 * place.From), StepOf(place, 2 * place.From), 0, 0,
            place.AskedAround, place.HoldAround);

    static Filling FillingOf(FrameWord word, Ref<FrameTerm> term, bool isNumber) => isNumber ? Filling.Number : word switch
    {
        FrameWord.Stored => Filling.Stored,
        FrameWord.Size => Filling.Size,
        FrameWord.Pointer => Filling.Pointer,
        FrameWord.Place => Filling.Place,
        _ => term.Filling,
    };

    [Rule]
    static Facts<FoundSpot> Values(Table<FramePlace> places, Table<FrameTerm> terms) =>
        from place in places.Rows
        where !IsBeforeText(place)
        from term in place.Means
        select new FoundSpot(
            place.In, 2 * place.From, BeginOfText(place), Math.Max(SizeOfText(place), 0), FillingOf(Word(place), term, IsHash(place)), 0, Named(LoopOf(place, 1)), Named(LoopOf(place, 2)), SectionOf(place, 2 * place.From), StepOf(place, 2 * place.From),
            place.FoundAt ?? 0, term.Number, place.AskedAround, place.HoldAround);

    static Filling LinesOf(FrameWord word) => word switch
    {
        FrameWord.Lines => Filling.Lines,
        FrameWord.Before => Filling.Before,
        FrameWord.After => Filling.After,
        FrameWord.Find => Filling.Find,
        _ => Filling.Declare,
    };

    /// <summary>How deep a word is in blocks of the text, each of which is four spaces.</summary>
    static int DepthOf(Ref<FramePlace> place) => (place.From - BeginOfLine(place)) / 4;

    // Lines that name their role are inside of it.
    [Rule]
    static Facts<FoundSpot> Bodies(Table<FramePlace> places) =>
        from place in places.Rows
        where IsLines(Word(place))
        let own = Named(place)
        let isIn = place.LoopCount
        select new FoundSpot(
            place.In, 2 * place.From + 1, 0, 0, LinesOf(Word(place)), DepthOf(place), isIn == 0 ? own : Named(place.OuterLoop), isIn == 1 ? own : Named(LoopOf(place, 2)),
            SectionOf(place, 2 * place.From + 1), own == Role.None ? StepOf(place, 2 * place.From + 1) : 2 * place.From + 1, isIn + (own == Role.None ? 0 : 1),
            Word(place) is FrameWord.Names or FrameWord.Sizes or FrameWord.Find ? Roles.Index : 0, place.AskedAround, place.HoldAround);

    [Rule]
    static Facts<FoundSpot> Rests(Table<FrameText> frames) =>
        from frame in frames.Rows
        let begin = frame.LastWord is not { } last ? 1 : last.IsSilentLine ? EndOfLine(last) + 1 : last.To + 1
        where begin < frame.Text.Count
        select new FoundSpot(frame, 2 * frame.Text.Count, begin, frame.Text.Count - begin, Filling.Nothing, 0, Role.None, Role.None, 2 * frame.Text.Count, 0, 0, 0, 0, 0);

    [Rule] static Facts<LastWord> Last(Table<FramePlace> places) => from place in places.Rows select new LastWord(place.In, place);

    // Faults.

    [Rule]
    static Facts<FrameFault> Faults(Table<FramePlace> places) =>
        from place in places.Rows
        where (HasMeaning(Word(place)) && place.Means is null) || (Word(place) == FrameWord.For && (place.LoopCount > 1 || Named(place) == Role.None))
            || (place.PlaceAfter is null && (place.BlocksAround ?? 0) != (Word(place) == FrameWord.End ? 1 : 0))
        select new FrameFault(place.In, place.From, place.To);
}

/// <summary>Reads frames.</summary>
[Pipeline(Inputs = [typeof(FrameText), typeof(FrameTerm), typeof(LevelNumber), typeof(byte)], Stages = [typeof(FrameReading)], Outputs = [typeof(FoundSpot), typeof(FrameFault)])]
public static partial class FrameFinding;
