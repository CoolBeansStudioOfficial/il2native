using System.Globalization;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>Walks through what the C# compiler understood of rules, and of the row functions they call, and writes it down as it is.</summary>
sealed class OperationWalker(Model model)
{
    /// <summary>An operation as it goes into the table.</summary>
    public sealed class Item(Form form, Code code, Location? place)
    {
        public Form Form = form;
        public readonly Code In = code;
        public readonly Location? Location = place;
        public int Number, Enter, Leave, Place;
        public ITypeSymbol? Symbol;
        public PlanType? Type, As;
        public Shape Shape;
        public string? Text;
        public long Value;
        public Aim? Target;
        public Named? Variable;
        public Item? Parent, On, A, B, C, D, First, Last, Next, Before, Block;
        public bool IsRows, IsExpanded, IsPresent, IsRow, HasMethod, IsLifted, IsChecked, IsIdentity, HasMore;
    }

    /// <summary>A rule or a row function.</summary>
    public sealed class Code(IMethodSymbol method, BodyKind kind, int number)
    {
        public readonly IMethodSymbol Method = method;
        public readonly BodyKind Kind = kind;
        public readonly int Number = number;
        public readonly string Name = Names.Of(method, kind == BodyKind.Rule);
        public Item Root = null!;
        public PlanType? Result;
        public string? Fact;
        public Shape Returns;
    }

    public sealed class Named(string name)
    {
        public readonly string Name = name;
        public int Number, Place;
        public Item? By;
        public PlanType? Type;
        public string? Table;
        public bool IsRef;
    }

    /// <summary>What an operation names.</summary>
    public sealed class Aim
    {
        public int Number;
        public Member Member;
        public Shape Of;
        public string Name = "", In = "", Shown = "";
        public string? Table;
        public NamedType? Struct;
        public Code? Body;
        public PlanType? Result;
        public bool IsStatic, IsRule, IsGiven, IsOrdinary;
    }

    static readonly PlanType[] Always = [new PrimitiveType(Primitive.Bool), new PrimitiveType(Primitive.I32), new PrimitiveType(Primitive.I64)];

    readonly List<Item> items = [];
    readonly List<Code> codes = [];
    readonly List<Named> variables = [];
    readonly List<Aim> aims = [];
    readonly Dictionary<IMethodSymbol, Code> codeOf = new(SymbolEqualityComparer.Default);
    readonly Dictionary<ISymbol, Aim> aimOf = new(SymbolEqualityComparer.Default);
    readonly Dictionary<ITypeSymbol, PlanType?> typeOf = new(SymbolEqualityComparer.IncludeNullability);
    readonly Dictionary<ITypeSymbol, (Shape Shape, bool IsRow)> kindOf = new(SymbolEqualityComparer.Default);
    readonly Dictionary<string, bool> soundness = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<(string Owner, string Short, string Column)>> sequences = new(StringComparer.Ordinal);
    readonly HashSet<PlanType> types = [.. Always];
    readonly Dictionary<ISymbol, Named> scope = new(SymbolEqualityComparer.Default);
    readonly Stack<Item> accessed = new();
    Code code = null!;
    int time;

    public IReadOnlyList<Item> Items => items;

    public IReadOnlyList<Code> Codes => codes;

    /// <summary>The row functions that a rule or a function calls.</summary>
    public IEnumerable<Code> CalledBy(Code code) => called.TryGetValue(code, out var found) ? found : [];

    readonly Dictionary<Code, HashSet<Code>> called = [];

    /// <summary>Walks through rules, and then through every row function that something calls.</summary>
    public void Walk(IReadOnlyList<IMethodSymbol> rules)
    {
        LearnTypes(rules);
        foreach (var rule in rules) codes.Add(new(rule, BodyKind.Rule, codes.Count));
        for (var i = 0; i < codes.Count; i++) Walk(codes[i]);
    }

    /// <summary>
    /// Binding the bodies of rules is most of what reading them costs, and the C# compiler keeps what it bound. So all are bound first, on
    /// all cores, and what walks them afterwards, one after the other, finds them bound.
    /// </summary>
    void BindAtOnce(IReadOnlyList<IMethodSymbol> rules)
    {
        // The model keeps one understanding of each file, and finding it is not for several at once.
        List<(SyntaxNode Syntax, SemanticModel In)> bodies =
            [.. rules.SelectMany(r => r.DeclaringSyntaxReferences.Take(1)).Select(r => r.GetSyntax(model.Cancel)).Select(s => (s, model.Semantics(s.SyntaxTree)))];
        System.Threading.Tasks.Parallel.ForEach(bodies, new System.Threading.Tasks.ParallelOptions { CancellationToken = model.Cancel }, body => body.In.GetOperation(body.Syntax, model.Cancel));
    }

    /// <summary>Has the model look at every type at once that something has, which is much quicker than one after the other.</summary>
    void LearnTypes(IReadOnlyList<IMethodSymbol> rules)
    {
        BindAtOnce(rules);
        var found = new HashSet<ITypeSymbol>(SymbolEqualityComparer.IncludeNullability);
        var (methods, seen) = (new Queue<IMethodSymbol>(rules), new HashSet<IMethodSymbol>(rules, SymbolEqualityComparer.Default));
        while (methods.Count > 0)
        {
            model.Cancel.ThrowIfCancellationRequested();
            var method = methods.Dequeue();
            Add(method.ReturnType);
            foreach (var parameter in method.Parameters) Add(parameter.Type);
            if (method.DeclaringSyntaxReferences is not [var reference, ..]) continue;
            var syntax = reference.GetSyntax(model.Cancel);
            if (model.Semantics(syntax.SyntaxTree).GetOperation(syntax, model.Cancel) is not { } body) continue;
            foreach (var operation in Parts(body))
            {
                Add(operation.Type);
                if (operation is IVariableDeclaratorOperation { Symbol: var local }) Add(local.Type);
                if (operation is IPropertyReferenceOperation { Property.ContainingType: var container }) Add(container.ExtensionParameter?.Type ?? container);
                if (operation is not IInvocationOperation { TargetMethod: { IsStatic: true, IsGenericMethod: false } target } || ShapeOf(target.ContainingType) != Shape.Other) continue;
                Add(target.ReturnType);
                foreach (var parameter in target.Parameters) Add(parameter.Type);
                if (target.DeclaringSyntaxReferences.Length > 0 && seen.Add(target)) methods.Enqueue(target);
            }
        }

        model.Learn(found);

        // A constant is what it is, whatever it was made from.
        static IEnumerable<IOperation> Parts(IOperation whole)
        {
            var waiting = new Stack<IOperation>([whole]);
            while (waiting.TryPop(out var next))
            {
                yield return next;
                if (next.ConstantValue.HasValue) continue;
                foreach (var part in next.ChildOperations) waiting.Push(part);
            }
        }

        void Add(ITypeSymbol? type)
        {
            if (type is INamedTypeSymbol { TypeArguments: [var rows] } && ShapeOf(type) is Shape.Table or Shape.Facts) Add(rows);
            else if (CanBeInPlan(type)) found.Add(type!);
        }
    }

    void Walk(Code next)
    {
        model.Cancel.ThrowIfCancellationRequested();
        code = next;
        scope.Clear();
        var method = next.Method;
        var root = next.Root = Add(Form.Method, null, method.Place());
        root.Block = root;
        var isRule = next.Kind == BodyKind.Rule;
        next.Returns = ShapeOf(method.ReturnType);
        if (next.Kind == BodyKind.Function && !method.ReturnsVoid) next.Result = TypeOf(method.ReturnType);
        foreach (var parameter in method.Parameters)
        {
            var item = Add(Form.Parameter, root, parameter.Place());
            item.HasMethod = parameter.RefKind != RefKind.None;
            item.Shape = ShapeOf(parameter.Type);
            item.Place = parameter.Ordinal;
            item.Symbol = parameter.Type;
            if (parameter.Type.TypeKind == TypeKind.Error) item.Form = Form.Invalid;
            if (!isRule) item.Type = TypeOf(parameter.Type);
            var variable = item.Variable = Declare(parameter, item, item.Type);
            if (isRule && item.Shape == Shape.Table && (variable.Table = TableOf(((INamedTypeSymbol)parameter.Type).TypeArguments[0])) is null) item.Form = Form.Invalid;
            item.Leave = time++;
        }

        if (isRule && next.Returns == Shape.Facts && TableOf(((INamedTypeSymbol)method.ReturnType).TypeArguments[0]) is var made)
        {
            if (made is null && ((INamedTypeSymbol)method.ReturnType).TypeArguments[0] is var of && (of.TypeKind == TypeKind.Error || Model.IsTable(of))) Add(Form.Invalid, root, method.Place()).Leave = time++;
            next.Fact = made is not null && model.Table(made) is FactTable ? made : null;
        }

        if (method.DeclaringSyntaxReferences.Length > 0 && Body(method, root) is { } body)
        {
            if (!isRule) Statements(body.Operations, root, root);
            else if (body.Operations.Where(o => o is not IEmptyOperation).ToList() is [IReturnOperation { ReturnedValue: { } value }]) root.A = Rows(value, root);
        }

        root.Leave = time++;
    }

    IBlockOperation? Body(IMethodSymbol method, Item root)
    {
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(model.Cancel);
        if (syntax.DescendantNodes().FirstOrDefault(n => n.IsKind(SyntaxKind.SuppressNullableWarningExpression)) is { } forced) Add(Form.Forced, root, forced.GetLocation()).Leave = time++;
        if (model.Semantics(syntax.SyntaxTree).GetOperation(syntax, model.Cancel) is IMethodBodyOperation body && (body.BlockBody ?? body.ExpressionBody) is { } block) return block;
        Add(Form.Invalid, root, method.Place()).Leave = time++;
        return null;
    }

    Item Add(Form form, Item? parent, Location? place)
    {
        var item = new Item(form, code, place) { Parent = parent, Block = parent?.Block, Number = items.Count, Enter = time++ };
        items.Add(item);
        return item;
    }

    Item Add(Form form, Item? parent, IOperation operation) => Add(form, parent, operation.Syntax.GetLocation());

    /// <summary>Puts items in the list of another.</summary>
    static void List(Item of, IReadOnlyList<Item> list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            list[i].Place = i;
            if (i > 0) (list[i].Before, list[i - 1].Next) = (list[i - 1], list[i]);
        }

        (of.First, of.Last) = (list.FirstOrDefault(), list.LastOrDefault());
    }

    Named Declare(ISymbol symbol, Item by, PlanType? type, int place = 0)
    {
        var variable = new Named(symbol.Name) { Number = variables.Count, By = by, Type = type, Place = place };
        variables.Add(variable);
        return scope[symbol] = variable;
    }

    Named VariableOf(ISymbol symbol)
    {
        if (scope.TryGetValue(symbol, out var known)) return known;
        var other = new Named(symbol.Name) { Number = variables.Count };
        variables.Add(other);
        return scope[symbol] = other;
    }

    // Types.

    static Shape ShapeOf(ITypeSymbol? type) =>
        type is null ? Shape.Other
        : type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? Shape.Nullable
        : type.ContainingNamespace is { Name: "Canopy", ContainingNamespace.IsGlobalNamespace: true } && Enum.TryParse<Shape>(type.Name, out var shape) ? shape
        : Shape.Other;

    static bool CanBeInPlan(ITypeSymbol? type) =>
        type is INamedTypeSymbol { IsAnonymousType: false, IsTupleType: false, TypeKind: not (TypeKind.Delegate or TypeKind.Error) }
        && (type.SpecialType is SpecialType.None || Model.PrimitiveOf(type) is not null)
        && ShapeOf(type) is Shape.Other or Shape.Ref or Shape.Range or Shape.Set or Shape.Nullable;

    /// <summary>The type in a plan, or null if it has none.</summary>
    PlanType? TypeOf(ITypeSymbol? type)
    {
        if (type is null) return null;
        if (typeOf.TryGetValue(type, out var known)) return known;
        if (!CanBeInPlan(type)) return typeOf[type] = null;

        // The model was asked about all types at once. One that a plan does not have is said to be wrong only where it is needed.
        if (model.IsFit(type) is null) model.Learn([type]);
        var found = model.IsFit(type) == true ? model.Type(type, null) : null;
        if (found is not null && IsSound(found)) types.Add(found);
        else found = null;
        return typeOf[type] = found;
    }

    /// <summary>Whether all tables are well formed that a type is about.</summary>
    bool IsSound(PlanType type) => type switch
    {
        RefType row => IsSound(row.Table),
        RangeType range => IsSound(range.Table),
        OptionalType optional => IsSound(optional.Of),
        SetType set => IsSound(set.Of),
        _ => true,
    };

    bool IsSound(string table)
    {
        if (soundness.TryGetValue(table, out var known)) return known;
        soundness[table] = true;
        var isSound = false;
        try
        {
            isSound = model.Table(table).Columns.All(c => IsSound(c.Type));
        }
        catch (Rejected rejected)
        {
            model.Report(rejected.Diagnostic);
        }
        catch (NotCSharp)
        {
        }

        return soundness[table] = isSound;
    }

    string? TableOf(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Error || !Model.IsTable(type)) return null;
        if (type.SpecialType == SpecialType.System_Byte) return Model.Bytes.Name;
        return TypeOf(type) is RefType row ? row.Table : null;
    }

    // Values.

    static IOperation Strip(IOperation operation) => operation switch
    {
        IParenthesizedOperation inner => Strip(inner.Operand),
        IConversionOperation conversion => Strip(conversion.Operand),
        ITranslatedQueryOperation query => Strip(query.Operation),
        _ => operation,
    };

    /// <summary>What a query goes on from. The conversions around it mean nothing.</summary>
    Item Rows(IOperation operation, Item parent)
    {
        var item = Value(Strip(operation), parent);
        item.IsRows = true;
        return item;
    }

    Item Value(IOperation operation, Item? parent)
    {
        model.Cancel.ThrowIfCancellationRequested();
        while (operation is IParenthesizedOperation inner) operation = inner.Operand;
        var item = Add(Form.Other, parent, operation);
        item.Symbol = operation.Type;
        if (operation.Type is { } type)
        {
            if (!kindOf.TryGetValue(type, out var kind)) kindOf[type] = kind = (ShapeOf(type), type.SpecialType == SpecialType.None && Model.IsTable(type));
            (item.Shape, item.IsRow) = kind;
            if (kind.Shape != Shape.Write) item.Type = TypeOf(type);
        }

        Fill(item, operation);
        item.Leave = time++;
        return item;
    }

    void Fill(Item item, IOperation operation)
    {
        if (operation.ConstantValue is { HasValue: true, Value: { } constant } && operation.Type is not null)
        {
            item.Form = Form.Constant;
            (item.Text, item.Value) = Constant(constant);
            return;
        }

        if (operation is IConversionOperation { Operand.ConstantValue: { HasValue: true, Value: null } })
        {
            item.Form = Form.Null;
            return;
        }

        switch (operation)
        {
            case IInvalidOperation: item.Form = Form.Invalid; break;
            case IDefaultValueOperation: item.Form = Form.Default; break;
            case ILiteralOperation: item.Form = Form.Nothing; break;
            case ITranslatedQueryOperation: item.Form = Form.Query; break;
            case IThrowOperation: item.Form = Form.Throw; break;
            case IAssignmentOperation or IIncrementOrDecrementOperation: item.Form = Form.Assignment; break;

            case IConversionOperation conversion:
                item.Form = Form.Convert;
                (item.HasMethod, item.IsIdentity, item.IsChecked) = (conversion.OperatorMethod is not null, conversion.Conversion.IsIdentity, conversion.IsChecked);
                item.Target = TypeAim(conversion.Type!);
                item.A = Value(conversion.Operand, item);
                break;

            case IParameterReferenceOperation { Parameter: var parameter }: Use(item, parameter, parameter.NullableAnnotation, operation); break;
            case ILocalReferenceOperation { Local: var local }: Use(item, local, local.NullableAnnotation, operation); break;

            case IPropertyReferenceOperation property:
                item.Form = Form.Property;
                item.Target = PropertyAim(property.Property);
                item.IsPresent = IsPresent(property.Property.NullableAnnotation, operation);
                if (property.Instance is { } owner) item.On = item.Target.Member == Member.TableRows ? Rows(owner, item) : Value(owner, item);
                break;

            case IFieldReferenceOperation field:
                item.Form = Form.Field;
                item.Target = FieldAim(field.Field);
                if (field.Instance is { } holder && field.Field.ContainingType.IsTupleType) item.On = Value(holder, item);
                break;

            case IInvocationOperation call: Call(item, call); break;

            case IObjectCreationOperation creation:
                item.Form = Form.Create;
                item.HasMore = creation.Initializer is not null;
                item.Target = TypeAim(creation.Type!);
                List(item, Arguments(creation.Arguments, item));
                break;

            case IUnaryOperation unary:
                item.Form = Form.Unary;
                (item.Value, item.HasMethod, item.IsLifted, item.IsChecked) = ((long)unary.OperatorKind, unary.OperatorMethod is not null, unary.IsLifted, unary.IsChecked);
                item.A = Value(unary.Operand, item);
                break;

            case IBinaryOperation binary:
                item.Form = Form.Binary;
                (item.Value, item.HasMethod, item.IsLifted, item.IsChecked) = ((long)binary.OperatorKind, binary.OperatorMethod is not null, binary.IsLifted, binary.IsChecked);
                item.A = Value(binary.LeftOperand, item);
                item.B = Value(binary.RightOperand, item);
                break;

            case IIsPatternOperation test:
                item.Form = Form.Test;
                item.A = Value(test.Value, item);
                item.B = Pattern(test.Pattern, item);
                break;

            case ISwitchExpressionOperation choice:
                item.Form = Form.Switch;
                item.A = Value(choice.Value, item);
                List(item, [.. choice.Arms.Select(arm =>
                {
                    var one = Add(Form.Arm, item, arm);
                    one.A = Case(arm.Pattern, arm.Guard, one);
                    one.C = Value(arm.Value, one);
                    one.Leave = time++;
                    return one;
                })]);
                break;

            case IAnonymousObjectCreationOperation anonymous:
                item.Form = Form.Anonymous;
                List(item, [.. anonymous.Initializers.OfType<ISimpleAssignmentOperation>().Select(a => Part(a, ((IPropertyReferenceOperation)a.Target).Property, a.Value, item))]);
                break;

            case ITupleOperation tuple:
                item.Form = Form.Tuple;
                List(item, [.. tuple.Elements.Select((e, i) => Part(e, null, e, item, $"Item{i + 1}"))]);
                break;

            case IConditionalOperation { WhenFalse: { } whenFalse } conditional when operation.Type is not null:
                item.Form = Form.Conditional;
                item.A = Value(conditional.Condition, item);
                item.B = Value(conditional.WhenTrue, item);
                item.C = Value(whenFalse, item);
                break;

            case ICoalesceOperation coalesce:
                item.Form = Form.Coalesce;
                item.A = Value(coalesce.Value, item);
                item.B = Value(coalesce.WhenNull, item);
                break;

            case IConditionalAccessOperation access:
                item.Form = Form.Access;
                item.A = Value(access.Operation, item);
                accessed.Push(item);
                item.B = Value(access.WhenNotNull, item);
                accessed.Pop();
                break;

            case IConditionalAccessInstanceOperation:
                item.Form = Form.Accessed;
                item.On = accessed.Peek();
                break;

            case IWithOperation with:
                item.Form = Form.With;
                item.A = Value(with.Operand, item);
                List(item, [.. with.Initializer.Initializers.OfType<ISimpleAssignmentOperation>().Select(a => Part(a, ((IPropertyReferenceOperation)a.Target).Property, a.Value, item))]);
                break;

            default: item.Text = operation.Kind.ToString(); break;
        }
    }

    static (string Text, long Value) Constant(object constant) => constant switch
    {
        bool b => (b ? "true" : "false", b ? 1 : 0),
        float f => Bits(BitConverter.SingleToUInt32Bits(f)),
        double d => Bits(BitConverter.DoubleToUInt64Bits(d)),
        ulong large => Bits(large),
        string text => (text, 0),
        decimal number => (number.ToString(CultureInfo.InvariantCulture), 0),
        _ => (System.Convert.ToString(constant, CultureInfo.InvariantCulture)!, System.Convert.ToInt64(constant, CultureInfo.InvariantCulture)),
    };

    static (string, long) Bits(ulong bits) => (bits.ToString(CultureInfo.InvariantCulture), unchecked((long)bits));

    void Use(Item item, ISymbol symbol, NullableAnnotation annotation, IOperation operation)
    {
        item.Form = Form.Use;
        item.Variable = VariableOf(symbol);
        item.IsPresent = IsPresent(annotation, operation);
    }

    /// <summary>
    /// Whether the C# compiler has shown that a reference is present. For variables of a query it calls every reference present without having
    /// looked, and then their declarations say nothing about null.
    /// </summary>
    bool IsPresent(NullableAnnotation annotation, IOperation operation) =>
        annotation != NullableAnnotation.None && operation.Type.Is("Ref")

        // Asking takes long. What is declared without a question mark is present.
        && (annotation == NullableAnnotation.NotAnnotated || operation.SemanticModel?.GetTypeInfo(operation.Syntax, model.Cancel).Nullability.FlowState == NullableFlowState.NotNull);

    Item Part(IOperation place, IPropertySymbol? property, IOperation value, Item parent, string? name = null)
    {
        var part = Add(Form.Part, parent, place);
        part.Text = name ?? property!.Name;
        if (property is not null) part.Target = PropertyAim(property);
        part.A = Value(value, part);
        part.Leave = time++;
        return part;
    }

    List<Item> Arguments(IEnumerable<IArgumentOperation> arguments, Item parent)
    {
        var list = new List<Item>();
        foreach (var argument in arguments.OrderBy(a => a.Parameter!.Ordinal))
        {
            var item = argument.Parameter!.Type.TypeKind == TypeKind.Delegate ? Lambda(argument.Value, parent) : Value(argument.Value, parent);
            item.As = item.Form is Form.Lambda or Form.NotLambda ? null : TypeOf(argument.Parameter.Type);
            list.Add(item);
        }

        return list;
    }

    void Call(Item item, IInvocationOperation call)
    {
        item.Form = Form.Call;
        var aim = item.Target = MethodAim(call.TargetMethod);
        if (aim.Body is { } body)
        {
            if (!called.TryGetValue(code, out var bodies)) called[code] = bodies = [];
            bodies.Add(body);
        }

        var isQuery = ShapeOf(call.TargetMethod.ContainingType) is Shape.Table or Shape.Query or Shape.Ordered or Shape.InOrder;
        if (call.Instance is { } instance) item.On = isQuery ? Rows(instance, item) : Value(instance, item);
        List<Item> list;
        if (aim.Member == Member.QueryJoin)
        {
            var arguments = call.Arguments.OrderBy(a => a.Parameter!.Ordinal).ToList();
            list = [Rows(arguments[0].Value, item), .. Arguments(arguments.Skip(1), item)];
        }
        else
        {
            list = Arguments(call.Arguments, item);
        }

        List(item, list);
        if (aim.Member == Member.TableCollapse) item.Type = TypeOf(call.TargetMethod.TypeArguments[0]);
        (item.A, item.B, item.C, item.D) = (list.ElementAtOrDefault(0), list.ElementAtOrDefault(1), list.ElementAtOrDefault(2), list.ElementAtOrDefault(3));
        if (aim.Member == Member.TableSolveSequence && call.Instance?.Type is INamedTypeSymbol { TypeArguments: [var rows] } && TableOf(rows) is { } table) FindSequences(rows, table);
    }

    /// <summary>Finds the columns that divide a table into sequences.</summary>
    void FindSequences(ITypeSymbol rows, string table)
    {
        if (sequences.ContainsKey(table)) return;
        var found = sequences[table] = [];
        foreach (var assembly in new[] { model.Compilation.Assembly, rows.ContainingAssembly }.Distinct(SymbolEqualityComparer.Default))
            foreach (var type in model.TablesOf((IAssemblySymbol)assembly!))
                if (TableOf(type) is { } owner)
                    found.AddRange(model.Table(owner).Columns.Where(c => c.Type.Equals(new RangeType(table))).Select(c => (owner, type.Name, c.Name)));
    }

    Item Lambda(IOperation operation, Item parent)
    {
        while (operation is IDelegateCreationOperation or IConversionOperation)
            operation = operation is IDelegateCreationOperation creation ? creation.Target : ((IConversionOperation)operation).Operand;
        var item = Add(operation is IInvalidOperation ? Form.Invalid : operation is IAnonymousFunctionOperation ? Form.Lambda : Form.NotLambda, parent, operation);
        if (operation is IAnonymousFunctionOperation function)
        {
            foreach (var parameter in function.Symbol.Parameters) Declare(parameter, item, null, parameter.Ordinal).IsRef = parameter.Type.Is("Ref");
            if (function.Body.Operations is [IReturnOperation { ReturnedValue: { } value }])
            {
                // Only the first lambda of a second from says what to go through.
                var isExpanded = parent.Target?.Member == Member.QuerySelectMany && parent.First is null && function.Symbol.Parameters.Length == 1;
                item.A = Value(isExpanded ? Strip(value) : value, item);
                item.A.IsExpanded = isExpanded;
            }
        }

        item.Leave = time++;
        return item;
    }

    // Patterns.

    Item Case(IPatternOperation pattern, IOperation? guard, Item parent)
    {
        var item = Add(Form.Case, parent, pattern);
        item.A = Pattern(pattern, item);
        if (guard is not null) item.B = Value(guard, item);
        item.Leave = time++;
        return item;
    }

    Item Pattern(IPatternOperation pattern, Item parent)
    {
        var item = Add(Form.OtherPattern, parent, pattern);
        switch (pattern)
        {
            case IDiscardPatternOperation: item.Form = Form.Any; break;

            case INegatedPatternOperation not:
                item.Form = Form.Not;
                item.A = Pattern(not.Pattern, item);
                break;

            case IBinaryPatternOperation both:
                item.Form = Form.Both;
                item.Value = (long)both.OperatorKind;
                item.A = Pattern(both.LeftPattern, item);
                item.B = Pattern(both.RightPattern, item);
                break;

            case IConstantPatternOperation constant:
                item.Form = Form.Equal;
                item.A = Compared(constant.Value, item);
                break;

            case IRelationalPatternOperation relation:
                item.Form = Form.Compared;
                item.Value = (long)relation.OperatorKind;
                item.A = Value(relation.Value, item);
                break;

            case IDeclarationPatternOperation declaration:
                item.Form = Form.Declared;
                item.HasMore = declaration.MatchesNull;
                if (declaration.DeclaredSymbol is { } declared) item.Variable = Declare(declared, item, null);
                break;

            case IRecursivePatternOperation recursive:
                item.Form = Form.Parts;
                if (recursive.DeclaredSymbol is { } name) item.Variable = Declare(name, item, null);
                List(item, [
                    .. recursive.DeconstructionSubpatterns.Select((p, i) => Asked(p, p, null, $"Item{i + 1}", i)),
                    .. recursive.PropertySubpatterns.Select(p => Asked(p, p.Pattern, (p.Member as IPropertyReferenceOperation)?.Property, null, -1))]);
                break;
        }

        item.Leave = time++;
        return item;

        // Value says which part of several, and is below zero for one with a name.
        Item Asked(IOperation place, IPatternOperation inner, IPropertySymbol? property, string? name, int index)
        {
            var part = Add(property is null && name is null ? Form.OtherPattern : Form.Item, item, place);
            part.Text = name ?? property?.Name;
            part.Value = index;
            if (property is not null) part.Target = PropertyAim(property);
            part.A = Pattern(inner, part);
            part.Leave = time++;
            return part;
        }
    }

    /// <summary>What something is compared with. No value has no type here.</summary>
    Item Compared(IOperation constant, Item parent)
    {
        var content = constant is IConversionOperation { Operand: var operand } ? operand : constant;
        if (content.ConstantValue is not { HasValue: true, Value: null }) return Value(constant, parent);
        var item = Add(Form.Null, parent, constant);
        item.Leave = time++;
        return item;
    }

    // Statements.

    void Statements(IEnumerable<IOperation> operations, Item parent, Item block)
    {
        var list = new List<Item>();
        foreach (var operation in operations) Statement(operation, parent, block, list);
        List(parent, list);
    }

    /// <summary>A statement that has a list of its own, itself or in its braces.</summary>
    Item Own(IOperation operation, Item parent)
    {
        var item = Add(Form.Block, parent, operation);
        item.Block = item;
        Statements(operation is IBlockOperation block ? block.Operations : [operation], item, item);
        item.Leave = time++;
        return item;
    }

    void Statement(IOperation operation, Item parent, Item? block, List<Item> list)
    {
        if (operation is IVariableDeclarationGroupOperation group)
        {
            foreach (var declarator in group.Declarations.SelectMany(d => d.Declarators))
            {
                if (declarator.Symbol.IsConst) continue;
                var declared = Add(Form.Declare, parent, declarator);
                declared.Block = block;
                declared.HasMethod = declarator.Symbol.RefKind != RefKind.None;
                declared.Symbol = declarator.Symbol.Type;
                declared.Type = TypeOf(declarator.Symbol.Type);
                declared.Shape = ShapeOf(declarator.Symbol.Type);
                if (declarator.GetVariableInitializer() is { } initial) declared.A = Value(initial.Value, declared);
                declared.Variable = Declare(declarator.Symbol, declared, declared.Type);
                declared.Leave = time++;
                list.Add(declared);
            }

            return;
        }

        var item = Add(Form.OtherStatement, parent, operation);
        item.Block = block;
        list.Add(item);
        switch (operation)
        {
            case IBlockOperation inner:
                item.Form = Form.Block;
                Statements(inner.Operations, item, block!);
                break;

            case IReturnOperation { ReturnedValue: { } value }:
                item.Form = Form.Return;
                item.A = Value(value, item);
                break;

            case IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { IsRef: false } assignment }:
                item.Form = Form.Set;
                item.A = Goal(assignment.Target, item);
                item.B = Value(assignment.Value, item);
                break;

            case IExpressionStatementOperation { Operation: ICompoundAssignmentOperation compound }:
                Change(item, compound);
                break;

            case IExpressionStatementOperation { Operation: IIncrementOrDecrementOperation step }:
                Change(item, step);
                break;

            case IConditionalOperation condition:
                item.Form = Form.If;
                item.A = Value(condition.Condition, item);
                item.B = Own(condition.WhenTrue, item);
                if (condition.WhenFalse is { } otherwise) item.C = Own(otherwise, item);
                break;

            case ISwitchOperation choice:
                item.Form = Form.Choose;
                item.A = Value(choice.Value, item);
                var sections = choice.Cases.Select(section => Section(section, item)).ToList();
                List(item, [.. sections.OrderBy(s => s.HasMore)]);
                break;

            case IForLoopOperation loop:
                Loop(item, loop);
                break;

            case IBranchOperation { BranchKind: BranchKind.Break } branch:
                item.Form = Form.Break;
                item.HasMore = branch.GetCorrespondingOperation() is IForLoopOperation;
                break;

            case IBranchOperation { BranchKind: BranchKind.Continue }: item.Form = Form.Continue; break;
            case IEmptyOperation: item.Form = Form.Empty; break;
            case IInvalidOperation: item.Form = Form.Invalid; break;
            case ILoopOperation: item.Form = Form.OtherLoop; break;
            case IThrowOperation or IExpressionStatementOperation { Operation: IThrowOperation }: item.Form = Form.ThrowStatement; break;
            case IExpressionStatementOperation: item.Form = Form.Useless; break;
        }

        item.Leave = time++;
    }

    void Change(Item item, IOperation change)
    {
        if (change is ICompoundAssignmentOperation compound)
        {
            item.Form = Form.SetWith;
            (item.Value, item.HasMethod, item.IsLifted, item.IsChecked) = ((long)compound.OperatorKind, compound.OperatorMethod is not null, compound.IsLifted, compound.IsChecked);
            item.A = Goal(compound.Target, item);
            item.B = Value(compound.Value, item);
            return;
        }

        var step = (IIncrementOrDecrementOperation)change;
        item.Form = Form.Count;
        (item.Value, item.IsLifted, item.IsChecked) = (step.Kind == OperationKind.Increment ? 1 : -1, step.IsLifted, step.IsChecked);
        item.A = Goal(step.Target, item);
    }

    Item Goal(IOperation target, Item parent)
    {
        var item = Add(Form.Goal, parent, target);
        item.Variable = target switch { ILocalReferenceOperation local => VariableOf(local.Local), IParameterReferenceOperation parameter => VariableOf(parameter.Parameter), _ => null };
        item.Leave = time++;
        return item;
    }

    Item Section(ISwitchCaseOperation section, Item parent)
    {
        var item = Add(Form.Section, parent, section);
        var clauses = section.Clauses.Select(clause =>
        {
            var one = Add(Form.Clause, item, clause);
            switch (clause)
            {
                case IPatternCaseClauseOperation pattern: one.A = Case(pattern.Pattern, pattern.Guard, one); break;
                case IDefaultCaseClauseOperation or ISingleValueCaseClauseOperation:
                    one.A = Add(clause is IDefaultCaseClauseOperation ? Form.Otherwise : Form.Equal, one, clause);
                    if (clause is ISingleValueCaseClauseOperation single) one.A.A = Compared(single.Value, one.A);
                    one.A.Leave = time++;
                    break;
                default: one.Form = Form.OtherPattern; break;
            }

            one.Leave = time++;
            return one;
        }).ToList();
        List(item, clauses);
        item.A = clauses[^1];
        item.HasMore = section.Clauses.Any(c => c is IDefaultCaseClauseOperation);

        // What the clauses need is computed before the switch.
        item.Block = item;
        Statements(section.Body.SelectMany(o => o is IBlockOperation block ? block.Operations : [o]), item, item);
        item.Leave = time++;
        return item;
    }

    void Loop(Item item, IForLoopOperation loop)
    {
        item.Form = Form.Loop;
        if (loop.Before is [IVariableDeclarationGroupOperation { Declarations: [{ Declarators: [var declared] }] }])
        {
            if (declared.GetVariableInitializer() is { } initial) item.A = Value(initial.Value, item);
            item.Type = TypeOf(declared.Symbol.Type);
            item.Variable = Declare(declared.Symbol, item, item.Type);
        }

        if (loop.Condition is { } condition) item.B = Value(condition, item);
        if (loop.AtLoopBottom is [IExpressionStatementOperation { Operation: var step }] && step is ICompoundAssignmentOperation or IIncrementOrDecrementOperation)
        {
            item.C = Add(Form.Count, item, step);
            item.C.Block = null;
            Change(item.C, step);
            item.C.Leave = time++;
        }

        item.D = Own(loop.Body, item);
    }

    // What operations name.

    Aim New(ISymbol symbol, Aim aim)
    {
        aim.Number = aims.Count;
        aim.Name = symbol.Name;
        aim.In = symbol.ContainingType?.Name ?? "";
        aim.Of = ShapeOf(symbol.ContainingType);
        aims.Add(aim);
        return aimOf[symbol] = aim;
    }

    static Member MemberOf(ISymbol member)
    {
        var container = member.ContainingType;
        var isKnown = container is not null && (ShapeOf(container) != Shape.Other || container.Is("Arithmetic") || container.ToDisplayString() is "System.Math" or "System.Numerics.BitOperations");
        return isKnown && Enum.TryParse<Member>(container!.Name + member.Name, out var known) ? known : Member.None;
    }

    Aim TypeAim(ITypeSymbol type) =>
        aimOf.TryGetValue(type, out var known) ? known : New(type, new() { IsStatic = type.TypeKind == TypeKind.Struct, Shown = type.ToDisplayString(), Table = Model.IsTable(type) ? TableOf(type) : null });

    Aim PropertyAim(IPropertySymbol property)
    {
        if (aimOf.TryGetValue(property, out var known)) return known;
        var container = property.ContainingType;
        var aim = new Aim { IsStatic = property.IsStatic, Member = MemberOf(property) };

        // Columns and facts of a referenced row are extension properties that Canopy generates.
        if (container.ExtensionParameter is { } extended && extended.Type.Is("Ref"))
        {
            var target = ((INamedTypeSymbol)extended.Type).TypeArguments[0];
            var outer = container.ContainingType;
            if (target.SpecialType == SpecialType.System_Byte && outer.Is("ByteRows"))
            {
                aim.Member = Member.ByteOfRow;
            }
            else if (outer.Name == GeneratedNames.Columns(target))
            {
                aim.Table = TableOf(target);
                if (aim.Table is not null) aim.Member = property.Name == "Nesting" && model.Table(aim.Table) is FactTable { Nesting: > 0 } ? Member.NestingOfRow : Member.ColumnOfRow;
            }
            else if (model.FactGivenBy(outer) is { } fact && IsSound(fact.Name))
            {
                (aim.Member, aim.Table) = (Member.FactOfRow, fact.Name);
                types.Add(new RefType(fact.Name));
            }

            // It is written as if it were in the row, so it is no property of a class.
            aim.IsStatic = false;
        }
        else if (Model.IsTable(container))
        {
            (aim.Member, aim.Table) = (Member.Column, TableOf(container));
        }
        else if (container.TypeKind == TypeKind.Struct && TypeOf(container) is NamedType structure && model.Declaration(structure) is StructDeclaration)
        {
            (aim.Member, aim.Struct) = (Member.Column, structure);
        }

        return New(property, aim);
    }

    Aim FieldAim(IFieldSymbol field)
    {
        if (aimOf.TryGetValue(field, out var known)) return known;
        var aim = New(field, new() { IsStatic = field.IsStatic });

        // An element of a tuple has the name that every tuple gives it, whatever else it is called here.
        if (field.ContainingType.IsTupleType) aim.Shown = (field.CorrespondingTupleField ?? field).Name;
        return aim;
    }

    Aim MethodAim(IMethodSymbol method)
    {
        var symbol = method.OriginalDefinition;
        if (aimOf.TryGetValue(symbol, out var known)) return known;
        var aim = New(symbol, new() { IsStatic = method.IsStatic, Member = MemberOf(symbol), IsRule = method.Attribute("RuleAttribute") is not null });
        aim.IsOrdinary = method.MethodKind == MethodKind.Ordinary && !method.IsGenericMethod && !method.ContainingType.IsGenericType;
        if (!aim.IsStatic || aim.IsRule || !aim.IsOrdinary || ShapeOf(method.ContainingType) != Shape.Other) return aim;
        aim.Shown = method.ToDisplayString();
        var isDescription = method.ReturnType.Is("Write");
        if (!method.ReturnsVoid) aim.Result = TypeOf(method.ReturnType);
        if (!isDescription && !method.ReturnsVoid && aim.Result is null) return aim;
        if (method.DeclaringSyntaxReferences.Length > 0)
        {
            if (!codeOf.TryGetValue(method, out var body)) codes.Add(body = codeOf[method] = new(method, isDescription ? BodyKind.Description : BodyKind.Function, codes.Count));
            aim.Body = body;
            return aim;
        }

        if (aim.Member != Member.None) return aim;
        aim.IsGiven = model.HasGiven(method, isDescription);
        if (aim.IsGiven) aim.Shown = Names.Of(method);
        return aim;
    }

    // The tables.

    /// <summary>Puts all of it into the tables that rules read.</summary>
    public FlatTables Fill(RuleReading.Input input)
    {
        var flat = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, model.Table, name => model.Declaration(new(name))) { HasNumbers = true };
        string[] words = ["Row", "Position", "Before", "After", "Group", "End", "Steps"];
        foreach (var word in words) flat.Learn(word);
        foreach (var type in types) flat.LearnType(type);
        flat.LearnTable(Model.Bytes.Name);
        foreach (var one in items.Where(i => i.Text is not null)) flat.Learn(one.Text!);
        foreach (var variable in variables) flat.Learn(variable.Name);
        foreach (var aim in aims)
        {
            foreach (var text in (string[])[aim.Name, aim.In, aim.Shown]) flat.Learn(text);
            if (aim.Table is not null) flat.LearnTable(aim.Table);
        }

        foreach (var one in codes)
        {
            flat.Learn(one.Name);
            flat.Learn(one.Method.Name);
            if (one.Fact is not null) flat.LearnTable(one.Fact);
        }

        foreach (var (table, columns) in sequences)
        {
            flat.Learn(LastName(table));
            foreach (var (owner, own, _) in columns)
            {
                flat.LearnTable(owner);
                flat.Learn(own);
            }
        }

        flat.Fill();

        // Rules ask for the types of rows, of what may be missing, and of sets.
        foreach (var type in types) WithOptional(type);
        foreach (var table in flat.Tables)
        {
            WithOptional(new RefType(table.Name));
            foreach (var column in table.Columns) WithOptional(column.Type);
            if (table is FactTable { Combine: Combining.Union } set) flat.TypeOf(new SetType(set.Columns[set.Keys].Type));
        }

        flat.FillNumbers(input.EnumNumber);
        var wordsOf = input.Words.Add(new(flat.NameOf("Row"), flat.NameOf("Position"), flat.NameOf("Before"), flat.NameOf("After"), flat.NameOf("Group"), flat.NameOf("End"), flat.NameOf("Steps")));
        var (bodies, rows, named, targets) = (input.Body.Reserve(codes.Count), input.Operation.Reserve(items.Count), input.Variable.Reserve(variables.Count), input.Referent.Reserve(aims.Count));
        for (var i = 0; i < SlotCount; i++) input.Slot.Add(new(true, i));
        foreach (var (table, columns) in sequences)
            foreach (var (owner, own, column) in columns)
                input.RangeColumn.Add(new(flat.TableOf(table), flat.TableOf(owner), ColumnOf(owner, column)!, flat.NameOf(LastName(table)), flat.NameOf(own)));

        foreach (var one in codes)
        {
            var method = one.Method;
            var isPlain = method.IsStatic && !method.IsGenericMethod
                && (one.Kind == BodyKind.Rule ? !method.ContainingType.IsGenericType : !(method.IsAbstract || method.IsExtern || method.IsAsync));
            input.Body[bodies[one.Number]] = new(
                one.Kind, flat.NameOf(one.Name), flat.NameOf(method.Name), one.Returns, one.Result is null ? null : flat.TypeOf(one.Result), one.Fact is null ? null : flat.TableOf(one.Fact),
                isPlain, !method.ReturnsVoid, method.ReturnType.TypeKind == TypeKind.Error, rows[one.Root.Number], flat.TypeOf(Always[0]), flat.TypeOf(Always[1]), flat.TypeOf(Always[2]), wordsOf);
        }

        foreach (var one in variables)
            input.Variable[named[one.Number]] = new(flat.NameOf(one.Name), At(one.By), one.Place, one.Type is null ? null : flat.TypeOf(one.Type), one.Table is null ? null : flat.TableOf(one.Table), one.IsRef);
        foreach (var one in aims)
            input.Referent[targets[one.Number]] = new(
                one.Member, one.Of, flat.NameOf(one.Name), flat.NameOf(one.In), flat.NameOf(one.Shown), one.Table is null ? null : flat.TableOf(one.Table),
                one.Table is not null ? ColumnOf(one.Table, one.Name) : one.Struct is not null ? FieldOf(one.Struct, one.Name) : null,
                one.Body is null ? null : bodies[one.Body.Number], one.Result is null ? null : flat.TypeOf(one.Result), one.IsStatic, one.IsRule, one.IsGiven, one.IsOrdinary);
        foreach (var one in items)
            input.Operation[rows[one.Number]] = new(
                bodies[one.In.Number], one.Form, one.Enter, one.Leave, one.Type is null ? null : flat.TypeOf(one.Type), one.As is null ? null : flat.TypeOf(one.As), one.Shape,
                one.Text is null ? null : flat.NameOf(one.Text), one.Value, one.Target is null ? null : targets[one.Target.Number], one.Variable is null ? null : named[one.Variable.Number],
                At(one.Parent), At(one.On), At(one.A), At(one.B), At(one.C), At(one.D), At(one.First), At(one.Last), At(one.Next), At(one.Before), one.Place, At(one.Block),
                one.IsRows, one.IsExpanded, one.IsPresent, one.IsRow, one.HasMethod, one.IsLifted, one.IsChecked, one.IsIdentity, one.HasMore);
        return flat;

        static string LastName(string name) => name[(name.LastIndexOf('.') + 1)..];

        Ref<Operation>? At(Item? item) => item is null ? null : rows[item.Number];

        void WithOptional(PlanType type)
        {
            flat.TypeOf(type);
            if (type is not (OptionalType or SetType)) flat.TypeOf(new OptionalType(type));
            if (type is OptionalType inside) flat.TypeOf(inside.Of);
            if (type is SetType set) WithOptional(set.Of);
            if (type is NamedType structure && model.Declaration(structure) is StructDeclaration known)
                foreach (var field in known.Fields) WithOptional(field.Type);
        }

        Ref<Field>? ColumnOf(string table, string name) => Find(input.Declared[flat.TableOf(table)].Columns, model.Table(table).Columns, name);

        Ref<Field>? FieldOf(NamedType type, string name) => Find(input.Typed[flat.TypeOf(type)].Fields, ((StructDeclaration)model.Declaration(type)).Fields, name);

        static Ref<Field>? Find(Range<Field> places, Seq<Column> columns, string name)
        {
            for (var i = 0; i < columns.Count; i++)
                if (columns[i].Name == name) return places[i];
            return null;
        }
    }

    /// <summary>How many parts something has at most, besides its lists. It is also how many slots rules go through.</summary>
    const int SlotCount = 14;
}
