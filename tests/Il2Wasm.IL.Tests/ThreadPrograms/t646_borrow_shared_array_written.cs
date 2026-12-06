// live: 1
// Shift 3, the soundness side of Borrows' token proof (Memory/Borrows.cs, Analyzer.ContainersLocal): the same reading code
// as t645, but its array is published to a second thread that keeps storing into it while the first reads. The array's token
// is Shared, so the element loads keep today's answer (no borrow: a store by the other thread could release the string the
// reader holds). The writer stores strings of the same text, so the sums do not depend on the interleaving.
using System;
using System.Threading;

static class Program
{
    static string[] s_words = Array.Empty<string>();
    static volatile bool s_stop;

    static long Read(string[] words)
    {
        long sum = 0;
        for (int round = 0; round < 400; round++)
            for (int i = 0; i < words.Length; i++)
            {
                string w = words[i];
                sum += w.Length + w[0] + (w.Length > 1 ? w[w.Length - 1] : 0);
            }
        return sum;
    }

    static void Main()
    {
        var words = new string[64];
        for (int i = 0; i < words.Length; i++) words[i] = (1000 + i * 7).ToString();
        s_words = words;
        var writer = new Thread(() =>
        {
            int k = 0;
            while (!s_stop) { var a = s_words; int i = k++ & 63; a[i] = (1000 + i * 7).ToString(); }
        });
        writer.Start();
        long sum = Read(words);
        s_stop = true;
        writer.Join();
        Console.WriteLine("sum " + sum);
    }
}
