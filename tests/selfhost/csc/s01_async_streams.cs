using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    static async IAsyncEnumerable<int> Count(int n, [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (int i = 0; i < n; i++)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return i * i;
        }
    }

    static async IAsyncEnumerable<string> Words(IAsyncEnumerable<int> source)
    {
        await foreach (var v in source.ConfigureAwait(false)) yield return "w" + v;
    }

    static async Task<int> SumAsync(IAsyncEnumerable<int> source)
    {
        int sum = 0;
        await using var e = source.GetAsyncEnumerator();
        while (await e.MoveNextAsync()) sum += e.Current;
        return sum;
    }

    static async Task Main()
    {
        await foreach (var w in Words(Count(5))) Console.WriteLine(w);
        Console.WriteLine(await SumAsync(Count(6)));
        using var cts = new CancellationTokenSource();
        try
        {
            await foreach (var v in Count(10).WithCancellation(cts.Token))
            {
                if (v > 10) cts.Cancel();
            }
        }
        catch (OperationCanceledException) { Console.WriteLine("canceled"); }
    }
}
