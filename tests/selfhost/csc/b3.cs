using System;
static class P { static int Main() { try { try { throw new InvalidOperationException("x"); } finally { Console.WriteLine("f"); } } catch (Exception e) when (e.Message == "x") { Console.WriteLine("c"); } return 0; } }
