using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Reading;

/// <summary>
/// Has rules read all rules of a project and the row functions that they call, together. This part gives them what the C# compiler understood,
/// and makes the records of a plan of what comes out.
/// </summary>
public static partial class RuleReading
{
    /// <summary>For each rule what was read of it, or null if it is wrong, and what it puts in an order. The model gets the functions and what is wrong.</summary>
    internal static List<(Rule? Rule, List<(Number Order, Location Place)> Orders)> Read(Model model, IReadOnlyList<IMethodSymbol> rules)
    {
        if (rules.Count == 0) return [];
        var walker = new OperationWalker(model);
        walker.Walk(rules);
        var input = new Input();
        var flat = walker.Fill(input);
        model.Cancel.ThrowIfCancellationRequested();
        var result = OwnRules.Finish(options => Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var refused = Report(model, walker, output);
        var records = new Records(model, walker, flat, output, refused);
        records.AddFunctions();
        return [.. walker.Codes.Take(rules.Count).Select(records.RuleOf)];
    }

    /// <summary>Reports what rules refuse, and gives the rules and functions that are wrong.</summary>
    static HashSet<OperationWalker.Code> Report(Model model, OperationWalker walker, Output output)
    {
        var refused = new HashSet<OperationWalker.Code>();
        var (text, at) = (output.Texts, 0);
        foreach (var one in output.Refused)
        {
            var length = text.Span[at..].IndexOf((byte)0);
            var message = Encoding.UTF8.GetString(text.Span.Slice(at, length));
            at += length + 1;
            var item = walker.Items[one.At.Index];
            refused.Add(item.In);
            if (one.Reason == Reason.NotCSharp && IsReported(model, item.In.Method)) continue;
            if (one.Reason != Reason.Type) model.Report(Diagnostic.Create(Problems.All[one.Problem - 1], item.Location ?? Location.None, message is "" ? NotSaid(item.In) : message));
            else
            {
                // The model says what is wrong with most types. What a plan has no type for at all, it may say nothing of: then it is said here.
                if (item.Symbol is { } type) model.Try<object>(() => model.Type(type, item.Location));
                if (!model.Problems.Any(p => p.Location == item.Location) && !IsReported(model, item.In.Method)) model.Report(NoSuchType(model, item));
            }
        }

        return refused;
    }

    static string NotSaid(OperationWalker.Code code) => $"Canopy cannot read {code.Method.Name} and does not know why. This is a fault of Canopy.";

    /// <summary>That something has a type that rules and row functions cannot have, with the type and the code that has it.</summary>
    static Diagnostic NoSuchType(Model model, OperationWalker.Item item)
    {
        var (type, code) = (item.Symbol, "");
        if (item.Location?.SourceTree is { } tree)
        {
            code = tree.GetText(model.Cancel).ToString(item.Location.SourceSpan);
            var node = tree.GetRoot(model.Cancel).FindNode(item.Location.SourceSpan, getInnermostNodeForTie: true);
            type ??= model.Semantics(tree).GetTypeInfo(node, model.Cancel).Type;
        }

        var what = type is null ? "a type that they cannot have" : $"the type {type.ToDisplayString()}, which they cannot have";
        return Diagnostic.Create(Problems.Type, item.Location ?? item.In.Method.Place(), $"'{code}' in {item.In.Method.Name} cannot be part of a rule or a row function: it is of {what}.");
    }

    /// <summary>Makes what rules made of a rule or function into a record, or says that it cannot.</summary>
    static T? Built<T>(Model model, OperationWalker.Code code, Func<T> build) where T : class
    {
        var built = model.Try(build);
        if (built is null && !IsReported(model, code.Method)) model.Report(Diagnostic.Create(Problems.Operation, code.Method.Place(), NotSaid(code)));
        return built;
    }

    /// <summary>Whether something says what is wrong with a rule or a function that rules only call wrong: the C# compiler, or the model about a type.</summary>
    static bool IsReported(Model model, IMethodSymbol method) =>
        model.Problems.Any(p => p.Id == Problems.Declaration.Id || p.Id == Problems.Type.Id)
        || method.DeclaringSyntaxReferences.Select(r => r.GetSyntax(model.Cancel)).Any(s => model.Semantics(s.SyntaxTree).GetDiagnostics(s.Span, model.Cancel).Any(d => d.Severity == DiagnosticSeverity.Error));

    /// <summary>Makes records of the parts that rules made.</summary>
    sealed class Records
    {
        static readonly PrimitiveType Bool = new(Primitive.Bool);

        readonly Model model;
        readonly OperationWalker walker;
        readonly FlatTables flat;
        readonly PlanType[] types;
        readonly IReadOnlyList<Made> made;
        readonly List<Holds>?[] parts;
        readonly object?[] known;
        readonly Dictionary<int, int> locals = [];
        readonly Dictionary<int, Course> courses;
        readonly Dictionary<int, long> states;
        readonly HashSet<OperationWalker.Code> refused;
        readonly Dictionary<OperationWalker.Code, bool> soundness = [];
        readonly Dictionary<int, Holds> instead;
        readonly HashSet<int> zeroFields, always;
        readonly Dictionary<string, bool> isLarge = [];
        readonly Dictionary<OperationWalker.Code, int> roots = [];
        readonly ILookup<OperationWalker.Code, int> orders;

        public Records(Model model, OperationWalker walker, FlatTables flat, Output output, HashSet<OperationWalker.Code> refused)
        {
            (this.model, this.walker, this.flat, this.refused) = (model, walker, flat, refused);
            types = [.. flat.Types.OrderBy(t => t.Value.Index).Select(t => t.Key)];
            made = [.. output.Made];
            (parts, known) = (new List<Holds>?[made.Count], new object?[made.Count]);
            foreach (var part in output.Holds) (parts[part.Of.Index] ??= []).Add(part);
            courses = output.CourseOf.ToDictionary(c => c.Loop.Index, c => c.Course);
            states = output.StatesIn.ToDictionary(s => s.Tree.Index, s => s.Count);
            var holds = output.Holds.ToList();
            instead = output.WrittenInstead.ToDictionary(w => w.Node.Index, w => w.IsBare ? holds[w.Part.Index] with { As = null } : holds[w.Part.Index]);
            zeroFields = [.. output.IsZeroField.Select(z => z.Node.Index)];
            always = [.. output.IsAlways.Select(a => a.If.Index)];
            sameAs = output.FirstTotal.ToDictionary(f => f.Total.Index, f => f.First.Index);
            foreach (var code in refused) soundness[code] = false;
            for (var i = 0; i < made.Count; i++)
            {
                if (made[i].Kind is NodeKind.Rule or NodeKind.Function or NodeKind.Description) roots[CodeOf(i)] = i;
                if (made[i].Kind == NodeKind.Total) totalOf[made[i].By.Index] = i;
            }

            orders = Enumerable.Range(0, made.Count).Where(i => made[i].Kind is NodeKind.Number or NodeKind.RunningTotal or NodeKind.WriteBytes).ToLookup(CodeOf);
        }

        OperationWalker.Item ItemOf(int at) => walker.Items[made[at].By.Index];

        OperationWalker.Code CodeOf(int at) => ItemOf(at).In;

        /// <summary>Whether nothing is wrong with a rule or function, nor with those that it calls.</summary>
        bool IsSound(OperationWalker.Code code)
        {
            if (soundness.TryGetValue(code, out var sound)) return sound;
            soundness[code] = true;
            return soundness[code] = walker.CalledBy(code).All(IsSound);
        }

        public (Rule?, List<(Number, Location)>) RuleOf(OperationWalker.Code code)
        {
            if (!IsSound(code) || Built(model, code, () => (Rule)Build(roots[code])) is not { } rule) return (null, []);
            var order = orders[code].Select(at => (OrderOf(at), PlaceOf(at) ?? Location.None)).ToList();
            return (rule, order);
        }

        Location? PlaceOf(int order) => (made[order].Slot is Slots.Output or Slots.FinalOrder && ItemOf(order).Form == Form.Method ? ItemOf(order).A! : ItemOf(order)).Location;

        Number OrderOf(int at) => Build(at) switch
        {
            Number number => new(number.Input, number.Order, new(new PrimitiveType(Primitive.I32), -1)),
            RunningTotal total => new(total.Input, total.Order, new(new PrimitiveType(Primitive.I32), -1)),
            WriteBytes bytes => new(((Rule)Build(roots[CodeOf(at)])).Rows, bytes.Order, new(new PrimitiveType(Primitive.I32), -1)),
            var other => throw new NotSupportedException(other.GetType().Name),
        };

        public void AddFunctions()
        {
            foreach (var code in walker.Codes.Where(c => c.Kind != BodyKind.Rule && IsSound(c)).ToList())
                switch (Built(model, code, () => Build(roots[code])))
                {
                    case null: refused.Add(code); break;
                    case Function function: model.Add(function); break;
                }

            // What calls one that could not be made is wrong too.
            soundness.Clear();
            foreach (var code in refused) soundness[code] = false;
        }

        Description DescriptionOf(int at)
        {
            var name = NameOf(at)!;
            if (ItemOf(at).Target!.Body is not { } body) return model.Description(name);
            return (Description)Build(roots[body]);
        }

        // Parts.

        string? NameOf(int at) => made[at].Name is { } name ? flat.Names[name.Index] : null;

        PlanType TypeOf(int at) => made[at].Type is { } type ? types[type.Index] : throw Unfinished(at, "a type");

        string TableOf(int at) => made[at].Table is { } table ? flat.Tables[table.Index].Name : throw Unfinished(at, "a table");

        /// <summary>What is said if rules did not make all of something and did not refuse it either.</summary>
        Rejected Unfinished(int at, string what) => new(Problems.Operation, ItemOf(at).Location, $"{NotSaid(CodeOf(at))} It made a {made[at].Kind} without {what} from a {ItemOf(at).Form}.");

        IEnumerable<Holds> In(int at, int role) => (parts[at] ?? []).Where(p => p.Role == role).OrderBy(p => p.Place);

        object Part(int at, int role) => In(at, role).Select(One).FirstOrDefault() ?? throw Unfinished(at, $"part {role}");

        /// <summary>A part as what is wanted there. A value may stand for one that may be missing.</summary>
        object One(Holds part)
        {
            var value = Build(part.Part.Index);
            return part.As is { } type && types[type.Index] is OptionalType wanted && value is Expr expr && wanted.Of.Equals(expr.Type) ? new Some(wanted, expr) : value;
        }

        Expr Value(int at, int role) => (Expr)Part(at, role);

        Local Variable(int at, int role) => (Local)Part(at, role);

        Relation Rows(int at, int role = 0) => (Relation)Part(at, role);

        Seq<T> List<T>(int at, int role) => In(at, role).Select(p => (T)One(p)).ToSeq();

        Seq<Piece> Pieces(int at, int role) => (Seq<Piece>)Part(at, role);

        // What a switch does otherwise is there without a condition.
        Seq<Statement> Statements(int at, int role) => In(at, role)
            .SelectMany(p => always.Contains(p.Part.Index) ? ((If)Build(p.Part.Index)).Then : (IEnumerable<Statement>)[(Statement)Build(p.Part.Index)]).ToSeq();

        object Build(int at) => known[at] ??= Make(at);

        object Make(int at)
        {
            // What says the same in fewer words is written in its place, as rules say.
            if (instead.TryGetValue(at, out var part)) return One(part);
            if (zeroFields.Contains(at)) return Constant(TypeOf(at), 0);
            var one = made[at];
            var number = one.Number;
            switch (one.Kind)
            {
                case NodeKind.Const: return NameOf(at) is { } text ? new Const(TypeOf(at), text) : Constant(TypeOf(at), number);
                case NodeKind.Local:
                    if (one.Slot == Slots.Itself && SameTotal(at) is { } same) return same.Result;
                    return new Local(TypeOf(at), IdOf(at));
                case NodeKind.ColumnOf: return new ColumnOf(TypeOf(at), Value(at, 0), TableOf(at), NameOf(at)!);
                case NodeKind.FactOf: return new FactOf(TypeOf(at), Value(at, 0), TableOf(at));
                case NodeKind.NestingOf: return new NestingOf(TypeOf(at), Value(at, 0), TableOf(at));
                case NodeKind.FieldOf: return new FieldOf(TypeOf(at), Value(at, 0), NameOf(at)!);
                case NodeKind.Make: return new Make(TypeOf(at), List<Expr>(at, 0));
                case NodeKind.Unary: return new Unary(TypeOf(at), (UnaryKind)number, Value(at, 0));
                case NodeKind.Binary: return new Binary(TypeOf(at), (BinaryKind)number, Value(at, 0), Value(at, 1));
                case NodeKind.SafeDivide: return new SafeDivide(TypeOf(at), number != 0, Value(at, 0), Value(at, 1), Value(at, 2));
                case NodeKind.Convert: return new Plan.Convert(TypeOf(at), Value(at, 0));
                case NodeKind.Choose: return new Choose(TypeOf(at), Value(at, 0), Value(at, 1), Value(at, 2));
                case NodeKind.Call: return new Call(TypeOf(at), NameOf(at)!, List<Expr>(at, 0));
                case NodeKind.None: return new None(TypeOf(at));
                case NodeKind.Some: return new Some(TypeOf(at), Value(at, 0));
                case NodeKind.HasValue: return new HasValue(TypeOf(at), Value(at, 0));
                case NodeKind.ValueOf: return new ValueOf(TypeOf(at), Value(at, 0));
                case NodeKind.RangeCount: return new RangeCount(TypeOf(at), Value(at, 0));
                case NodeKind.RangeAt: return new RangeAt(TypeOf(at), Value(at, 0), Value(at, 1));
                case NodeKind.RangeContains: return new RangeContains(TypeOf(at), Value(at, 0), Value(at, 1));
                case NodeKind.RangeIndex: return new RangeIndex(TypeOf(at), Value(at, 0), Value(at, 1));
                case NodeKind.RangePart: return new RangePart(TypeOf(at), Value(at, 0), Value(at, 1), Value(at, 2));
                case NodeKind.SetContains: return new SetContains(TypeOf(at), Value(at, 0), Value(at, 1));
                case NodeKind.SetIsUnknown: return new SetIsUnknown(TypeOf(at), Value(at, 0));
                case NodeKind.SizeOf: return Description.SizeOf(Pieces(at, 0));

                case NodeKind.Assign: return new Assign(Variable(at, 0), Value(at, 1));
                case NodeKind.If: return new If(Value(at, 0), Statements(at, 1), Statements(at, 2));
                case NodeKind.Loop: 
                    var course = courses[one.By.Index];
                    return new Loop(Variable(at, 0), course.Start, course.Step, course.Times, Statements(at, 1));
                case NodeKind.Break: return new Plan.Break();
                case NodeKind.Continue: return new Continue();
                case NodeKind.Return: return new Return(Value(at, 0));

                case NodeKind.Unit: return new Unit();
                case NodeKind.Scan: return new Scan(TableOf(at), Variable(at, 0));
                case NodeKind.Expand: return new Expand(Rows(at), Value(at, 1), Variable(at, 2));
                case NodeKind.Members: return new Members(Rows(at), Value(at, 1), Variable(at, 2));
                case NodeKind.Present: return new Present(Rows(at), Value(at, 1), Variable(at, 2));
                case NodeKind.Filter: return new Filter(Rows(at), Value(at, 1));
                case NodeKind.Let: return new Let(Rows(at), Variable(at, 1), Value(at, 2));
                case NodeKind.Join: return new Join(Rows(at), Rows(at, 1), List<Expr>(at, 2), List<Expr>(at, 3));
                case NodeKind.Group: return new Group(Rows(at), List<Local>(at, 1), List<Expr>(at, 2), List<Total>(at, 3).Distinct().ToSeq());
                case NodeKind.Total: return SameTotal(at) ?? new Total(new(TypeOf(PartAt(at, 0)), IdOf(PartAt(at, 0))), (Combining)number, Value(at, 1));
                case NodeKind.SortKey: return new SortKey(Value(at, 0), number != 0);
                case NodeKind.Number: return new Number(Rows(at), List<SortKey>(at, 1), one.Slot == Slots.FinalOrder ? new(new PrimitiveType(Primitive.I32), -1) : Variable(at, 2));
                case NodeKind.RunningTotal: return new RunningTotal(Rows(at), List<SortKey>(at, 1), Value(at, 2), Variable(at, 3));
                case NodeKind.Transition: return new Transition(Variable(at, 0), Variable(at, 1), Value(at, 2), (int)states[one.By.Index]);
                case NodeKind.SolveSequence:
                    return new SolveSequence(Rows(at), In(at, 1).Any() ? Value(at, 1) : null, Value(at, 2), (Transition)Part(at, 3), Variable(at, 4), Variable(at, 5), Variable(at, 6));
                case NodeKind.SolveDown:
                    return new SolveDown(TableOf(at), Variable(at, 0), Value(at, 1), Value(at, 2), (Transition)Part(at, 3), Variable(at, 4), Variable(at, 5), Variable(at, 6));
                case NodeKind.SolveUp:
                    return new SolveUp(
                        TableOf(at), Variable(at, 0), Value(at, 1), Value(at, 2), Variable(at, 3), Variable(at, 4), Value(at, 5), (Transition)Part(at, 6), Variable(at, 7), Variable(at, 8), Variable(at, 9));
                case NodeKind.Follow: return new Follow(TableOf(at), Variable(at, 0), Value(at, 1), Variable(at, 2), Variable(at, 3), Variable(at, 4));
                case NodeKind.Collapse:
                    var member = Variable(at, 3);
                    return new Collapse(TableOf(at), ((RefType)member.Type).Table, Variable(at, 0), Value(at, 1), Value(at, 2), member, Variable(at, 4));
                case NodeKind.Visit: return new Visit(TableOf(at), Variable(at, 0), Value(at, 1), Value(at, 2), Variable(at, 3));

                case NodeKind.Emit: return new Emit(TableOf(at), List<Expr>(at, 0));
                case NodeKind.WriteBytes: return new WriteBytes(List<SortKey>(at, 0), Pieces(at, 1));
                case NodeKind.Items: return Seq<Piece>.Empty;
                case NodeKind.Append: return Pieces(at, 0).Concat(Pieces(at, 1)).ToSeq();
                case NodeKind.FixedPiece: return Seq.Of<Piece>(new FixedPiece(Value(at, 0), (int)number));
                case NodeKind.LebPiece: return Seq.Of<Piece>(new LebPiece(Value(at, 0), number != 0));
                case NodeKind.RangePiece: return Seq.Of<Piece>(new RangePiece(Value(at, 0)));
                case NodeKind.TextPiece: return Seq.Of<Piece>(new TextPiece(NameOf(at)!));
                case NodeKind.ChoosePiece:
                    var (first, second) = (Pieces(at, 1), Pieces(at, 2));
                    return Seq.Of<Piece>(new ChoosePiece(Value(at, 0), first, second));
                case NodeKind.CallPiece: return Called(DescriptionOf(at), List<Expr>(at, 0));

                case NodeKind.Rule: return new Rule(NameOf(at)!, Rows(at), (Plan.Output)Part(at, 1), Seq<string>.Empty);
                case NodeKind.Function: return new Function(NameOf(at)!, List<Local>(at, 0), TypeOf(at), Statements(at, 1));
                case NodeKind.Description: return model.Add(new Description(NameOf(at)!, List<Local>(at, 0), Pieces(at, 1)), isOwn: true);
                default: throw Unfinished(at, "a meaning");
            }
        }

        int IdOf(int at)
        {
            if (!locals.TryGetValue(at, out var id)) locals[at] = id = locals.Count;
            return id;
        }

        int PartAt(int at, int role) => In(at, role).First().Part.Index;

        /// <summary>The first total of the same group that is the same one, for a total or what stands for it. See <see cref="Totalling"/>.</summary>
        Total? SameTotal(int at)
        {
            var item = made[at].By.Index;
            var total = made[at].Kind == NodeKind.Total ? at : totalOf.TryGetValue(item, out var found) ? found : -1;
            if (total < 0) return null;
            if (first.TryGetValue(total, out var known)) return known;
            var own = new Total(new(TypeOf(PartAt(total, 0)), IdOf(PartAt(total, 0))), (Combining)made[total].Number, Value(total, 1));
            var earliest = sameAs.GetValueOrDefault(total, total);
            return first[total] = earliest == total ? own : SameTotal(earliest)!;
        }

        /// <summary>The total that an operation makes.</summary>
        readonly Dictionary<int, int> totalOf = [];

        readonly Dictionary<int, int> sameAs;

        readonly Dictionary<int, Total> first = [];

        /// <summary>A constant that has no text: a number, a bool, or what a type begins with.</summary>
        Expr Constant(PlanType type, long number) => type switch
        {
            PrimitiveType { Kind: Primitive.Bool } => new Const(Bool, number != 0 ? "true" : "false"),
            NamedType named when model.Declaration(named) is StructDeclaration structure => new Make(type, structure.Fields.Select(f => Constant(f.Type, 0)).ToSeq()),
            _ => new Const(type, number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };

        Seq<Piece> Called(Description description, Seq<Expr> arguments)
        {
            if (!isLarge.TryGetValue(description.Name, out var large)) isLarge[description.Name] = large = Sizing.IsLarge(description, model);
            return large
                ? Seq.Of<Piece>(new CallPiece(description.Name, arguments))
                : Nodes.Replace(description.Pieces, description.Parameters.Select((p, i) => (p.Id, Value: arguments[i])).ToDictionary(p => p.Id, p => p.Value));
        }
    }
}
