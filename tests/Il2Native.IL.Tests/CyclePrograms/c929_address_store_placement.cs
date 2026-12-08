// live: 0
// Stores through addresses (B9, shift 5's address stores; STATUS's B9 cases). Rule 1 (IL2NATIVE_NO_ELEM_ESCAPES): an object[] element cycle beside
// an unrelated `ref object` store closes only its own hub. Rule 2 (IL2NATIVE_NO_SOLVED_PLACEMENT): a store through an address whose solved set is
// unescaped fields and elements is placed on their hubs. A Span over the array; CollectionsMarshal.GetValueRefOrAddDefault storing null, a fresh
// isolated object, and the container's back-reference; a self-store x.f = x through a ref a call returned; and a detached x stored through a
// placed parameter into its own field. Every node's finalizer runs once its round's objects go, as in .NET.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public sealed class Node
{
    public static int Finalized;
    public object? F;
    public object?[]? Arr;
    public Dictionary<int, object?>? Map;
    ~Node() { Finalized++; }
}

static class Program
{
    static ref object? FieldOf(Node n) => ref n.F;
    static void StoreInto(ref object? slot, object? v) => slot = v;

    static int Round(int i)
    {
        int sum = 0;
        // an object[] element cycle beside an unrelated ref store
        var arr = new object?[3];
        var a = new Node { Arr = arr };
        arr[i % 3] = a;
        object? local = null;
        StoreInto(ref local, new Node());
        sum += local != null ? 1 : 0;

        // a Span over the array, the cycle stored through it
        var arr2 = new object?[2];
        var s = arr2.AsSpan();
        var b = new Node { Arr = arr2 };
        s[1] = b;
        sum += s.Length;

        // GetValueRefOrAddDefault: null, a fresh isolated object, the container's back-reference
        var map = new Dictionary<int, object?>();
        var owner = new Node { Map = map };
        ref var r0 = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 0, out _);
        r0 = null;
        ref var r1 = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 1, out _);
        r1 = new Node();
        ref var r2 = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 2, out _);
        r2 = owner;
        sum += map.Count;

        // a self-store through a ref a call returned
        var x = new Node();
        FieldOf(x) = x;
        // a detached y stored through a placed parameter into its own field
        var y = new Node();
        StoreInto(ref y.F, y);
        sum += (x.F == x ? 1 : 0) + (y.F == y ? 1 : 0);
        return sum;
    }

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 9; i++) sum += Round(i);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("sum " + sum + " finalized " + Node.Finalized);
    }
}
