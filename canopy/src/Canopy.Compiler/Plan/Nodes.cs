using System.Reflection;

namespace Canopy.Compiler.Plan;

/// <summary>Visits plans without knowing their node types.</summary>
public static class Nodes
{
    /// <summary>The expressions, statements, relations, pieces and variables directly inside a node.</summary>
    public static IEnumerable<object> Children(object node)
    {
        foreach (var property in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || !IsPart(property.PropertyType)) continue;
            switch (property.GetValue(node))
            {
                case null: break;
                case System.Collections.IEnumerable list:
                    foreach (var item in list) yield return item;
                    break;
                case var part: yield return part; break;
            }
        }
    }

    /// <summary>A node and everything inside it.</summary>
    public static IEnumerable<object> All(object root)
    {
        var waiting = new Stack<object>();
        waiting.Push(root);
        while (waiting.Count > 0)
        {
            var node = waiting.Pop();
            yield return node;
            foreach (var child in Children(node).Reverse()) waiting.Push(child);
        }
    }

    /// <summary>The same node with other expressions in place of some variables.</summary>
    public static T Replace<T>(T node, IReadOnlyDictionary<int, Expr> variables) where T : notnull =>
        variables.Count == 0 ? node : Rewrite(node, inner => inner is Local local && variables.TryGetValue(local.Id, out var known) ? known : inner);

    /// <summary>The same node with every part replaced by what a function gives for it, the innermost first.</summary>
    public static T Rewrite<T>(T node, Func<object, object> change) where T : notnull
    {
        var type = node.GetType();
        if (type.IsGenericType)
        {
            var items = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]))!;
            var isSame = true;
            foreach (var item in (System.Collections.IEnumerable)node)
            {
                var next = IsPart(item.GetType()) ? Rewrite(item, change) : item;
                isSame &= ReferenceEquals(next, item);
                items.Add(next);
            }

            return isSame ? node : (T)Activator.CreateInstance(type, items)!;
        }

        var constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var parameters = constructor.GetParameters();
        var values = new object?[parameters.Length];
        var isKept = true;
        for (var i = 0; i < values.Length; i++)
        {
            var value = type.GetProperty(parameters[i].Name!)!.GetValue(node);
            values[i] = value is not null && IsPart(value.GetType()) ? Rewrite(value, change) : value;
            isKept &= ReferenceEquals(values[i], value) || !IsPart(parameters[i].ParameterType);
        }

        return (T)change(isKept ? node : constructor.Invoke(values));
    }

    internal static bool IsPart(Type type) =>
        type.Namespace == typeof(Nodes).Namespace && !type.IsEnum && !typeof(PlanType).IsAssignableFrom(type)
        && (!type.IsGenericType || IsPart(type.GetGenericArguments()[0]));
}
