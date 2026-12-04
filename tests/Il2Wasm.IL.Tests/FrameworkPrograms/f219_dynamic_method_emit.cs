// Runtime code generation (SPEC 3): a DynamicMethod built with ILGenerator and Expression.Compile, run on the bundled IL
// interpreter, with the results .NET gives.
using System;
using System.Linq.Expressions;
using System.Reflection.Emit;

static class Program
{
    static void Main()
    {
        var dm = new DynamicMethod("AddMul", typeof(int), new[] { typeof(int), typeof(int) });
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ret);
        var f = (Func<int, int, int>)dm.CreateDelegate(typeof(Func<int, int, int>));
        Console.WriteLine(f(2, 5));

        var loop = new DynamicMethod("Fact", typeof(long), new[] { typeof(int) });
        var g = loop.GetILGenerator();
        var acc = g.DeclareLocal(typeof(long));
        var top = g.DefineLabel();
        var done = g.DefineLabel();
        g.Emit(OpCodes.Ldc_I4_1); g.Emit(OpCodes.Conv_I8); g.Emit(OpCodes.Stloc, acc);
        g.MarkLabel(top);
        g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldc_I4_1); g.Emit(OpCodes.Ble, done);
        g.Emit(OpCodes.Ldloc, acc); g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Conv_I8); g.Emit(OpCodes.Mul); g.Emit(OpCodes.Stloc, acc);
        g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldc_I4_1); g.Emit(OpCodes.Sub); g.Emit(OpCodes.Starg_S, (byte)0);
        g.Emit(OpCodes.Br, top);
        g.MarkLabel(done);
        g.Emit(OpCodes.Ldloc, acc); g.Emit(OpCodes.Ret);
        Console.WriteLine(loop.Invoke(null, new object[] { 10 }));

        var x = Expression.Parameter(typeof(string), "x");
        var e = Expression.Lambda<Func<string, string>>(Expression.Call(x, typeof(string).GetMethod("ToUpperInvariant", Type.EmptyTypes)!), x);
        Console.WriteLine(e.Compile()("expr"));
    }
}
