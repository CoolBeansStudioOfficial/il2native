using Canopy.Compiler.Plan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>
/// Reads one rule or row function from the C# compiler's understanding of it. This part reads expressions.
/// </summary>
sealed partial class RuleReader(Model model, IMethodSymbol method)
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);
    static readonly PrimitiveType I32 = new(Primitive.I32);
    static readonly PrimitiveType I64 = new(Primitive.I64);
    static readonly Const True = new(Bool, "true");

    readonly Dictionary<ISymbol, Value> scope = new(SymbolEqualityComparer.Default);
    readonly Stack<Expr> conditional = new();
    int locals;

    /// <summary>In a row function, the assignments that come before the statement being read.</summary>
    List<Statement>? before;

    Local New(PlanType type) => new(type, locals++);

    static Rejected Refuse(DiagnosticDescriptor problem, IOperation operation, string message) =>
        new(problem, operation.Syntax.GetLocation(), message);

    static Rejected Unsupported(IOperation operation, string message) => Refuse(Problems.Operation, operation, message);

    PlanType TypeOf(IOperation operation) => model.Type(operation.Type ?? throw new NotCSharp(), operation.Syntax.GetLocation());

    /// <summary>Reads an expression that has a single value.</summary>
    Expr ReadExpr(IOperation operation) => Read(operation) switch
    {
        Single single => single.Expr,
        _ => throw Unsupported(operation, "This stands for several values. Use one of its parts."),
    };

    /// <summary>Reads an expression where a value of a type is needed. A reference may stand for an optional one.</summary>
    Expr ReadAs(PlanType type, IOperation operation) => Fit(ReadExpr(operation), type, operation);

    static Expr Fit(Expr value, PlanType type, IOperation place) =>
        value.Type.Equals(type) ? value
        : type is OptionalType optional && optional.Of.Equals(value.Type) ? new Some(type, value)
        : value.Type is OptionalType missing && missing.Of.Equals(type) ? throw MayBeMissing(place)
        : throw Unsupported(place, "This value has the wrong type here.");

    static Rejected MayBeMissing(IOperation place) =>
        Unsupported(place, "The value may be missing. Use a second from, ?? or an is { } pattern.");

    /// <summary>
    /// Reads an expression. Where the C# compiler has shown that an optional reference is present, it stands for the
    /// reference itself. For variables of a query the compiler calls every reference present without having looked, and
    /// then their declarations say nothing about null.
    /// </summary>
    Value Read(IOperation operation)
    {
        var value = ReadAny(operation);
        return value is Single { Expr: { Type: OptionalType { Of: RefType } } optional }
            && operation switch
            {
                ILocalReferenceOperation { Local: var local } => local.NullableAnnotation,
                IParameterReferenceOperation { Parameter: var parameter } => parameter.NullableAnnotation,
                IPropertyReferenceOperation { Property: var property } => property.NullableAnnotation,
                _ => NullableAnnotation.None,
            } != NullableAnnotation.None
            && operation.SemanticModel?.GetTypeInfo(operation.Syntax, model.Cancel).Nullability.FlowState == NullableFlowState.NotNull
                ? new Single(Unwrap(optional))
                : value;
    }

    Value ReadAny(IOperation operation)
    {
        model.Cancel.ThrowIfCancellationRequested();
        if (operation.ConstantValue is { HasValue: true, Value: { } constant } && operation.Type is not null)
            return new Single(Constant(operation, constant));
        if (operation is IDefaultValueOperation && operation.Type.Is("Range"))
            throw Unsupported(operation, "Only Canopy creates ranges, so that they always refer to real rows.");
        if (operation.Type.Is("Ref") && operation is IDefaultValueOperation or IConversionOperation { Operand.ConstantValue: { HasValue: true, Value: null } })
            return new Single(new None(new OptionalType(model.Type(operation.Type!.WithNullableAnnotation(NullableAnnotation.NotAnnotated), null))));

        if (operation.Type.Is("Write")) return new Written(ReadPieces(operation));

        switch (operation)
        {
            case IInvalidOperation: throw new NotCSharp();
            case IParenthesizedOperation inner: return Read(inner.Operand);
            case IConversionOperation conversion: return ReadConversion(conversion);
            case IParameterReferenceOperation parameter: return Lookup(parameter.Parameter, operation);
            case ILocalReferenceOperation local: return Lookup(local.Local, operation);
            case IPropertyReferenceOperation property: return ReadProperty(property);
            case IFieldReferenceOperation field: return ReadField(field);
            case IInvocationOperation call: return ReadCall(call);
            case IObjectCreationOperation creation: return ReadCreation(creation);
            case IUnaryOperation unary: return new Single(ReadUnary(unary));
            case IBinaryOperation binary: return new Single(ReadBinary(binary));
            case IIsPatternOperation test: return new Single(Matches(test.Pattern, Read(test.Value)));
            case ISwitchExpressionOperation choice: return ReadSwitch(choice);
            case IDefaultValueOperation: return new Single(Default(TypeOf(operation), operation));

            case IAnonymousObjectCreationOperation anonymous:
                return new Parts([.. anonymous.Initializers.OfType<ISimpleAssignmentOperation>()
                    .Select(a => (((IPropertyReferenceOperation)a.Target).Property.Name, Read(a.Value)))]);

            case ITupleOperation tuple:
                return new Parts([.. tuple.Elements.Select((e, i) => ($"Item{i + 1}", Read(e)))]);

            case IConditionalOperation { WhenFalse: { } whenFalse } conditional when operation.Type is not null:
                return Select(ReadExpr(conditional.Condition), Read(conditional.WhenTrue), Read(whenFalse), operation);

            case ICoalesceOperation coalesce:
                var optional = ReadExpr(coalesce.Value);
                var fallback = Read(coalesce.WhenNull);
                if (optional.Type is not OptionalType) return new Single(optional);
                var present = fallback is Single { Expr.Type: OptionalType } ? optional : Unwrap(optional);
                return Select(new HasValue(Bool, optional), new Single(present), fallback, operation);

            case IConditionalAccessOperation access:
                var receiver = ReadExpr(access.Operation);
                conditional.Push(Unwrap(receiver));
                var member = ReadExpr(access.WhenNotNull);
                conditional.Pop();
                var type = member.Type is OptionalType ? member.Type : new OptionalType(member.Type);
                return new Single(new Choose(
                    type, new HasValue(Bool, receiver), member.Type is OptionalType ? member : new Some(type, member),
                    new None(type)));

            case IConditionalAccessInstanceOperation: return new Single(this.conditional.Peek());

            case IWithOperation with:
                var original = ReadExpr(with.Operand);
                if (original.Type is not NamedType structure) throw Unsupported(operation, "Only small structs can be copied with changes.");
                var changes = with.Initializer.Initializers.OfType<ISimpleAssignmentOperation>()
                    .ToDictionary(a => ((IPropertyReferenceOperation)a.Target).Property.Name, a => ReadExpr(a.Value));
                return new Single(new Make(structure, Fields(structure).Select(f =>
                    changes.TryGetValue(f.Name, out var changed) ? changed : new FieldOf(f.Type, original, f.Name)).ToSeq()));

            case IAssignmentOperation or IIncrementOrDecrementOperation:
                throw Refuse(Problems.SideEffect, operation, "Assignments are allowed only as statements of a row function.");
            case IThrowOperation:
                throw Unsupported(operation, "Rules cannot throw. A row function always has a result.");
            case ITranslatedQueryOperation:
                throw Unsupported(operation, "A query cannot be used as a value. Give its result to another rule as a fact.");
            case ILiteralOperation: throw Unsupported(operation, "Rules have no strings or null objects. Text is a Range<byte>.");
        }

        throw Unsupported(
            operation,
            $"Rules cannot use this ({operation.Kind}). They have arithmetic, conditions, switch expressions, row functions and references.");
    }

    Seq<Column> Fields(NamedType type) =>
        model.Declaration(type) is StructDeclaration structure ? structure.Fields : Seq<Column>.Empty;

    Expr Constant(IOperation operation, object constant)
    {
        var type = TypeOf(operation);
        var text = constant switch
        {
            bool b => b ? "true" : "false",
            float f => BitConverter.ToUInt32(BitConverter.GetBytes(f), 0).ToString(),
            double d => ((ulong)BitConverter.DoubleToInt64Bits(d)).ToString(),
            _ => System.Convert.ToString(constant, System.Globalization.CultureInfo.InvariantCulture)!,
        };
        return new Const(type, text);
    }

    Expr Default(PlanType type, IOperation operation) => type switch
    {
        PrimitiveType { Kind: Primitive.Bool } => new Const(type, "false"),
        PrimitiveType => new Const(type, "0"),
        NamedType named when model.Declaration(named) is EnumDeclaration => new Const(type, "0"),
        NamedType named => new Make(type, Fields(named).Select(f => Default(f.Type, operation)).ToSeq()),
        OptionalType => new None(type),
        _ => throw Unsupported(operation, "Only Canopy creates references, so that they always refer to real rows."),
    };

    Value Lookup(ISymbol symbol, IOperation operation) =>
        scope.TryGetValue(symbol, out var value)
            ? value
            : throw Refuse(Problems.SideEffect, operation, $"{symbol.Name} is outside this rule. A rule sees only its own parameters.");

    static Expr Unwrap(Expr optional) => optional is Some some ? some.Value : new ValueOf(((OptionalType)optional.Type).Of, optional);

    /// <summary>Chooses between two values part by part.</summary>
    Value Select(Expr condition, Value ifTrue, Value ifFalse, IOperation operation)
    {
        if (ifTrue is Single { Expr: var a } && ifFalse is Single { Expr: var b })
        {
            var type = b.Type is OptionalType ? b.Type : a.Type;
            return new Single(new Choose(type, condition, Fit(a, type, operation), Fit(b, type, operation)));
        }

        if (ifTrue is Written p1 && ifFalse is Written p2)
            return new Written(p1.Pieces.Equals(p2.Pieces) ? p1.Pieces : Seq.Of<Piece>(new ChoosePiece(condition, p1.Pieces, p2.Pieces)));

        if (ifTrue is Parts x && ifFalse is Parts y && x.Row == y.Row && x.Items.Count == y.Items.Count)
            return new Parts([.. x.Items.Zip(y.Items, (p, q) => (p.Name, Select(condition, p.Value, q.Value, operation)))], x.Row);
        throw Unsupported(operation, "Both sides must have the same parts.");
    }

    Value ReadConversion(IConversionOperation conversion)
    {
        if (conversion.OperatorMethod is not null)
            throw Unsupported(conversion, "Rules cannot use conversions that a type defines.");
        var isNullable = conversion.Type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        if (isNullable && conversion.Operand.ConstantValue is { HasValue: true, Value: null })
            return new Single(new None(TypeOf(conversion)));
        var operand = Read(conversion.Operand);
        if (operand is not Single { Expr: var value } || conversion.Conversion.IsIdentity
            || conversion.Type.Is("Ref") || conversion.Type.Is("Range")) return operand;

        var type = TypeOf(conversion);
        if (type.Equals(value.Type)) return operand;
        if (type is OptionalType optional)
            return optional.Of.Equals(value.Type)
                ? new Single(new Some(type, value))
                : value.Type is not OptionalType && IsNumber(optional.Of) && IsNumber(value.Type)
                    ? new Single(new Some(type, new Plan.Convert(optional.Of, value)))
                    : throw Unsupported(conversion, "This conversion of an optional value is not available.");
        if (value.Type is OptionalType)
            throw MayBeMissing(conversion);
        if (!IsNumber(type) || !IsNumber(value.Type))
            throw Unsupported(conversion, $"Rules cannot convert to {conversion.Type!.ToDisplayString()}.");
        if (conversion.IsChecked)
            throw Unsupported(conversion, "A checked conversion may throw. A row function always has a result.");
        return new Single(new Plan.Convert(type, value));
    }

    bool IsNumber(PlanType type) =>
        type is PrimitiveType { Kind: not Primitive.Bool }
        || (type is NamedType named && model.Declaration(named) is EnumDeclaration);

    Value ReadProperty(IPropertyReferenceOperation reference)
    {
        var property = reference.Property;
        var container = property.ContainingType;

        // Columns and facts of a referenced row are extension properties that Canopy generates.
        if (container.ExtensionParameter is { } extended && extended.Type.Is("Ref") && reference.Instance is { } instance)
        {
            var target = ((INamedTypeSymbol)extended.Type).TypeArguments[0];
            var outer = container.ContainingType;
            var row = ReadExpr(instance);
            if (row.Type is not RefType) throw MayBeMissing(instance);
            if (target.SpecialType == SpecialType.System_Byte && outer.Is("ByteRows")) return ByValue(row);
            if (outer.Name == GeneratedNames.Columns(target))
                return new Single(property.Name == "Nesting" && model.Table(target) is FactTable { Nesting: > 0 } nested
                    ? new NestingOf(I32, row, nested.Name)
                    : ColumnOfRow(row, property.Name));
            if (model.FactGivenBy(outer) is { } fact) return new Single(FactOfRow(row, fact));
        }

        if (property.IsStatic || reference.Instance is not { } owner)
            throw Refuse(Problems.SideEffect, reference, $"{property.Name} is outside this rule. A rule sees only its own parameters.");
        if (owner.Type!.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return property.Name == "HasValue"
                ? new Single(new HasValue(Bool, ReadExpr(owner)))
                : throw MayBeMissing(reference);

        var value = Read(owner);
        switch (value)
        {
            case Written written when property.Name == "Size": return new Single(SizeOf(written.Pieces));
            case Parts parts when parts[property.Name] is { } part: return part;
            case Grouped group when property.Name == "Key": return group.Key;
            case Single { Expr: var expr }:
                if (container.Is("Range") && property.Name == "Count") return new Single(new RangeCount(I32, expr));
                if (container.Is("Set") && property.Name == "IsUnknown") return new Single(new SetIsUnknown(Bool, expr));
                if (expr.Type is RefType && Model.IsTable(container)) return new Single(ColumnOfRow(expr, property.Name));
                if (expr.Type is NamedType named && Fields(named).FirstOrDefault(f => f.Name == property.Name) is { } field)
                    return new Single(expr is Make make
                        ? make.Fields[Fields(named).ToList().IndexOf(field)]
                        : new FieldOf(field.Type, expr, field.Name));
                break;
        }

        throw Unsupported(reference, $"Rules cannot use {container.Name}.{property.Name} here.");
    }

    ColumnOf ColumnOfRow(Expr row, string name)
    {
        var table = ((RefType)row.Type).Table;
        return new(model.Table(table).Columns.First(c => c.Name == name).Type, row, table, name);
    }

    static FactOf FactOfRow(Expr row, FactTable fact)
    {
        var value = fact.HasValue ? fact.Columns[fact.Keys].Type : Bool;
        return new(
            fact.Combine switch
            {
                Combining.Any or Combining.All or Combining.Sum => value,
                Combining.Union => new SetType(value),
                _ => new OptionalType(value),
            },
            row, fact.Name);
    }

    /// <summary>What a range variable stands for when a table is read row by row. A byte is its own value.</summary>
    static Single ByValue(Expr row) =>
        new(((RefType)row.Type).Table == Model.Bytes.Name
            ? new ColumnOf(Model.Bytes.Columns[0].Type, row, Model.Bytes.Name, Model.Bytes.Columns[0].Name)
            : row);

    Value ReadField(IFieldReferenceOperation reference)
    {
        if (reference.Instance is { } instance && reference.Field.ContainingType.IsTupleType
            && Read(instance) is Parts tuple
            && tuple[(reference.Field.CorrespondingTupleField ?? reference.Field).Name] is { } item) return item;
        throw Refuse(Problems.SideEffect, reference, $"{reference.Field.Name} is outside this rule. Use a const, or give it to the rule in a table.");
    }

    Value ReadCreation(IObjectCreationOperation creation)
    {
        var type = creation.Type!;
        if (creation.Initializer is not null)
            throw Unsupported(creation, "Give every column in the constructor.");
        if (Model.IsTable(type))
        {
            var table = model.Table(type);
            var values = Arguments(creation.Arguments);
            return values.Count == table.Columns.Count
                ? new Parts([.. table.Columns.Zip(values, (c, v) => (c.Name, v))], table.Name)
                : throw Unsupported(creation, "Give every column in the constructor.");
        }

        if (type.TypeKind == TypeKind.Struct && TypeOf(creation) is NamedType structure
            && creation.Arguments.Length == Fields(structure).Count)
            return new Single(new Make(structure, creation.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => ReadExpr(a.Value)).ToSeq()));
        throw Unsupported(creation, $"Rules cannot create {type.ToDisplayString()}. They have no objects, and create only facts and small structs.");
    }

    List<Value> Arguments(IEnumerable<IArgumentOperation> arguments) =>
        [.. arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => Read(a.Value))];

    Value ReadCall(IInvocationOperation call)
    {
        var target = call.TargetMethod;
        var container = target.ContainingType;
        if (call.Instance is { } instance)
        {
            if (Read(instance) is Grouped group) return ReadTotal(call, group);
            if (container.Is("Range") && target.Name == "At")
            {
                var range = ReadExpr(instance);
                return new Single(new RangeAt(
                    new OptionalType(new RefType(((RangeType)range.Type).Table)), range, ReadExpr(call.Arguments[0].Value)));
            }

            if (container.Is("Range") && target.Name == "Contains")
            {
                var range = ReadExpr(instance);
                return new Single(new RangeContains(
                    Bool, range, ReadAs(new RefType(((RangeType)range.Type).Table), call.Arguments[0].Value)));
            }

            if (container.Is("Range") && target.Name == "IndexOf")
            {
                var range = ReadExpr(instance);
                return new Single(new RangeIndex(
                    new OptionalType(I32), range, ReadAs(new RefType(((RangeType)range.Type).Table), call.Arguments[0].Value)));
            }

            if (container.Is("Range") && target.Name == "Part")
            {
                var range = ReadExpr(instance);
                var values = Arguments(call.Arguments).ConvertAll(a => ((Single)a).Expr);
                return new Single(new RangePart(range.Type, range, values[0], values[1]));
            }

            if (container.Is("Set") && target.Name == "Contains")
            {
                var set = ReadExpr(instance);
                return new Single(new SetContains(Bool, set, ReadAs(((SetType)set.Type).Of, call.Arguments[0].Value)));
            }

            throw Unsupported(call, $"Rules cannot call {container.Name}.{target.Name} here.");
        }

        if (target.Attribute("RuleAttribute") is not null)
            throw Unsupported(call, $"{target.Name} is a rule. Read the facts it produces instead of calling it.");

        if (container.Is("Arithmetic") || container.ToDisplayString() is "System.Math" or "System.Numerics.BitOperations")
            if (ReadKnownFunction(call, [.. Arguments(call.Arguments).OfType<Single>().Select(s => s.Expr)]) is { } known)
                return new Single(known);

        if (target.MethodKind != MethodKind.Ordinary || target.IsGenericMethod || container.IsGenericType)
            throw Unsupported(call, $"{target.Name} is not a row function. Row functions are ordinary static methods without type parameters.");
        var result = model.Type(target.ReturnType, call.Syntax.GetLocation());
        var arguments = call.Arguments.OrderBy(a => a.Parameter!.Ordinal)
            .Select(a => ReadAs(model.Type(a.Parameter!.Type, a.Syntax.GetLocation()), a.Value)).ToSeq();
        return new Single(new Call(result, model.Function(target, call.Syntax.GetLocation()), arguments));
    }

    Expr? ReadKnownFunction(IInvocationOperation call, List<Expr> values)
    {
        var type = TypeOf(call);
        if (type is not PrimitiveType { Kind: not (Primitive.F32 or Primitive.F64) }) return null;
        return (call.TargetMethod.ContainingType.Name, call.TargetMethod.Name) switch
        {
            ("Arithmetic", "Divide") => new SafeDivide(type, false, values[0], values[1], values[2]),
            ("Arithmetic", "Remainder") => new SafeDivide(type, true, values[0], values[1], values[2]),
            ("Arithmetic", "AddSaturating") => new Binary(type, BinaryKind.AddSaturating, values[0], values[1]),
            ("Arithmetic", "SubtractSaturating") => new Binary(type, BinaryKind.SubtractSaturating, values[0], values[1]),
            ("Math", "Min") => new Binary(type, BinaryKind.Min, values[0], values[1]),
            ("Math", "Max") => new Binary(type, BinaryKind.Max, values[0], values[1]),
            ("BitOperations", "PopCount") => new Unary(type, UnaryKind.PopCount, values[0]),
            ("BitOperations", "LeadingZeroCount") => new Unary(type, UnaryKind.LeadingZeros, values[0]),
            ("BitOperations", "TrailingZeroCount") => new Unary(type, UnaryKind.TrailingZeros, values[0]),
            ("BitOperations", "RotateLeft") => new Binary(type, BinaryKind.RotateLeft, values[0], values[1]),
            ("BitOperations", "RotateRight") => new Binary(type, BinaryKind.RotateRight, values[0], values[1]),
            _ => null,
        };
    }

    Expr ReadUnary(IUnaryOperation unary)
    {
        if (unary.OperatorMethod is not null || unary.IsLifted) throw Unsupported(unary, "This operator is not available in rules.");
        if (unary.IsChecked) throw Unsupported(unary, "Checked arithmetic may throw. A row function always has a result.");
        var value = ReadExpr(unary.Operand);
        return unary.OperatorKind switch
        {
            UnaryOperatorKind.Not when value.Type.Equals(Bool) => new Unary(Bool, UnaryKind.Not, value),
            UnaryOperatorKind.Minus => new Unary(value.Type, UnaryKind.Negate, value),
            UnaryOperatorKind.BitwiseNegation => new Unary(value.Type, UnaryKind.Complement, value),
            UnaryOperatorKind.Plus => value,
            _ => throw Unsupported(unary, "This operator is not available in rules."),
        };
    }

    Expr ReadBinary(IBinaryOperation binary)
    {
        var isEquality = binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals;
        var left = ReadExpr(binary.LeftOperand);
        var right = ReadExpr(binary.RightOperand);

        // A comparison with null asks whether there is a value.
        if (isEquality && (left is None || right is None))
        {
            var has = new HasValue(Bool, left is None ? right : left);
            return binary.OperatorKind == BinaryOperatorKind.NotEquals ? has : new Unary(Bool, UnaryKind.Not, has);
        }

        if (isEquality && left.Type is OptionalType != right.Type is OptionalType)
        {
            var either = left.Type is OptionalType ? left.Type : right.Type;
            (left, right) = (Fit(left, either, binary), Fit(right, either, binary));
        }

        // Comparing with a missing value is false.
        if (binary.IsLifted && binary.OperatorKind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual
            or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual)
        {
            var (hasLeft, first) = Inside(new Single(left));
            var (hasRight, second) = Inside(new Single(right));
            return And(And(hasLeft, hasRight), Combine(binary.OperatorKind, Only(first, binary), Only(second, binary), Bool, binary));
        }

        if (binary.IsLifted && !isEquality)
            throw Unsupported(binary, "A value may be missing. Use a second from, ?? or an is { } pattern before computing with it.");
        if (binary.OperatorMethod is not null
            && !(isEquality && left.Type is RefType or RangeType or OptionalType or NamedType))
            throw Unsupported(binary, "Rules cannot use operators that a type defines.");
        if (isEquality && left.Type is RefType && Model.IsTable(binary.LeftOperand.Type!)
            && binary.LeftOperand.Type!.SpecialType == SpecialType.None)
            throw Unsupported(binary, "Compare references to rows, not whole rows. Table.Rows gives references.");
        if (binary.IsChecked) throw Unsupported(binary, "Checked arithmetic may throw. A row function always has a result.");
        return Combine(binary.OperatorKind, left, right, TypeOf(binary), binary);
    }

    Expr Combine(BinaryOperatorKind kind, Expr left, Expr right, PlanType type, IOperation place)
    {
        var isFloat = left.Type is PrimitiveType { Kind: Primitive.F32 or Primitive.F64 };
        if (kind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder && !isFloat && !CannotFail(right))
            throw Refuse(
                Problems.Division, place,
                "The divisor may be zero or -1. Use Arithmetic.Divide or Arithmetic.Remainder, which state the result for zero, "
                + "or divide by a constant or by Math.Max(..., 1).");
        return new Binary(type, kind switch
        {
            BinaryOperatorKind.Add => BinaryKind.Add,
            BinaryOperatorKind.Subtract => BinaryKind.Subtract,
            BinaryOperatorKind.Multiply => BinaryKind.Multiply,
            BinaryOperatorKind.Divide => BinaryKind.Divide,
            BinaryOperatorKind.Remainder when !isFloat => BinaryKind.Remainder,
            BinaryOperatorKind.And or BinaryOperatorKind.ConditionalAnd => BinaryKind.And,
            BinaryOperatorKind.Or or BinaryOperatorKind.ConditionalOr => BinaryKind.Or,
            BinaryOperatorKind.ExclusiveOr => BinaryKind.Xor,
            BinaryOperatorKind.LeftShift => BinaryKind.ShiftLeft,
            BinaryOperatorKind.RightShift => BinaryKind.ShiftRight,
            BinaryOperatorKind.UnsignedRightShift => BinaryKind.ShiftRightUnsigned,
            BinaryOperatorKind.Equals => BinaryKind.Equal,
            BinaryOperatorKind.NotEquals => BinaryKind.NotEqual,
            BinaryOperatorKind.LessThan => BinaryKind.Less,
            BinaryOperatorKind.LessThanOrEqual => BinaryKind.LessOrEqual,
            BinaryOperatorKind.GreaterThan => BinaryKind.Greater,
            BinaryOperatorKind.GreaterThanOrEqual => BinaryKind.GreaterOrEqual,
            _ => throw Unsupported(place, "This operator is not available in rules."),
        }, left, right);
    }

    static bool CannotFail(Expr divisor) => divisor switch
    {
        Const number => number.Value is not ("0" or "-1"),
        Binary { Kind: BinaryKind.Max } max => IsPositive(max.Left) || IsPositive(max.Right),
        Binary { Kind: BinaryKind.Or, Type: PrimitiveType { Kind: Primitive.U32 or Primitive.U64 } } or =>
            IsPositive(or.Left) || IsPositive(or.Right),
        _ => false,
    };

    static bool IsPositive(Expr expr) => expr is Const number && number.Value != "0" && !number.Value.StartsWith("-");

    Value ReadSwitch(ISwitchExpressionOperation choice)
    {
        var value = Bind(Read(choice.Value));
        var arms = choice.Arms.Select(arm =>
        {
            var condition = Matches(arm.Pattern, value);
            if (arm.Guard is { } guard) condition = And(condition, ReadExpr(guard));
            return (Condition: condition, Result: Read(arm.Value));
        }).ToList();
        if (!arms[arms.Count - 1].Condition.Equals(True))
            throw Unsupported(choice, "A switch expression throws when nothing matches. End it with _ => ...");
        var result = arms[arms.Count - 1].Result;
        for (var i = arms.Count - 2; i >= 0; i--) result = Select(arms[i].Condition, arms[i].Result, result, choice);
        return result;
    }

    static Expr And(Expr left, Expr right) =>
        left.Equals(True) ? right : right.Equals(True) ? left : new Binary(Bool, BinaryKind.And, left, right);

    /// <summary>In a row function, keeps a value in a variable of its own, as later assignments must not change it.</summary>
    Value Bind(Value value)
    {
        if (before is null || value is not Single { Expr: not Const } single) return value;
        var variable = New(single.Expr.Type);
        before.Add(new Assign(variable, single.Expr));
        return new Single(variable);
    }

    /// <summary>Whether a value matches a pattern. The variables of the pattern join the scope.</summary>
    Expr Matches(IPatternOperation pattern, Value value)
    {
        switch (pattern)
        {
            case IDiscardPatternOperation: return True;

            case INegatedPatternOperation not:
                return new Unary(Bool, UnaryKind.Not, Matches(not.Pattern, value));

            case IBinaryPatternOperation both:
                var left = Matches(both.LeftPattern, value);
                var right = Matches(both.RightPattern, value);
                return both.OperatorKind == BinaryOperatorKind.And ? And(left, right)
                    : left.Equals(True) || right.Equals(True) ? True
                    : new Binary(Bool, BinaryKind.Or, left, right);

            case IConstantPatternOperation constant: return IsConstant(value, constant.Value, pattern);

            case IRelationalPatternOperation relation:
                var (exists, number) = Inside(value);
                return And(exists, Combine(relation.OperatorKind, Only(number, pattern), ReadExpr(relation.Value), Bool, pattern));

            case IDeclarationPatternOperation { DeclaredSymbol: var declared, MatchesNull: var matchesNull }:
                var (there, content) = matchesNull ? (True, value) : Inside(value);
                if (declared is not null) scope[declared] = Bind(content);
                return there;

            case IRecursivePatternOperation recursive:
                var (condition, whole) = Inside(value);
                if (recursive.DeclaredSymbol is { } name) scope[name] = Bind(whole);
                for (var i = 0; i < recursive.DeconstructionSubpatterns.Length; i++)
                    condition = And(condition, Matches(recursive.DeconstructionSubpatterns[i], PartAt(whole, i, pattern)));
                foreach (var property in recursive.PropertySubpatterns)
                    condition = And(condition, Matches(property.Pattern, PartNamed(whole, property)));
                return condition;
        }

        throw Unsupported(pattern, "Rules cannot use this pattern.");
    }

    Expr IsConstant(Value value, IOperation constant, IOperation place)
    {
        var content = constant is IConversionOperation { Operand: var operand } ? operand : constant;
        if (content.ConstantValue is { HasValue: true, Value: null })
            return new Unary(Bool, UnaryKind.Not, new HasValue(Bool, Only(value, place)));
        var (present, inner) = Inside(value);
        return And(present, new Binary(Bool, BinaryKind.Equal, Only(inner, place), ReadExpr(constant)));
    }

    static Expr Only(Value value, IOperation place) =>
        value is Single single ? single.Expr : throw Unsupported(place, "This pattern needs a single value.");

    static (Expr Present, Value Value) Inside(Value value) =>
        value is Single { Expr: { Type: OptionalType } optional }
            ? (new HasValue(Bool, optional), new Single(Unwrap(optional)))
            : (True, value);

    Value PartAt(Value value, int index, IOperation place) => value switch
    {
        Parts parts when index < parts.Items.Count => parts.Items[index].Value,
        Single { Expr: { Type: NamedType type } expr } when index < Fields(type).Count =>
            new Single(new FieldOf(Fields(type)[index].Type, expr, Fields(type)[index].Name)),
        Single { Expr: { Type: RefType row } expr } when model.Table(row.Table) is var table && index < table.Columns.Count =>
            new Single(ColumnOfRow(expr, table.Columns[index].Name)),
        _ => throw Unsupported(place, "Rules cannot use this pattern."),
    };

    Value PartNamed(Value value, IPropertySubpatternOperation property)
    {
        var name = (property.Member as IPropertyReferenceOperation)?.Property.Name;
        return (name, value) switch
        {
            (not null, Parts parts) when parts[name] is { } part => part,
            (not null, Single { Expr: { Type: NamedType type } expr }) when Fields(type).FirstOrDefault(f => f.Name == name) is { } field =>
                new Single(new FieldOf(field.Type, expr, name)),
            (not null, Single { Expr: { Type: RefType row } expr }) when model.Table(row.Table).Columns.Any(c => c.Name == name) =>
                new Single(ColumnOfRow(expr, name)),
            _ => throw Unsupported(property, "Rules cannot use this pattern."),
        };
    }
}
