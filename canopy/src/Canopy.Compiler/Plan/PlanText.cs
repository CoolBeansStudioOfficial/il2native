using System.Globalization;
using System.Reflection;
using System.Text;

namespace Canopy.Compiler.Plan;

/// <summary>
/// The text form of a plan: <c>(Kind part part ...)</c> for each node and <c>[...]</c> for each list. It is generated
/// from the plan's declarations, so it is always complete.
/// </summary>
public static class PlanText
{
    static readonly Dictionary<string, Type> Kinds = typeof(PlanText).Assembly.GetTypes()
        .Where(type => type.Namespace == typeof(PlanText).Namespace && type is { IsPublic: true, IsAbstract: false, IsGenericType: false })
        .ToDictionary(type => type.Name);

    /// <summary>What each kind of node is written as, in the order of its constructor. It is looked up once.</summary>
    static readonly Dictionary<Type, PropertyInfo[]> Parts = Kinds.Values.Where(type => type.GetConstructors().Length > 0).ToDictionary(type => type, PartsOf);

    static PropertyInfo[] PartsOf(Type type) => [.. Constructor(type).GetParameters().Select(p => type.GetProperty(p.Name!)!)];

    public static string Write(object plan)
    {
        var text = new StringBuilder();
        Write(plan, text, 0);
        return text.ToString();
    }

    public static T Read<T>(string text) where T : class
    {
        var position = 0;
        var plan = (T)Read(typeof(T), text, ref position)!;
        SkipSpace(text, ref position);
        return position == text.Length ? plan : throw Malformed(position);
    }

    static ConstructorInfo Constructor(Type type) =>
        type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();

    static void Write(object? value, StringBuilder text, int depth)
    {
        switch (value)
        {
            case null: text.Append('-'); break;
            case string s: text.Append('"').Append(s.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"'); break;
            case bool b: text.Append(b ? "true" : "false"); break;
            case Enum e: text.Append(e); break;
            case IFormattable number: text.Append(number.ToString(null, CultureInfo.InvariantCulture)); break;
            case System.Collections.IEnumerable list:
                text.Append('[');
                foreach (var item in list)
                {
                    var starts = item is Rule or PlanStep or Stage or TableDeclaration or TypeDeclaration or Function or Description;
                    if (starts) text.Append('\n').Append(' ', 2 * depth + 2);
                    else if (text[text.Length - 1] != '[') text.Append(' ');
                    Write(item, text, depth + 1);
                }

                text.Append(']');
                break;
            default:
                var type = value.GetType();
                text.Append('(').Append(type.Name);
                foreach (var part in Parts.TryGetValue(type, out var known) ? known : PartsOf(type))
                {
                    text.Append(' ');
                    Write(part.GetValue(value), text, depth);
                }

                text.Append(')');
                break;
        }
    }

    static object? Read(Type expected, string text, ref int position)
    {
        SkipSpace(text, ref position);
        if (position == text.Length) throw Malformed(position);
        switch (text[position])
        {
            case '"':
                var content = new StringBuilder();
                for (position++; text[position] != '"'; position++)
                    content.Append(text[position] == '\\' ? text[++position] : text[position]);
                position++;
                return content.ToString();

            case '[':
                position++;
                var item = expected.GetGenericArguments()[0];
                var items = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(item))!;
                while (true)
                {
                    SkipSpace(text, ref position);
                    if (text[position] == ']') break;
                    items.Add(Read(item, text, ref position));
                }

                position++;
                return Activator.CreateInstance(expected, items);

            case '(':
                position++;
                if (!Kinds.TryGetValue(Word(text, ref position), out var type)) throw Malformed(position);
                var constructor = Constructor(type);
                var parts = constructor.GetParameters();
                var values = new object?[parts.Length];
                for (var i = 0; i < parts.Length; i++) values[i] = Read(parts[i].ParameterType, text, ref position);
                SkipSpace(text, ref position);
                if (text[position++] != ')') throw Malformed(position);
                return constructor.Invoke(values);

            default:
                var word = Word(text, ref position);
                return word == "-" ? null
                    : expected.IsEnum ? Enum.Parse(expected, word)
                    : System.Convert.ChangeType(word, expected, CultureInfo.InvariantCulture);
        }
    }

    static string Word(string text, ref int position)
    {
        var start = position;
        while (position < text.Length && !char.IsWhiteSpace(text[position]) && "()[]\"".IndexOf(text[position]) < 0)
            position++;
        return text.Substring(start, position - start);
    }

    static void SkipSpace(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
    }

    static FormatException Malformed(int position) => new($"The plan is malformed at character {position}.");
}
