using Canopy.Compiler.Plan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>This part reads row functions.</summary>
sealed partial class RuleReader
{
    /// <summary>The most times a loop may run. It keeps a loop inside one row's share of the work.</summary>
    const int LoopLimit = 1024;

    public Function ReadFunction(string name)
    {
        var parameters = ReadParameters();
        var place = method.Place();
        if (method.ReturnsVoid)
            throw new Rejected(Problems.SideEffect, place, $"{method.Name} returns nothing, so it could only have side effects.");
        return new(name, parameters, model.Type(method.ReturnType, place), ReadBody(Body()));
    }

    /// <summary>Reads a row function that returns <c>Write</c>.</summary>
    public Description ReadDescription(string name) => new(name, ReadParameters(), Describe([Body()]));

    Seq<Piece> Describe(IReadOnlyList<IOperation> statements)
    {
        for (var i = 0; i < statements.Count; i++)
        {
            var rest = statements.Skip(i + 1);
            switch (statements[i])
            {
                case IEmptyOperation: break;
                case IBlockOperation block: return Describe([.. block.Operations, .. rest]);
                case IReturnOperation { ReturnedValue: { } value }: return ReadPieces(value);
                case IConditionalOperation condition:
                    return ((Written)Select(
                        ReadExpr(condition.Condition), new Written(Describe([condition.WhenTrue, .. rest])),
                        new Written(Describe(condition.WhenFalse is { } otherwise ? [otherwise, .. rest] : [.. rest])), condition)).Pieces;
                case IVariableDeclarationGroupOperation group:
                    foreach (var declarator in group.Declarations.SelectMany(d => d.Declarators))
                    {
                        if (declarator.Symbol.IsConst) continue;
                        if (declarator.GetVariableInitializer() is not { } initial || declarator.Symbol.RefKind != RefKind.None)
                            throw Unsupported(declarator, DescribesOnly);
                        scope[declarator.Symbol] = Read(initial.Value) is Single single
                            ? new Single(Fit(single.Expr, model.Type(declarator.Symbol.Type, declarator.Syntax.GetLocation()), declarator))
                            : Read(initial.Value);
                    }

                    break;
                case IInvalidOperation: throw new NotCSharp();
                default: throw Unsupported(statements[i], DescribesOnly);
            }
        }

        throw new NotCSharp();
    }

    const string DescribesOnly = "A row function that describes bytes has variables that never change, if and return. Compute other values in a function of their own.";

    Seq<Local> ReadParameters()
    {
        var place = method.Place();
        if (!method.IsStatic || method.IsAbstract || method.IsExtern || method.IsAsync || method.IsGenericMethod)
            throw new Rejected(Problems.Operation, place, $"{method.Name} is not a row function. Row functions are ordinary static methods.");
        var parameters = new List<Local>();
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind != RefKind.None)
                throw new Rejected(Problems.SideEffect, parameter.Place(), "Row functions take their arguments by value.");
            var local = New(model.Type(parameter.Type, parameter.Place()));
            parameters.Add(local);
            scope[parameter] = new Single(local);
        }

        return parameters.ToSeq();
    }

    IBlockOperation Body()
    {
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(model.Cancel);
        if (syntax.DescendantNodes().FirstOrDefault(n => n.IsKind(SyntaxKind.SuppressNullableWarningExpression)) is { } forced)
            throw new Rejected(
                Problems.Operation, forced.GetLocation(),
                "Rules cannot assume that a value is present. Use a second from, ?? or an is { } pattern.");
        return model.Semantics(syntax.SyntaxTree).GetOperation(syntax, model.Cancel) switch
        {
            IMethodBodyOperation body => body.BlockBody ?? body.ExpressionBody ?? throw new NotCSharp(),
            _ => throw new NotCSharp(),
        };
    }

    Seq<Statement> ReadBody(params IOperation[] operations)
    {
        var outer = before;
        var statements = before = [];
        foreach (var operation in operations) ReadStatement(operation, statements);
        before = outer;
        return statements.ToSeq();
    }

    void ReadStatement(IOperation operation, List<Statement> statements)
    {
        switch (operation)
        {
            case IBlockOperation block:
                foreach (var inner in block.Operations) ReadStatement(inner, statements);
                return;

            case IVariableDeclarationGroupOperation group:
                foreach (var declarator in group.Declarations.SelectMany(d => d.Declarators))
                {
                    if (declarator.Symbol.IsConst) continue;
                    if (declarator.Symbol.RefKind != RefKind.None) throw Refuse(Problems.SideEffect, declarator, "Rules have no ref variables.");
                    var variable = New(model.Type(declarator.Symbol.Type, declarator.Syntax.GetLocation()));
                    scope[declarator.Symbol] = new Single(variable);
                    if (declarator.GetVariableInitializer() is { } initial) statements.Add(new Assign(variable, ReadAs(variable.Type, initial.Value)));
                }

                return;

            case IReturnOperation { ReturnedValue: { } value }:
                statements.Add(new Return(ReadAs(model.Type(method.ReturnType, value.Syntax.GetLocation()), value)));
                return;

            case IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { IsRef: false } assignment }:
                var assigned = Variable(assignment.Target);
                statements.Add(new Assign(assigned, ReadAs(assigned.Type, assignment.Value)));
                return;

            case IExpressionStatementOperation { Operation: ICompoundAssignmentOperation compound }:
                var target = Variable(compound.Target);
                if (compound.OperatorMethod is not null || compound.IsLifted || compound.IsChecked)
                    throw Unsupported(compound, "This operator is not available in rules.");
                var right = ReadExpr(compound.Value);
                var isShift = compound.OperatorKind is BinaryOperatorKind.LeftShift or BinaryOperatorKind.RightShift or BinaryOperatorKind.UnsignedRightShift;
                var type = isShift ? Promoted(target.Type) : right.Type;
                statements.Add(new Assign(target, As(target.Type, Combine(compound.OperatorKind, As(type, target), right, type, compound))));
                return;

            case IExpressionStatementOperation { Operation: IIncrementOrDecrementOperation step }:
                if (step.IsChecked || step.IsLifted) throw Unsupported(step, "This operator is not available in rules.");
                var counter = Variable(step.Target);
                var wide = Promoted(counter.Type);
                if (!Model.IsInteger(counter.Type)) throw Unsupported(step, "Only integers can be counted up or down.");
                var kind = step.Kind == OperationKind.Increment ? BinaryKind.Add : BinaryKind.Subtract;
                statements.Add(new Assign(counter, As(counter.Type, new Binary(wide, kind, As(wide, counter), new Const(wide, "1")))));
                return;

            case IConditionalOperation condition:
                var test = ReadExpr(condition.Condition);
                statements.Add(new If(
                    test, ReadBody(condition.WhenTrue), condition.WhenFalse is { } otherwise ? ReadBody(otherwise) : Seq<Statement>.Empty));
                return;

            case ISwitchOperation choice:
                ReadSwitchStatement(choice, statements);
                return;

            case IForLoopOperation loop:
                statements.Add(ReadLoop(loop));
                return;

            case IBranchOperation { BranchKind: BranchKind.Break } branch when branch.GetCorrespondingOperation() is IForLoopOperation:
                statements.Add(new Break());
                return;

            case IBranchOperation { BranchKind: BranchKind.Continue }:
                statements.Add(new Continue());
                return;

            case IBranchOperation { BranchKind: BranchKind.Break }:
                throw Unsupported(operation, "Within a switch, break may only end a section.");

            case IEmptyOperation: return;
            case IInvalidOperation: throw new NotCSharp();
            case ILoopOperation: throw Unlimited(operation);
            case IThrowOperation or IExpressionStatementOperation { Operation: IThrowOperation }:
                throw Unsupported(operation, "Rules cannot throw. A row function always has a result.");
            case IExpressionStatementOperation:
                throw Refuse(Problems.SideEffect, operation, "This statement gives nothing back, so it could only have side effects.");
        }

        throw Unsupported(operation, "Row functions have locals, if, switch, return, and for loops with a constant limit.");
    }

    static Rejected Unlimited(IOperation loop) => Refuse(
        Problems.Unbounded, loop,
        $"A loop needs a constant limit of at most {LoopLimit}, as in for (var i = 0; i < 8; i++), and may not change its variable.");

    Local Variable(IOperation target) =>
        target is ILocalReferenceOperation or IParameterReferenceOperation && ReadAny(target) is Single { Expr: Local local }
            ? local
            : throw Refuse(Problems.SideEffect, target, "Rules never change anything but their own variables.");

    static PlanType Promoted(PlanType type) =>
        type is PrimitiveType { Kind: Primitive.I8 or Primitive.U8 or Primitive.I16 or Primitive.U16 } ? I32 : type;

    static Expr As(PlanType type, Expr value) => type.Equals(value.Type) ? value : new Plan.Convert(type, value);

    void ReadSwitchStatement(ISwitchOperation choice, List<Statement> statements)
    {
        var value = Bind(Read(choice.Value));
        var sections = new List<(Expr? Condition, Seq<Statement> Body)>();
        foreach (var section in choice.Cases)
        {
            Expr? condition = null;
            foreach (var clause in section.Clauses)
            {
                var matches = clause switch
                {
                    IDefaultCaseClauseOperation => True,
                    ISingleValueCaseClauseOperation single => IsConstant(value, single.Value, single),
                    IPatternCaseClauseOperation pattern => pattern.Guard is { } guard
                        ? And(Matches(pattern.Pattern, value), ReadExpr(guard))
                        : Matches(pattern.Pattern, value),
                    _ => throw Unsupported(clause, "Rules cannot use this case."),
                };
                condition = condition is null ? matches
                    : condition.Equals(True) || matches.Equals(True) ? True
                    : new Binary(Bool, BinaryKind.Or, condition, matches);
            }

            var body = section.Body.SelectMany(o => o is IBlockOperation block ? block.Operations : [o]).ToList();
            if (body.Count > 0 && body[body.Count - 1] is IBranchOperation { BranchKind: BranchKind.Break }) body.RemoveAt(body.Count - 1);
            sections.Add((section.Clauses.Any(c => c is IDefaultCaseClauseOperation) ? null : condition, ReadBody([.. body])));
        }

        // The default section runs when no other matches, wherever it is written.
        var chain = sections.FirstOrDefault(s => s.Condition is null).Body ?? Seq<Statement>.Empty;
        foreach (var section in sections.Where(s => s.Condition is not null).Reverse())
            chain = Seq.Of<Statement>(new If(section.Condition!, section.Body, chain));
        statements.AddRange(chain);
    }

    Loop ReadLoop(IForLoopOperation loop)
    {
        if (loop.Before is not [IVariableDeclarationGroupOperation { Declarations: [{ Declarators: [var declared] }] }]
            || declared.GetVariableInitializer()?.Value.ConstantValue is not { HasValue: true, Value: { } first }
            || loop.Condition is not IBinaryOperation { RightOperand.ConstantValue: { HasValue: true, Value: { } last } } condition
            || !Refers(condition.LeftOperand, declared.Symbol)
            || loop.AtLoopBottom is not [IExpressionStatementOperation { Operation: var advance }]
            || !Model.IsInteger(model.Type(declared.Symbol.Type, loop.Syntax.GetLocation())))
            throw Unlimited(loop);

        var step = advance switch
        {
            IIncrementOrDecrementOperation by when Refers(by.Target, declared.Symbol) => by.Kind == OperationKind.Increment ? 1 : -1,
            ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract, Value.ConstantValue: { HasValue: true, Value: { } amount } } by
                when Refers(by.Target, declared.Symbol) =>
                System.Convert.ToDecimal(amount) * (by.OperatorKind == BinaryOperatorKind.Add ? 1 : -1),
            _ => throw Unlimited(loop),
        };
        if (loop.Body.DescendantsAndSelf().Any(o =>
            (o is IAssignmentOperation set && Refers(set.Target, declared.Symbol))
            || (o is IIncrementOrDecrementOperation count && Refers(count.Target, declared.Symbol))))
            throw Unlimited(loop);

        var start = System.Convert.ToDecimal(first);
        var limit = System.Convert.ToDecimal(last);
        var times = 0;
        for (var at = start; Continues(at); at += step)
            if (++times > LoopLimit)
                throw Unlimited(loop);

        var variable = New(model.Type(declared.Symbol.Type, loop.Syntax.GetLocation()));
        scope[declared.Symbol] = new Single(variable);
        return new(variable, (long)start, (long)step, times, ReadBody(loop.Body));

        bool Continues(decimal at) => condition.OperatorKind switch
        {
            BinaryOperatorKind.LessThan => at < limit,
            BinaryOperatorKind.LessThanOrEqual => at <= limit,
            BinaryOperatorKind.GreaterThan => at > limit,
            BinaryOperatorKind.GreaterThanOrEqual => at >= limit,
            BinaryOperatorKind.NotEquals => at != limit,
            _ => throw Unlimited(loop),
        };
    }

    static bool Refers(IOperation operation, ILocalSymbol local) => operation switch
    {
        IConversionOperation conversion => Refers(conversion.Operand, local),
        ILocalReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Local, local),
        _ => false,
    };
}
