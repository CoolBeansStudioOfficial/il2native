using System.Globalization;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Computes expressions while compiling. Where a value can be only one of a few, trying all of them proves laws that no
/// other look at the code would.
/// </summary>
/// <remarks>Truth values are bools, numbers and enums are longs, and structs are arrays.</remarks>
sealed class Finite(Layouts layouts)
{
    /// <summary>What this cannot compute. It is no error in the program.</summary>
    sealed class Unknown : Exception;

    enum Next { Statement, Break, Continue, Return }

    /// <summary>The value, or null if it cannot be computed.</summary>
    public object? Of(Expr expr, params (int Variable, object Value)[] known)
    {
        try
        {
            return Of(expr, known.ToDictionary(k => k.Variable, k => k.Value));
        }
        catch (Unknown)
        {
            return null;
        }
    }

    public static bool AreEqual(object a, object b) => a is object[] x && b is object[] y ? x.Zip(y, AreEqual).All(same => same) : a.Equals(b);

    object Of(Expr expr, Dictionary<int, object> variables)
    {
        object Part(Expr part) => Of(part, variables);
        switch (expr)
        {
            case Local local: return variables.TryGetValue(local.Id, out var value) ? value : throw new Unknown();
            case Const { Type: PrimitiveType { Kind: Primitive.Bool } } truth: return truth.Value == "true";
            case Const number when IsWhole(number.Type): return long.TryParse(number.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) ? whole : throw new Unknown();
            case Make make: return make.Fields.Select(Part).ToArray();
            case FieldOf field when layouts.Structure(field.Value.Type) is { } type: return ((object[])Part(field.Value))[type.Fields.ToList().FindIndex(f => f.Name == field.Name)];
            case Choose choose: return (bool)Part(choose.Condition) ? Part(choose.IfTrue) : Part(choose.IfFalse);
            case Unary { Kind: UnaryKind.Not } not: return !(bool)Part(not.Value);
            case Plan.Convert convert when IsWhole(convert.Type) && IsWhole(convert.Value.Type): return Fit((long)Part(convert.Value), convert.Type);
            case Binary binary: return Of(binary, Part(binary.Left), Part(binary.Right));
            case Call call:
                var function = layouts.Function(call.Function);
                var inner = function.Parameters.Zip(call.Arguments, (p, a) => (p.Id, Value: Part(a))).ToDictionary(p => p.Id, p => p.Value);
                return Run(function.Body, inner, out var result) == Next.Return ? result! : throw new Unknown();
            default: throw new Unknown();
        }
    }

    Next Run(Seq<Statement> body, Dictionary<int, object> variables, out object? result)
    {
        result = null;
        foreach (var statement in body)
        {
            var next = Next.Statement;
            switch (statement)
            {
                case Assign assign: variables[assign.Variable.Id] = Of(assign.Value, variables); break;
                case Return value: result = Of(value.Value, variables); return Next.Return;
                case Break: return Next.Break;
                case Continue: return Next.Continue;
                case If choice: next = Run((bool)Of(choice.Condition, variables) ? choice.Then : choice.Else, variables, out result); break;
                case Loop loop:
                    for (var i = 0; i < loop.Count && next is not (Next.Break or Next.Return); i++)
                    {
                        variables[loop.Variable.Id] = loop.Start + i * loop.Step;
                        next = Run(loop.Body, variables, out result);
                    }

                    if (next != Next.Return) next = Next.Statement;
                    break;
                default: throw new Unknown();
            }

            if (next != Next.Statement) return next;
        }

        return Next.Statement;
    }

    static object Of(Binary binary, object left, object right)
    {
        if (binary.Kind == BinaryKind.Equal) return AreEqual(left, right);
        if (binary.Kind == BinaryKind.NotEqual) return !AreEqual(left, right);
        if (left is bool p && right is bool q)
            return binary.Kind switch { BinaryKind.And => p & q, BinaryKind.Or => p | q, BinaryKind.Xor => p ^ q, _ => throw new Unknown() };
        if (left is not long a || right is not long b) throw new Unknown();
        return binary.Kind switch
        {
            BinaryKind.Add => Fit(unchecked(a + b), binary.Type),
            BinaryKind.Subtract => Fit(unchecked(a - b), binary.Type),
            BinaryKind.Multiply => Fit(unchecked(a * b), binary.Type),
            BinaryKind.And => a & b,
            BinaryKind.Or => a | b,
            BinaryKind.Xor => a ^ b,
            BinaryKind.Min => Math.Min(a, b),
            BinaryKind.Max => Math.Max(a, b),
            BinaryKind.Less => a < b,
            BinaryKind.LessOrEqual => a <= b,
            BinaryKind.Greater => a > b,
            BinaryKind.GreaterOrEqual => a >= b,
            _ => throw new Unknown(),
        };
    }

    /// <summary>Whether a long can hold every value.</summary>
    bool IsWhole(PlanType type) => (type is NamedType && layouts.Structure(type) is null) || type is PrimitiveType { Kind: not (Primitive.Bool or Primitive.U64 or Primitive.F32 or Primitive.F64) };

    static object Fit(long value, PlanType type) => unchecked(type is PrimitiveType { Kind: var kind } ? kind switch
    {
        Primitive.I8 => (sbyte)value,
        Primitive.U8 => (byte)value,
        Primitive.I16 => (short)value,
        Primitive.U16 => (ushort)value,
        Primitive.I32 => (int)value,
        Primitive.U32 => (uint)value,
        _ => value,
    } : value);
}
