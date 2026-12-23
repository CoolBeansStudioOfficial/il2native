using Canopy.Compiler.Checks;
using Canopy.Compiler.Plan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>This part reads rules: queries, trees and written bytes.</summary>
sealed partial class RuleReader
{
    /// <summary>The most values a tree's state may have.</summary>
    const int StateLimit = 64;

    /// <summary>Everything that the rule puts in an order, and what to say if two rows could tie in it.</summary>
    public List<(Number Order, Rejected Fault)> Orders { get; } = [];

    /// <summary>Reads the rule. Which tables it reads and whether its orders are complete is found out later, for all rules together.</summary>
    public Rule ReadRule()
    {
        var place = method.Place();
        if (!method.IsStatic || method.IsGenericMethod || method.ContainingType.IsGenericType)
            throw new Rejected(Problems.Declaration, place, "A rule is a static method without type parameters.");
        foreach (var parameter in method.Parameters)
        {
            if (parameter.Type.TypeKind == TypeKind.Error) throw new NotCSharp();
            if (!parameter.Type.Is("Table") || parameter.RefKind != RefKind.None)
                throw new Rejected(Problems.Declaration, parameter.Place(), "A rule's parameters are tables.");
            scope[parameter] = new WholeTable(model.Table(((INamedTypeSymbol)parameter.Type).TypeArguments[0]).Name);
        }

        if (Body().Operations.Where(o => o is not IEmptyOperation).ToList() is not [IReturnOperation { ReturnedValue: { } value }])
            throw new Rejected(Problems.Operation, place, "A rule is a single query. Give its parts names with let, or put logic in row functions.");

        Rule rule;
        var name = Names.Of(method, isRule: true);
        if (method.ReturnType.Is("Bytes"))
        {
            rule = ReadWriting(name, value);
        }
        else if (method.ReturnType.Is("Facts"))
        {
            var fact = model.Table(((INamedTypeSymbol)method.ReturnType).TypeArguments[0]) as FactTable
                ?? throw new Rejected(Problems.Declaration, place, "Rules produce facts. Mark the type with [Fact].");
            var rows = ReadQuery(value);
            if (rows.Order is { } order) CheckOrder(rows.Relation, order, value);
            rule = new(name, rows.Relation, new Emit(fact.Name, ColumnsOf(rows.Row, fact, value)), Seq<string>.Empty);
        }
        else
        {
            throw method.ReturnType.TypeKind == TypeKind.Error
                ? new NotCSharp()
                : new Rejected(Problems.Declaration, place, "A rule returns Facts<T> or Bytes.");
        }

        return rule;
    }

    Seq<Expr> ColumnsOf(Value row, TableDeclaration table, IOperation place) => row switch
    {
        Parts parts when parts.Row == table.Name => parts.Items.Zip(table.Columns, (item, column) =>
            item.Value is Single single ? Fit(single.Expr, column.Type, place) : throw Unsupported(place, $"The column {item.Name} needs a single value.")).ToSeq(),
        Single { Expr: { Type: RefType } same } => table.Columns.Select(c => (Expr)ColumnOfRow(same, c.Name)).ToSeq(),
        _ => throw Unsupported(place, "Select the new fact itself, as in select new Live(method)."),
    };

    static IOperation Strip(IOperation operation) => operation switch
    {
        IParenthesizedOperation inner => Strip(inner.Operand),
        IConversionOperation conversion => Strip(conversion.Operand),
        ITranslatedQueryOperation query => Strip(query.Operation),
        IInvalidOperation => throw new NotCSharp(),
        _ => operation,
    };

    Rows ReadQuery(IOperation operation)
    {
        operation = Strip(operation);
        if (operation is IParameterReferenceOperation parameter && Lookup(parameter.Parameter, operation) is WholeTable table)
            return model.Table(table.Name) is FactTable { Limit: > 0 } set
                ? throw Unsupported(operation, $"Some sets of {set.Name} may be unknown, which its rows cannot show. Read them through the property of the row they belong to.")
                : Scan(table.Name, byValue: true);
        if (operation is IPropertyReferenceOperation { Property.Name: "Rows", Instance: { } owner }
            && Strip(owner) is IParameterReferenceOperation whole && Lookup(whole.Parameter, operation) is WholeTable rows)
            return Scan(rows.Name, byValue: false);
        if (operation is IInvocationOperation { Instance: { } instance } call) return ReadStep(call, Strip(instance));
        throw Unsupported(operation, "A rule is a query over the tables it is given.");
    }

    Rows Scan(string table, bool byValue)
    {
        var row = New(new RefType(table));
        return new(new Scan(table, row), byValue ? ByValue(row) : new Single(row));
    }

    Rows ReadStep(IInvocationOperation call, IOperation instance)
    {
        var container = call.TargetMethod.ContainingType;
        var arguments = call.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => a.Value).ToList();
        if (container.Is("Table")) return ReadTree(call, instance, arguments);

        if (!container.Is("Query") && !container.Is("Ordered") && !container.Is("InOrder"))
            throw Unsupported(call, $"{call.TargetMethod.Name} cannot begin a query. Expand a range with a second from.");
        var input = ReadQuery(instance);
        var (relation, row, order) = (input.Relation, input.Row, input.Order);
        switch (call.TargetMethod.Name)
        {
            case "Where":
                return new(new Filter(relation, Single(arguments[0], row)), row);

            case "Select":
                var selected = Name(ref relation, Apply(arguments[0], row));
                return new(relation, selected, container.Is("Query") ? null : order);

            case "SelectMany":
                var (expanded, member) = ReadExpansion(relation, row, arguments[0]);
                var both = Name(ref expanded, Apply(arguments[1], row, member));
                return new(expanded, both);

            case "Join":
                var other = ReadQuery(arguments[0]);
                var keys = Leaves(Apply(arguments[1], row), arguments[1]);
                var otherKeys = Leaves(Apply(arguments[2], other.Row), arguments[2]);
                for (var i = 0; i < keys.Count; i++)
                {
                    var either = keys[i].Type is OptionalType ? keys[i].Type : otherKeys[i].Type;
                    (keys[i], otherKeys[i]) = (Fit(keys[i], either, call), Fit(otherKeys[i], either, call));
                }

                Relation joined = new Join(relation, other.Relation, keys.ToSeq(), otherKeys.ToSeq());
                var pair = Name(ref joined, Apply(arguments[3], row, other.Row));
                return new(joined, pair);

            case "GroupBy":
                var key = Apply(arguments[0], row);
                var element = arguments.Count > 1 ? Apply(arguments[1], row) : row;
                var values = Leaves(key, arguments[0]);
                var variables = values.ConvertAll(v => New(v.Type));
                var totals = new Seq<Total>([]);
                var next = 0;
                return new(
                    new Group(relation, variables.ToSeq(), values.ToSeq(), totals),
                    new Grouped(Replace(key), element, totals));

                Value Replace(Value value) => value is Parts parts
                    ? new Parts([.. parts.Items.Select(i => (i.Name, Replace(i.Value)))], parts.Row)
                    : new Single(variables[next++]);

            case "OrderBy" or "ThenBy" or "OrderByDescending" or "ThenByDescending":
                var by = Single(arguments[0], row);
                if (!model.IsOrdered(by.Type))
                    throw Unsupported(arguments[0], "Order by integers, enums, bools and references. Separate several keys with commas.");
                var sort = new SortKey(by, call.TargetMethod.Name.EndsWith("Descending", StringComparison.Ordinal));
                return new(relation, row, call.TargetMethod.Name.StartsWith("Then", StringComparison.Ordinal)
                    ? order!.Append(sort).ToSeq() : Seq.Of(sort));

            case "Number":
                CheckOrder(relation, order!, call);
                var position = New(I32);
                return new(new Number(relation, order!, position), new Parts([("Row", row), ("Position", new Single(position))]));

            case "RunningTotal":
                CheckOrder(relation, order!, call);
                var total = New(I64);
                return new(
                    new RunningTotal(relation, order!, Single(arguments[0], row), total),
                    new Parts([("Row", row), ("Before", new Single(total))]));
        }

        throw Unsupported(call, $"Rules cannot use {call.TargetMethod.Name} here.");
    }

    /// <summary>Reads what a second <c>from</c> goes through, for each row so far.</summary>
    (Relation, Value) ReadExpansion(Relation relation, Value row, IOperation lambda)
    {
        var body = Strip(Bodies(lambda, row));
        if (body.Type.Is("Table") || (body is IPropertyReferenceOperation { Property.Name: "Rows", Instance: { } rows } && Strip(rows).Type.Is("Table")))
            throw Unsupported(body, "This pairs every row with every other. Use join ... on ... equals ... instead.");

        if (body is IPropertyReferenceOperation { Property.Name: "Rows", Instance: { } range } && range.Type.Is("Range"))
        {
            var of = ReadExpr(range);
            var member = New(new RefType(((RangeType)of.Type).Table));
            return (new Expand(relation, of, member), new Single(member));
        }

        if (body is IInvocationOperation { TargetMethod.Name: "SolveSequence", Instance: { } solved } call && solved.Type.Is("Range"))
        {
            var step = ReadSequence(relation, ReadExpr(solved), call);
            return (step.Relation, step.Row);
        }

        if (body.Type.Is("Query") || body.Type.Is("Ordered") || body.Type.Is("InOrder"))
            throw Unsupported(body, "A query inside a query is not available. Let another rule produce it as facts.");

        var source = ReadExpr(body);
        switch (source.Type)
        {
            case RangeType { Table: var table }:
                var element = New(new RefType(table));
                return (new Expand(relation, source, element), ByValue(element));
            case OptionalType { Of: var type }:
                var value = New(type);
                return (new Present(relation, source, value), new Single(value));
            case SetType { Of: var type }:
                if (source is FactOf { Fact: var fact } && model.Table(fact) is FactTable { Limit: > 0 } && type is not RefType)
                    throw Unsupported(body, "This set may be unknown, and only an unknown set of references can be gone through. Test it with Contains.");
                var item = New(type);
                return (new Members(relation, source, item), new Single(item));
        }

        throw Unsupported(body, "A second from goes through a range, a set or an optional value.");
    }

    Rows ReadTree(IInvocationOperation call, IOperation instance, List<IOperation> arguments)
    {
        if (instance is not IParameterReferenceOperation parameter || Lookup(parameter.Parameter, instance) is not WholeTable { Name: var table })
            throw Unsupported(call, "Trees are solved over a table given to the rule.");

        var rowType = new RefType(table);
        Expr OnRow(IOperation lambda, Local row) => Single(lambda, new Single(row));
        Expr NextOf(IOperation lambda, Local row) => Fit(OnRow(lambda, row), new OptionalType(rowType), lambda);
        switch (call.TargetMethod.Name)
        {
            case "SolveSequence":
                var rows = ((INamedTypeSymbol)parameter.Parameter.Type).TypeArguments[0];
                if (model.Sequences(rows, call.Syntax.GetLocation()) is not var (owner, column)) return ReadSequence(new Unit(), null, call, table);
                var whole = New(new RefType(Names.Of(owner)));
                return ReadSequence(new Scan(Names.Of(owner), whole), new ColumnOf(column.Type, whole, Names.Of(owner), column.Name), call);

            case "SolveDown":
            {
                var from = New(rowType);
                var parent = NextOf(arguments[0], from);
                var start = ReadExpr(arguments[1]);
                var step = ReadTransition(arguments[2], rowType, start);
                var (row, before, after) = (New(rowType), New(start.Type), New(start.Type));
                return new(new SolveDown(table, from, parent, start, step, row, before, after), StepValue(row, before, after));
            }

            case "SolveUp":
            {
                var from = New(rowType);
                var parent = NextOf(arguments[0], from);
                var start = ReadExpr(arguments[1]);
                var states = CountStates(start.Type, arguments[1]);
                var (soFar, child) = (New(start.Type), New(start.Type));
                var combined = Single(arguments[2], new Single(soFar), new Single(child));
                CheckState(combined, start.Type, arguments[2]);
                var step = ReadTransition(arguments[3], rowType, start);
                var (row, before, after) = (New(rowType), New(start.Type), New(start.Type));
                return new(
                    new SolveUp(table, from, parent, start, soFar, child, combined, step with { States = states }, row, before, after),
                    StepValue(row, before, after));
            }

            case "Collapse":
            {
                var target = (RefType)model.Type(call.TargetMethod.TypeArguments[0], call.Syntax.GetLocation());
                var link = New(rowType);
                Expr EndOf(IOperation lambda) => Fit(OnRow(lambda, link), new OptionalType(target), lambda);
                var (from, to, row, group) = (EndOf(arguments[0]), EndOf(arguments[1]), New(target), New(target));
                return new(
                    new Collapse(table, target.Table, link, from, to, row, group),
                    new Parts([("Row", new Single(row)), ("Group", new Single(group))]));
            }

            case "Follow" when arguments.Count == 1:
            {
                var from = New(rowType);
                var next = NextOf(arguments[0], from);
                var (row, end, steps) = (New(rowType), New(rowType), New(I32));
                return new(
                    new Follow(table, from, next, row, end, steps),
                    new Parts([("Row", new Single(row)), ("End", new Single(end)), ("Steps", new Single(steps))]));
            }

            case "Follow":
            {
                var from = New(rowType);
                var starts = OnRow(arguments[0], from);
                var next = NextOf(arguments[1], from);
                var row = New(rowType);
                return new(new Visit(table, from, starts, next, row), new Single(row));
            }
        }

        throw Unsupported(call, $"Rules cannot use {call.TargetMethod.Name} here.");
    }

    Rows ReadSequence(Relation input, Expr? range, IInvocationOperation call, string? table = null)
    {
        var rowType = new RefType(range is null ? table! : ((RangeType)range.Type).Table);
        var arguments = call.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => a.Value).ToList();
        var start = ReadExpr(arguments[0]);
        var step = ReadTransition(arguments[1], rowType, start);
        var (row, before, after) = (New(rowType), New(start.Type), New(start.Type));
        return new(new SolveSequence(input, range, start, step, row, before, after), StepValue(row, before, after));
    }

    static Parts StepValue(Local row, Local before, Local after) =>
        new([("Row", new Single(row)), ("Before", new Single(before)), ("After", new Single(after))]);

    Transition ReadTransition(IOperation lambda, RefType rowType, Expr start)
    {
        CheckState(start, start.Type, lambda);
        var states = CountStates(start.Type, lambda);
        var (row, state) = (New(rowType), New(start.Type));
        var byValue = !Function(lambda).Symbol.Parameters[0].Type.Is("Ref");
        var result = Single(lambda, byValue ? ByValue(row) : new Single(row), new Single(state));
        CheckState(result, start.Type, lambda);
        return new(row, state, result, states);
    }

    int CountStates(PlanType type, IOperation place)
    {
        var count = Count(type);
        return count is > 0 and <= StateLimit
            ? (int)count
            : throw Refuse(
                Problems.States, place,
                count > StateLimit
                    ? $"The state has {count} values, and each multiplies the work. At most {StateLimit} are allowed. Split it into independent facts."
                    : "A tree's state is an enum, a bool or a small struct of them. For a larger state, use Follow.");

        long Count(PlanType part) => part switch
        {
            PrimitiveType { Kind: Primitive.Bool } => 2,
            NamedType named when model.Declaration(named) is EnumDeclaration e => e.Values.Select(v => v.Number).Distinct().Count(),
            NamedType named => Fields(named).Aggregate(1L, (total, field) => Math.Min(total * Count(field.Type), int.MaxValue)),
            _ => 0,
        };
    }

    /// <summary>
    /// Checks that a state can only be one of the declared values. Every step is solved for exactly those.
    /// </summary>
    void CheckState(Expr result, PlanType state, IOperation place)
    {
        var enums = new HashSet<string>();
        Collect(state);
        foreach (var expr in Dependencies.WithFunctions(result, model).OfType<Expr>())
        {
            if (expr.Type is not NamedType named || !enums.Contains(named.Name)) continue;
            var isDeclared = expr switch
            {
                Const number => ((EnumDeclaration)model.Declaration(named)).Values.Any(v => v.Number == number.Value),
                Local or Choose or Call or FieldOf => true,
                _ => false,
            };
            if (!isDeclared)
                throw Refuse(
                    Problems.States, place,
                    $"The state could become a {named.Name} that is not declared. Name each result, as in condition ? {named.Name}.A : {named.Name}.B.");
        }

        void Collect(PlanType type)
        {
            if (type is not NamedType named) return;
            if (model.Declaration(named) is EnumDeclaration) enums.Add(named.Name);
            else foreach (var field in Fields(named)) Collect(field.Type);
        }
    }

    Rule ReadWriting(string name, IOperation value)
    {
        if (Strip(value) is not IInvocationOperation { TargetMethod.Name: "WriteBytes", Instance: { } instance } call)
            throw Unsupported(value, "A rule that returns Bytes ends with WriteBytes, after orderby.");
        var rows = ReadQuery(instance);
        CheckOrder(rows.Relation, rows.Order!, call);
        return new(name, rows.Relation, new WriteBytes(rows.Order!, ReadPieces(Bodies(call.Arguments[0].Value, rows.Row))), Seq<string>.Empty);
    }

    Seq<Piece> ReadPieces(IOperation operation)
    {
        switch (operation)
        {
            case IParenthesizedOperation inner: return ReadPieces(inner.Operand);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } both:
                return ReadPieces(both.LeftOperand).Concat(ReadPieces(both.RightOperand)).ToSeq();
            case IConditionalOperation { WhenFalse: { } whenFalse } choice:
                return Seq.Of<Piece>(new ChoosePiece(ReadExpr(choice.Condition), ReadPieces(choice.WhenTrue), ReadPieces(whenFalse)));
            case IPropertyReferenceOperation { Property: { Name: "Nothing", ContainingType: var type } } when type.Is("Write"):
                return Seq<Piece>.Empty;
            case IInvocationOperation { TargetMethod: { Name: "Text", ContainingType: var type } } call when type.Is("Write"):
                return call.Arguments[0].Value.ConstantValue is { HasValue: true, Value: string text } ? Constant(text)
                    : throw Unsupported(call, "Write.Text takes a constant text. Text of a table is Write.Bytes.");
            case IInvocationOperation { TargetMethod: { ContainingType: var type } target } call when type.Is("Write"):
                var value = ReadExpr(call.Arguments[0].Value);
                return Seq.Of<Piece>(target.Name switch
                {
                    "Byte" => new FixedPiece(value, 1),
                    "UInt16" => new FixedPiece(value, 2),
                    "UInt32" => new FixedPiece(value, 4),
                    "UInt64" => new FixedPiece(value, 8),
                    "Unsigned" => new LebPiece(value, Signed: false),
                    "Signed" => new LebPiece(value, Signed: true),
                    "Bytes" => new RangePiece(value),
                    _ => throw Unsupported(call, $"Rules cannot use Write.{target.Name}."),
                });
            case IInvocationOperation { Instance: null } call:
                var described = model.Description(call.TargetMethod, call.Syntax.GetLocation());
                var arguments = call.Arguments.OrderBy(a => a.Parameter!.Ordinal)
                    .Select(a => ReadAs(model.Type(a.Parameter!.Type, a.Syntax.GetLocation()), a.Value)).ToList();
                return Nodes.Replace(described.Pieces, described.Parameters.Select((p, i) => (p.Id, Value: arguments[i])).ToDictionary(p => p.Id, p => p.Value));
            case ISwitchExpressionOperation choice: return ((Written)ReadSwitch(choice)).Pieces;
            case ILocalReferenceOperation local when Lookup(local.Local, operation) is Written known: return known.Pieces;
            case IParameterReferenceOperation parameter when Lookup(parameter.Parameter, operation) is Written known: return known.Pieces;
            case IPropertyReferenceOperation { Instance: not null } property when ReadProperty(property) is Written known: return known.Pieces;
            case IDefaultValueOperation: return Seq<Piece>.Empty;
            case IInvalidOperation: throw new NotCSharp();
        }

        throw Unsupported(operation, "Describe a row's bytes with Write, + and conditions, or with a row function that does.");
    }

    /// <summary>A constant text as numbers, each as long as can be, so it takes the fewest writes.</summary>
    static Seq<Piece> Constant(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var pieces = new List<Piece>();
        for (var at = 0; at < bytes.Length;)
        {
            var size = (bytes.Length - at) switch { >= 8 => 8, >= 4 => 4, >= 2 => 2, _ => 1 };
            var number = 0UL;
            for (var i = 0; i < size; i++) number |= (ulong)bytes[at + i] << (8 * i);
            var kind = size switch { 8 => Primitive.U64, 4 => Primitive.U32, 2 => Primitive.U16, _ => Primitive.U8 };
            pieces.Add(new FixedPiece(new Const(new PrimitiveType(kind), number.ToString(System.Globalization.CultureInfo.InvariantCulture)), size));
            at += size;
        }

        return pieces.ToSeq();
    }

    /// <summary>How many bytes a description is.</summary>
    static Expr SizeOf(Seq<Piece> pieces)
    {
        static Expr Of(BinaryKind kind, Expr left, Expr right) => new Binary(I32, kind, left, right);
        static Const Number(int value) => new(I32, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // A byte for each seven bits that are used, or that say more than the sign.
        static Expr Leb(LebPiece leb)
        {
            var value = leb.Signed
                ? new Binary(leb.Value.Type, BinaryKind.Xor, leb.Value, new Binary(leb.Value.Type, BinaryKind.ShiftRight, leb.Value, Number(63)))
                : leb.Value;
            var used = Of(BinaryKind.Subtract, Number(64), new Unary(I32, UnaryKind.LeadingZeros, value));
            return leb.Signed
                ? Of(BinaryKind.Add, Of(BinaryKind.Divide, used, Number(7)), Number(1))
                : Of(BinaryKind.Max, Of(BinaryKind.Divide, Of(BinaryKind.Add, used, Number(6)), Number(7)), Number(1));
        }

        var constant = pieces.OfType<FixedPiece>().Sum(p => p.Size);
        var sizes = pieces.Where(p => p is not FixedPiece).Select(piece => piece switch
        {
            LebPiece leb => Leb(leb),
            RangePiece range => new RangeCount(I32, range.Bytes),
            ChoosePiece choose => new Choose(I32, choose.Condition, SizeOf(choose.IfTrue), SizeOf(choose.IfFalse)),
            _ => throw new NotSupportedException(piece.GetType().Name),
        }).ToList();
        if (constant > 0 || sizes.Count == 0) sizes.Add(Number(constant));
        return sizes.Aggregate((a, b) => Of(BinaryKind.Add, a, b));
    }

    Single ReadTotal(IInvocationOperation call, Grouped group)
    {
        var type = TypeOf(call);
        var value = call.TargetMethod.Name == "Count"
            ? new Const(I32, "1")
            : Single(call.Arguments[0].Value, group.Element);
        var combine = call.TargetMethod.Name switch
        {
            "Count" or "Sum" => Combining.Sum,
            "Min" => Combining.Min,
            "Max" => Combining.Max,
            "Any" => Combining.Any,
            "All" => Combining.All,
            _ => throw Unsupported(call, $"Rules cannot use {call.TargetMethod.Name} here."),
        };
        if (combine is Combining.Min or Combining.Max && (value.Type is OptionalType || !model.IsOrdered(value.Type)))
            throw Unsupported(call, $"{combine} needs integers, enums or references.");
        if (group.Totals.FirstOrDefault(t => t.Combine == combine && t.Value.Equals(value)) is { } known) return new(known.Result);
        if (value.Type is RefType) type = value.Type;
        var result = New(type);
        group.Totals.Add(new(result, combine, value));
        return new(result);
    }

    static IAnonymousFunctionOperation Function(IOperation lambda) => lambda switch
    {
        IAnonymousFunctionOperation function => function,
        IDelegateCreationOperation creation => Function(creation.Target),
        IConversionOperation conversion => Function(conversion.Operand),
        IInvalidOperation => throw new NotCSharp(),
        _ => throw Unsupported(lambda, "Write a lambda here, so that Canopy can read it."),
    };

    /// <summary>Gives a lambda its arguments, and returns the expression it computes.</summary>
    IOperation Bodies(IOperation lambda, params Value[] arguments)
    {
        var function = Function(lambda);
        if (function.Body.Operations.ToList() is not [IReturnOperation { ReturnedValue: { } value }])
            throw Unsupported(lambda, "A lambda in a rule is one expression. Put longer logic in a row function.");
        for (var i = 0; i < arguments.Length; i++) scope[function.Symbol.Parameters[i]] = arguments[i];
        return value;
    }

    Value Apply(IOperation lambda, params Value[] arguments) => Read(Bodies(lambda, arguments));

    Expr Single(IOperation lambda, params Value[] arguments) => ReadExpr(Bodies(lambda, arguments));

    /// <summary>Gives each computed part of a <c>let</c> a variable, so that it is computed once.</summary>
    Value Name(ref Relation relation, Value value)
    {
        if (value is not Parts { Row: null } parts) return value;
        var items = new List<(string, Value)>();
        foreach (var (name, part) in parts.Items)
        {
            if (part is not Single { Expr: not (Const or Local or ColumnOf { Row: Local }) and var computed })
            {
                items.Add((name, Name(ref relation, part)));
                continue;
            }

            var variable = New(computed.Type);
            relation = new Let(relation, variable, computed);
            items.Add((name, new Single(variable)));
        }

        return new Parts(items);
    }

    /// <summary>The single values that make up a key.</summary>
    List<Expr> Leaves(Value key, IOperation place)
    {
        var leaves = new List<Expr>();
        Add(key);
        return leaves;

        void Add(Value value)
        {
            if (value is Parts parts)
            {
                foreach (var (_, part) in parts.Items) Add(part);
                return;
            }

            if (value is not Single { Expr: var expr } || expr.Type is SetType || model.HasFloat(expr.Type is OptionalType o ? o.Of : expr.Type))
                throw Unsupported(place, "Keys are integers, bools, enums, references, ranges and small structs of these.");
            leaves.Add(expr);
        }
    }

    void CheckOrder(Relation relation, Seq<SortKey> order, IOperation place) => Orders.Add((
        new(relation, order, new(I32, -1)),
        Refuse(
            Problems.Tie, place,
            "Two rows could tie in this order. End the orderby with something that identifies a row, such as a reference to it "
            + "(from row in table.Rows ... orderby ..., row).")));
}
