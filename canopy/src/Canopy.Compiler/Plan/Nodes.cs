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
    public static T Replace<T>(T node, IReadOnlyDictionary<int, Expr> variables) where T : notnull
    {
        if (node is Local local) return variables.TryGetValue(local.Id, out var known) ? (T)(object)known : node;
        var type = node.GetType();
        if (type.IsGenericType)
        {
            var items = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]))!;
            foreach (var item in (System.Collections.IEnumerable)node) items.Add(IsPart(item.GetType()) ? Replace(item, variables) : item);
            return (T)Activator.CreateInstance(type, items)!;
        }

        var constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        return (T)constructor.Invoke([.. constructor.GetParameters().Select(parameter =>
        {
            var value = type.GetProperty(parameter.Name)!.GetValue(node);
            return value is not null && IsPart(value.GetType()) ? Replace(value, variables) : value;
        })]);
    }

    static bool IsPart(Type type) =>
        type.Namespace == typeof(Nodes).Namespace && !type.IsEnum && !typeof(PlanType).IsAssignableFrom(type)
        && (!type.IsGenericType || IsPart(type.GetGenericArguments()[0]));
}
