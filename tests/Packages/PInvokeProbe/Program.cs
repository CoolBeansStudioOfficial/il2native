// Proof 2 (SPEC 16): a project with a
// P/Invoke into a small native library shipped in a package as WASM (Il2Native.Samples.NativeLib). The output must be
// .NET's (tools/packages.mjs runs both), the library's log of the calls made into it included.
using System;
using System.Runtime.InteropServices;
using Il2Native.Samples;

static unsafe class Program
{
    static string Try(Func<object> f)
    {
        try { return Convert.ToString(f(), System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception e) { return e.GetType().FullName; }
    }

    static void Main()
    {
        // the native library
        Console.WriteLine($"add {NativeLib.nl_add(40, 2)}");
        Console.WriteLine($"mul64 {NativeLib.nl_mul64(123456789, 1000)}");
        Console.WriteLine($"scale {NativeLib.nl_scale(1.5, 2.5f)}");
        Console.WriteLine($"byte sum {NativeLib.nl_byte_sum(200, 100)}");
        var values = new[] { 1, 2, 3, 4, 5 };
        Console.WriteLine($"sum {NativeLib.nl_sum(values, values.Length)} null {NativeLib.nl_sum(null, 0)}");
        var filled = new int[4];
        NativeLib.nl_fill(filled, filled.Length, 7);
        Console.WriteLine($"fill {string.Join(",", filled)}");
        int x = 41;
        NativeLib.nl_inc(ref x);
        Console.WriteLine($"inc {x}");
        Console.WriteLine($"strlen8 {NativeLib.nl_strlen8("hello")} null {NativeLib.nl_strlen8(null)}");
        Console.WriteLine($"strlen16 {NativeLib.nl_strlen16("héllo")}");
        Console.WriteLine($"utf8 bytes {NativeLib.Utf8ByteSum("é€")}");
        Console.WriteLine($"even {NativeLib.nl_is_even(4)} {NativeLib.nl_is_even(5)} odd {NativeLib.nl_is_odd(4)} {NativeLib.nl_is_odd(5)}");
        Console.WriteLine($"upper {NativeLib.nl_upper('q')}{NativeLib.nl_upper('Z')}");
        Console.WriteLine($"point sum {NativeLib.nl_point_sum(new Point { X = 3, Y = 4 })}");
        var p = NativeLib.nl_make_point(2, 5);
        Console.WriteLine($"make point {p.X} {p.Y}");
        var box = new Box { W = 2, H = 3, D = 4 };
        Console.WriteLine($"box volume {NativeLib.nl_box_volume(box)} kept {box.W}");
        var b = NativeLib.nl_make_box(1.5);
        Console.WriteLine($"make box {b.W} {b.H} {b.D}");
        Console.WriteLine($"wrap {NativeLib.nl_wrap_twice(new Wrap { V = 1.25f })} {NativeLib.nl_make_wrap(2f).V}");
        NativeLib.nl_move_point(ref p, 3);
        Console.WriteLine($"move ref {p.X} {p.Y}");
        NativeLib.nl_move_point(&p, 1);
        Console.WriteLine($"move ptr {p.X} {p.Y}");
        Console.WriteLine($"ids {NativeLib.nl_next_id()} {NativeLib.nl_next_id()}");
        Console.WriteLine($"greeting {Marshal.PtrToStringUTF8(NativeLib.nl_greeting())}");
        Console.WriteLine($"echo {Marshal.PtrToStringUTF8(NativeLib.nl_echo("wasm"))}");
        Console.WriteLine($"generated {NativeLib.Strlen8Generated("abc")} {NativeLib.Strlen8Generated("héllo")} {NativeLib.IsEvenGenerated(10)} {NativeLib.SumGenerated(values, 3)}");
        Console.WriteLine($"missing entry: {Try(() => NativeLib.nl_not_there(1))}");
        Console.WriteLine($"missing library: {Try(() => NativeLib.nsl_anything(1))}");
        // the sequence of calls the library saw, with their arguments (SPEC 16's native-library oracle)
        Console.Write("calls:\n" + Marshal.PtrToStringUTF8(NativeLib.nl_calls()));

    }
}
