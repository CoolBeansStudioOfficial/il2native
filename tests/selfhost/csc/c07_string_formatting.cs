using System; using System.Globalization; using System.Text;
class F { static void Main() {
    var ci = CultureInfo.InvariantCulture; double d = 1234.5678; int n = -42; var dt = new DateTime(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    Console.WriteLine(string.Format(ci, "{0:N2} {1,8:D5} {2:X} {3:P1} {4:E3}", d, n, 255, 0.256, d));
    Console.WriteLine($"{d:F1}|{n,6}|{n,-6}|{dt:yyyy-MM-dd HH:mm}|{dt.ToString("o", ci)}");
    var sb = new StringBuilder(); sb.AppendFormat(ci, "{0:C}", 9.5m).Append(true).Append('c').AppendLine().Insert(0, "[").Append(']');
    Console.WriteLine(sb.ToString().Replace("\r\n", "|"));
    Console.WriteLine(string.Join(";", new[] { 1.5f, 2.25f }.Select(x => x.ToString("0.00", ci))) + long.MaxValue.ToString("N0", ci) + (0.1 + 0.2).ToString("R", ci));
    Console.WriteLine("a\tb".PadLeft(8, '*') + "xyz".PadRight(5, '-') + "Hello".ToUpperInvariant() + string.Concat("a", 1, 2.5, 'z') + "x".CompareTo("y"));
} }
static class Ext { public static System.Collections.Generic.IEnumerable<R> Select<T, R>(this T[] a, Func<T, R> f) { foreach (var x in a) yield return f(x); } }
