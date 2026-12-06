// immortal-instances: System.RuntimeType
// shared-fields: System.RuntimeType.cache
// no-immortal-counts: System.RuntimeType.Make
// Immortal-instance classes (B13, Memory/ImmortalInstances.cs): every RuntimeType is the one type object of its id, made immortal when it
// is made, so the compiler counts no value that can only be one, leaves the type tables out of the cycle groups and never share-counts a
// type object for being one. Four threads released together make the type objects of 96 classes and 32 generic instances for the
// first time, in different orders, lock on them (Monitor on a type object, as old code does) and check each is the one object of
// its type. Then reflection's ways to make a RuntimeType without the type table: Activator.CreateInstance (without and with
// nonPublic, and with an argument) throws as .NET does; RuntimeHelpers.GetUninitializedObject and MemberwiseClone through
// MethodInfo.Invoke give a new object in .NET, which is only compared (what any member of it does is undefined in .NET). The workers also
// ask each type object what it is (IsValueType, IsEnum: RuntimeType's own cache, made by the first asker and read by every thread): a
// type object's counts are never shared, but its fields are, so the slot of its cache is always the shared one (design-lead-5 183613).
// And the constructors reflection lists for RuntimeType are .NET's: only the parameterless one.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

class K0 { } class K1 { } class K2 { } class K3 { } class K4 { } class K5 { } class K6 { } class K7 { } class K8 { } class K9 { } class K10 { } class K11 { } class K12 { } class K13 { } class K14 { } class K15 { } class K16 { } class K17 { } class K18 { } class K19 { } class K20 { } class K21 { } class K22 { } class K23 { } class K24 { } class K25 { } class K26 { } class K27 { } class K28 { } class K29 { } class K30 { } class K31 { } class K32 { } class K33 { } class K34 { } class K35 { } class K36 { } class K37 { } class K38 { } class K39 { } class K40 { } class K41 { } class K42 { } class K43 { } class K44 { } class K45 { } class K46 { } class K47 { } class K48 { } class K49 { } class K50 { } class K51 { } class K52 { } class K53 { } class K54 { } class K55 { } class K56 { } class K57 { } class K58 { } class K59 { } class K60 { } class K61 { } class K62 { } class K63 { } class K64 { } class K65 { } class K66 { } class K67 { } class K68 { } class K69 { } class K70 { } class K71 { } class K72 { } class K73 { } class K74 { } class K75 { } class K76 { } class K77 { } class K78 { } class K79 { } class K80 { } class K81 { } class K82 { } class K83 { } class K84 { } class K85 { } class K86 { } class K87 { } class K88 { } class K89 { } class K90 { } class K91 { } class K92 { } class K93 { } class K94 { } class K95 { }
class G<T> { }

static class Program
{
    static Type[] All() =>
    [
        typeof(K0), typeof(K1), typeof(K2), typeof(K3), typeof(K4), typeof(K5), typeof(K6), typeof(K7),
        typeof(K8), typeof(K9), typeof(K10), typeof(K11), typeof(K12), typeof(K13), typeof(K14), typeof(K15),
        typeof(K16), typeof(K17), typeof(K18), typeof(K19), typeof(K20), typeof(K21), typeof(K22), typeof(K23),
        typeof(K24), typeof(K25), typeof(K26), typeof(K27), typeof(K28), typeof(K29), typeof(K30), typeof(K31),
        typeof(K32), typeof(K33), typeof(K34), typeof(K35), typeof(K36), typeof(K37), typeof(K38), typeof(K39),
        typeof(K40), typeof(K41), typeof(K42), typeof(K43), typeof(K44), typeof(K45), typeof(K46), typeof(K47),
        typeof(K48), typeof(K49), typeof(K50), typeof(K51), typeof(K52), typeof(K53), typeof(K54), typeof(K55),
        typeof(K56), typeof(K57), typeof(K58), typeof(K59), typeof(K60), typeof(K61), typeof(K62), typeof(K63),
        typeof(K64), typeof(K65), typeof(K66), typeof(K67), typeof(K68), typeof(K69), typeof(K70), typeof(K71),
        typeof(K72), typeof(K73), typeof(K74), typeof(K75), typeof(K76), typeof(K77), typeof(K78), typeof(K79),
        typeof(K80), typeof(K81), typeof(K82), typeof(K83), typeof(K84), typeof(K85), typeof(K86), typeof(K87),
        typeof(K88), typeof(K89), typeof(K90), typeof(K91), typeof(K92), typeof(K93), typeof(K94), typeof(K95),
        typeof(G<K0>), typeof(G<K1>), typeof(G<K2>), typeof(G<K3>), typeof(G<K4>), typeof(G<K5>), typeof(G<K6>), typeof(G<K7>), typeof(G<K8>), typeof(G<K9>), typeof(G<K10>), typeof(G<K11>), typeof(G<K12>), typeof(G<K13>), typeof(G<K14>), typeof(G<K15>), typeof(G<K16>), typeof(G<K17>), typeof(G<K18>), typeof(G<K19>), typeof(G<K20>), typeof(G<K21>), typeof(G<K22>), typeof(G<K23>), typeof(G<K24>), typeof(G<K25>), typeof(G<K26>), typeof(G<K27>), typeof(G<K28>), typeof(G<K29>), typeof(G<K30>), typeof(G<K31>),
    ];

    static int s_go, s_locked, s_valueTypes;

    static Type[] Ordered(int k)
    {
        var a = All();
        // (each thread its own order: rotated and, for odd threads, reversed)
        var r = new Type[a.Length];
        for (int i = 0; i < a.Length; i++) r[i] = a[(i * (2 * k + 1) + k * 17) % a.Length];
        return r;
    }

    static void Try(string what, Func<object?> f)
    {
        try { var o = f(); Console.WriteLine(what + ": ok, a new object: " + (o != null && !ReferenceEquals(o, typeof(int)))); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().FullName + ": " + e.Message + (e.InnerException != null ? " [inner " + e.InnerException.GetType().FullName + ": " + e.InnerException.Message + "]" : "")); }
    }

    static void Main()
    {
        var seen = new Type[4][];
        var threads = new Thread[4];
        for (int k = 0; k < 4; k++)
        {
            int kk = k;
            threads[k] = new Thread(() =>
            {
                while (Volatile.Read(ref s_go) == 0) { }
                var mine = Ordered(kk);
                foreach (var t in mine) lock (t) { Interlocked.Increment(ref s_locked); }
                foreach (var t in mine) if (t.IsValueType || t.IsEnum) Interlocked.Increment(ref s_valueTypes);
                seen[kk] = mine;
            });
            threads[k].Start();
        }
        Volatile.Write(ref s_go, 1);
        foreach (var t in threads) t.Join();
        var all = All();
        bool same = true;
        for (int k = 0; k < 4; k++)
        {
            var o = Ordered(k);
            for (int i = 0; i < o.Length; i++) same &= ReferenceEquals(o[i], seen[k][i]);
        }
        Console.WriteLine("type objects: " + all.Length + ", each one object on every thread: " + same + ", locks taken: " + s_locked + ", value types: " + s_valueTypes);
        Console.WriteLine("typeof(K3) == new K3().GetType(): " + ReferenceEquals(typeof(K3), new K3().GetType()));

        var rt = typeof(Type).GetType();
        Console.WriteLine(rt.FullName);
        Console.WriteLine("constructors: " + string.Join("; ", Array.ConvertAll(rt.GetConstructors(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance), c => c.ToString())));
        Try("CreateInstance(rt)", () => Activator.CreateInstance(rt));
        Try("CreateInstance(rt, nonPublic)", () => Activator.CreateInstance(rt, true));
        Try("CreateInstance(rt, args object)", () => Activator.CreateInstance(rt, BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { new object() }, null));
        Try("GetUninitializedObject(rt)", () => RuntimeHelpers.GetUninitializedObject(rt));
        var mc = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Try("MemberwiseClone via Invoke", () => mc.Invoke(typeof(int), null));
        Console.WriteLine("typeof(int) is still itself: " + ReferenceEquals(typeof(int), 5.GetType()));
    }
}
