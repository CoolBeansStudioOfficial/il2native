// S3 piece tokens, the prediction: the root goes through Unsafe.As (the object form, a direct flow) and then
// MemoryMarshal.GetArrayDataReference (an intrinsic that gives an address). A second call of Make in the same worker,
// whose array only is read, keeps its clone. Behaviour is .NET's.
// escape: local Item
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

sealed class Item
{
    public int V;
    public Item(int v) { V = v; }
}

static class Program
{
    static Item[] Make(int n, int b)
    {
        var a = new Item[n];
        for (int i = 0; i < n; i++) a[i] = new Item(b + i);
        return a;
    }

    static void Main()
    {
        int first = 0, sum = 0;
        var t = new Thread(() =>
        {
            object o = Make(4, 3);
            var arr = Unsafe.As<Item[]>(o);
            ref Item r = ref MemoryMarshal.GetArrayDataReference(arr);
            first = r.V;
            r = new Item(50);
            foreach (var x in arr) sum += x.V;
            var other = Make(2, 1);
            foreach (var x in other) sum += x.V;
        });
        t.Start();
        t.Join();
        Console.WriteLine(first + " " + sum);
    }
}
