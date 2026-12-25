using System.Collections.Frozen;
using System.Reflection;

namespace Canopy.Compiler.Plan;

/// <summary>Visits plans without knowing their node types.</summary>
public static class Nodes
{
    /// <summary>What a kind of node is made of.</summary>
    /// <param name="Parts">What gets each part that is a node, or a list of them.</param>
    /// <param name="Values">What gets each value that a node is made from, and whether that is a part.</param>
    sealed record Shape(IReadOnlyList<MethodInvoker> Parts, IReadOnlyList<(MethodInvoker Get, bool IsPart)> Values, ConstructorInvoker? New);

    static readonly FrozenDictionary<Type, Shape> Shapes = typeof(Nodes).Assembly.GetTypes()
        .Where(t => IsPart(t) && !t.IsAbstract && !t.IsGenericType && !t.IsNested && t.GetConstructors().Length > 0).ToFrozenDictionary(t => t, ShapeOf);

    static Shape ShapeOf(Type type)
    {
        var constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var values = constructor.GetParameters().Select(p => type.GetProperty(p.Name!)).ToList();
        return new(
            [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && IsPart(p.PropertyType)).Select(p => MethodInvoker.Create(p.GetMethod!))],
            [.. values.OfType<PropertyInfo>().Select(p => (MethodInvoker.Create(p.GetMethod!), IsPart(p.PropertyType)))],
            values.Contains(null) ? null : ConstructorInvoker.Create(constructor));
    }

    /// <summary>The expressions, statements, relations, pieces and variables directly inside a node.</summary>
    public static IEnumerable<object> Children(object node)
    {
        var children = new List<object>();
        AddChildren(node, children);
        return children;
    }

    static void AddChildren(object node, List<object> to)
    {
        if (node is ISeq own)
        {
            to.AddRange(own.Items);
            return;
        }

        foreach (var get in Shapes[node.GetType()].Parts)
            switch (get.Invoke(node))
            {
                case null: break;
                case ISeq list: to.AddRange(list.Items); break;
                case var part: to.Add(part); break;
            }
    }

    /// <summary>A node and everything inside it.</summary>
    public static IEnumerable<object> All(object root)
    {
        var waiting = new List<object> { root };
        while (waiting.Count > 0)
        {
            var node = waiting[^1];
            waiting.RemoveAt(waiting.Count - 1);
            yield return node;
            var before = waiting.Count;
            AddChildren(node, waiting);
            waiting.Reverse(before, waiting.Count - before);
        }
    }

    /// <summary>A node and everything inside it, and inside the row functions that it calls, each of these once.</summary>
    public static IEnumerable<object> AllCalled(object root, Func<string, RowFunction> functions)
    {
        var entered = new HashSet<string>();
        var waiting = new Queue<object>([root]);
        while (waiting.Count > 0)
            foreach (var node in All(waiting.Dequeue()))
            {
                yield return node;
                if (((node as Call)?.Function ?? (node as CallPiece)?.Description) is { } name && entered.Add(name)) waiting.Enqueue(functions(name));
            }
    }

    /// <summary>
    /// The same node with other parts in place of some, the outermost first. Where a part is a variable that is defined, and not read, it can
    /// only be another variable.
    /// </summary>
    /// <param name="instead">What goes in place of a part, or null if only its own parts may change.</param>
    /// <param name="defined">What goes in place of a variable that is defined.</param>
    public static T Exchange<T>(T node, Func<object, object?> instead, Func<Local, Local> defined) where T : notnull
    {
        if (instead(node) is { } other) return (T)other;
        if (node is ISeq list) return (T)list.Each(item => IsPart(item.GetType()) ? Exchange(item, instead, defined) : item);
        var shape = Shapes[node.GetType()];
        var parameters = node.GetType().GetConstructors().OrderByDescending(c => c.GetParameters().Length).First().GetParameters();
        var values = new object?[shape.Values.Count];
        var isKept = true;
        for (var i = 0; i < values.Length; i++)
        {
            var value = shape.Values[i].Get.Invoke(node);
            var type = parameters[i].ParameterType;
            values[i] = !shape.Values[i].IsPart || value is null ? value
                : type == typeof(Local) ? defined((Local)value)
                : type == typeof(Seq<Local>) ? (object)((Seq<Local>)value).Select(defined).ToSeq()
                : Exchange(value, instead, defined);
            isKept &= ReferenceEquals(values[i], value) || !shape.Values[i].IsPart;
        }

        return isKept ? node : (T)shape.New!.Invoke(values.AsSpan());
    }

    /// <summary>The parts that a node reads: not the variables that it defines.</summary>
    public static IEnumerable<object> Read(object node)
    {
        if (node is ISeq list)
        {
            foreach (var item in list.Items) yield return item;
            yield break;
        }

        var shape = Shapes[node.GetType()];
        var parameters = node.GetType().GetConstructors().OrderByDescending(c => c.GetParameters().Length).First().GetParameters();
        for (var i = 0; i < shape.Values.Count; i++)
        {
            if (!shape.Values[i].IsPart || parameters[i].ParameterType == typeof(Local) || parameters[i].ParameterType == typeof(Seq<Local>)) continue;
            switch (shape.Values[i].Get.Invoke(node))
            {
                case null: break;
                case ISeq items: foreach (var item in items.Items) yield return item; break;
                case var part: yield return part; break;
            }
        }
    }

    /// <summary>The same node with other expressions in place of some variables.</summary>
    public static T Replace<T>(T node, IReadOnlyDictionary<int, Expr> variables) where T : notnull =>
        variables.Count == 0 ? node : Rewrite(node, inner => inner is Local local && variables.TryGetValue(local.Id, out var known) ? known : inner);

    /// <summary>The same node with every part replaced by what a function gives for it, the innermost first.</summary>
    public static T Rewrite<T>(T node, Func<object, object> change) where T : notnull
    {
        if (node is ISeq list) return (T)list.Each(item => IsPart(item.GetType()) ? Rewrite(item, change) : item);
        var shape = Shapes[node.GetType()];
        var values = new object?[shape.Values.Count];
        var isKept = true;
        for (var i = 0; i < values.Length; i++)
        {
            var value = shape.Values[i].Get.Invoke(node);
            values[i] = shape.Values[i].IsPart && value is not null ? Rewrite(value, change) : value;
            isKept &= ReferenceEquals(values[i], value) || !shape.Values[i].IsPart;
        }

        return (T)change(isKept ? node : shape.New!.Invoke(values.AsSpan()));
    }

    internal static bool IsPart(Type type) =>
        type.Namespace == typeof(Nodes).Namespace && !type.IsEnum && !typeof(PlanType).IsAssignableFrom(type)
        && (!type.IsGenericType || IsPart(type.GetGenericArguments()[0]));
}
