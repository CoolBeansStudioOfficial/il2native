using System; using System.Text;
static class P { static int Main() { var sb = new StringBuilder(); for (int i = 0; i < 100; i++) sb.Append(i).Append(','); Console.WriteLine(sb.Length); Console.WriteLine(string.Format("{0,5}|{1:X}|{2:N2}", 42, 255, 3.14159)); return 0; } }
