// size-limit: 28383
// PENDING (not run by the suite): SPEC 11.1.5's size goal. Console.WriteLine(42) as shipped stays below NetWasm's
// 28,383 bytes; today it is far above (150,530 B on 2026-12-07). Move this file to FrameworkPrograms when it passes.
// Ported from tests/Conformance/145_size_hello.cs (the old suite), entered at a plain Main.
using System;

static class Program
{
    static void Main() => Console.WriteLine(42);
}
