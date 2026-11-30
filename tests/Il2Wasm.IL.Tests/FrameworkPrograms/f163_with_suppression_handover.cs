// The shape of Binder.BindSuppressNullableWarningExpression: a node returned from a bind call goes through a switch on its
// kind, a report call that keeps running after its last use of the node, and WithSuppression (this when unchanged, else a
// MemberwiseClone with a flag set). Every method here has a hand-over (owned) variant for some parameter.
using System;
using System.Collections.Generic;

enum K { Field, Lambda, Literal, Other }

abstract class Node
{
    public K Kind;
    public bool Suppressed;
    public Node? Receiver;
    public string? Text;
    public Node WithSuppression(bool suppress = true)
    {
        if (Suppressed == suppress) return this;
        var result = (Node)MemberwiseClone();
        result.Suppressed = suppress;
        return result;
    }
}

sealed class FieldNode : Node { public FieldNode(Node? r, string t) { Kind = K.Field; Receiver = r; Text = t; } }
sealed class LitNode : Node { public LitNode(string t) { Kind = K.Literal; Text = t; } }
sealed class LamNode : Node { public LamNode(string t) { Kind = K.Lambda; Text = t; } }

sealed class Binder
{
    public readonly List<string> Diag = new();
    static int s_calls;

    public Node BindExpression(int depth)
    {
        s_calls++;
        if (depth == 0) return new LitNode("lit" + s_calls);
        if (depth % 3 == 0) return new LamNode("lam" + s_calls);
        return new FieldNode(BindExpression(depth - 1), "f" + s_calls);
    }

    Node ReportSuppressionIfNeeded(Node expr, List<string> diag)
    {
        if (expr.Suppressed) diag.Add("suppressed " + expr.Text);
        return expr;
    }

    public Node BindSuppress(int depth)
    {
        var expr = BindExpression(depth);
        switch (expr.Kind)
        {
            case K.Lambda:
                Diag.Add("lambda " + expr.Text);
                return ReportSuppressionIfNeeded(expr, Diag);
            case K.Literal:
                Diag.Add("literal " + expr.Text);
                break;
            default:
                break;
        }
        return ReportSuppressionIfNeeded(expr.WithSuppression(), Diag);
    }

    public Node SkipParens(Node e, bool strip, out bool any)
    {
        any = false;
        while (strip && e.Kind == K.Other) { e = e.Receiver!; any = true; }
        return e;
    }
}

static class Program
{
    static void Main()
    {
        var b = new Binder();
        int sum = 0;
        for (int i = 0; i < 40; i++)
        {
            var n = b.BindSuppress(i % 7);
            var l = n.Receiver;
            var m = b.SkipParens(n, i % 2 == 0, out var any);
            sum += n.Text!.Length + (n.Suppressed ? 1 : 0) + (l?.Text?.Length ?? 0) + m.Text!.Length + (any ? 1 : 0);
            var again = n.WithSuppression(i % 2 == 0);
            sum += again.Suppressed ? 3 : 5;
        }
        Console.WriteLine(sum + " " + b.Diag.Count + " " + b.Diag[b.Diag.Count - 1]);
    }
}
