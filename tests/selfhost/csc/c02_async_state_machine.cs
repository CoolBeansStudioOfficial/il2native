using System; using System.Collections.Generic; using System.Threading.Tasks; using System.Threading;
class A {
    static async Task<int> Leaf(int x, CancellationToken ct = default) { await Task.Yield(); ct.ThrowIfCancellationRequested(); return x * 2; }
    static async Task<int> Mid(int n) { int s = 0; for (int i = 0; i < n; i++) { try { s += await Leaf(i); } catch (OperationCanceledException) { s -= 1; } finally { s += 1; } } return s; }
    static async ValueTask<string> Vt(bool b) { if (b) return "now"; await Task.Delay(1); return "later"; }
    static async Task Main() {
        var r = await Task.WhenAll(Mid(3), Mid(4));
        Console.WriteLine(r[0] + r[1] + await Vt(true) + await Vt(false));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        try { await Leaf(1, cts.Token); } catch (OperationCanceledException e) when (e.CancellationToken == cts.Token) { Console.WriteLine("cancelled"); }
        var t = Task.Run(async () => { await Task.Delay(1); throw new InvalidOperationException("x"); });
        try { await t; } catch (Exception e) { Console.WriteLine(e.Message); }
    }
}
