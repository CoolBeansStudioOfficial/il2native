using System;
static class P { static int Main() { int x=3; Console.WriteLine($"{x:F3} {x}"); return x switch { 3 => 0, _ => 1 }; } }
