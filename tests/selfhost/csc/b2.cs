using System; using System.Linq;
static class P { static int Main() { var q = from x in new[]{1,2,3,4} where x % 2 == 0 orderby x descending select x * 10; Console.WriteLine(string.Join(",", q)); return 0; } }
