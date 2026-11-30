class N { public string? S { get; set; } }
static class Program { static void Main() { var n = new N(); System.Console.WriteLine(n.S!.Length); } }
