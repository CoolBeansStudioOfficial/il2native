using System; using System.Collections.Generic; using System.Threading.Tasks;
class R : IDisposable, IAsyncDisposable { string n; public static List<string> Log = new(); public R(string n) { this.n = n; Log.Add("open" + n); } public void Dispose() { Log.Add("close" + n); GC.SuppressFinalize(this); } public async ValueTask DisposeAsync() { await Task.Yield(); Log.Add("aclose" + n); } ~R() { } }
ref struct RS { public void Dispose() { R.Log.Add("rs"); } }
class U { static async Task Main() { using (var a = new R("a")) { using var b = new R("b"); } await using (var c = new R("c")) { using var rs = new RS(); } await using var d = new R("d");
    try { using var e = new R("e"); throw new Exception("boom"); } catch (Exception ex) { R.Log.Add(ex.Message); } foreach (var s in R.Log) Console.Write(s + ","); Console.WriteLine(); using (null) { } using var f = (IDisposable?)null; } }
