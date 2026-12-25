using System.Text.RegularExpressions;
using Canopy.Compiler.Cpu;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Compiler.WebGpu;
using Source = Canopy.Compiler.Division.Source;

namespace CanopyTests;

/// <summary>How the compiler's own rules find the lines of kernels: what is computed, where, and how often.</summary>
public class LoweringTests
{
    static readonly PrimitiveType I32 = new(Primitive.I32);

    /// <summary>A row function that takes long, as all do.</summary>
    static readonly Function Slow = new("Slow", Seq.Of(new Local(I32, 0)), I32, Seq.Of<Statement>(new Return(new Binary(I32, BinaryKind.Add, new Local(I32, 0), new Const(I32, "1")))));

    static Layouts Of(params Function[] functions) => new(new(Seq<TypeDeclaration>.Empty, Seq<TableDeclaration>.Empty, functions.ToSeq(), Seq<Description>.Empty, Seq<Stage>.Empty, Seq<Known>.Empty));

    /// <summary>What a kernel does for one row, over some columns of 32 bits, and whether it can do several rows at a time.</summary>
    /// <param name="changes">The columns that it changes in any place, if it does.</param>
    static (string Code, bool HasVectors) Kernel(Action<KernelWriter> body, params int[] changes)
    {
        var bodies = new Bodies();
        var kernels = new CSharpKernels(new(bodies, Of(Slow), [.. new string('n', 16)], Target.Cpu), 0);
        if (changes.Length > 0) kernels.AddUpdate(body, changes);
        else kernels.Add(body, changes, 0);
        bodies.Lower();
        var code = kernels.Finish();
        return (code.Split("for (; i < to; i++)")[1].Split("static ")[0], code.Contains("Vector<int>.Count"));
    }

    /// <summary>A name in a frame that nothing has, or a block without an end, would else only be found by a program that needs the frame.</summary>
    [Fact]
    public void Every_frame_can_be_read()
    {
        var kernels = Enum.GetValues<Role>().Where(r => r is > Role.None and < Role.Body).ToList();
        foreach (var target in Enum.GetValues<Target>())
        {
            List<FrameKey> all = [.. Enumerable.Range(0, target == Target.WebGpu ? 2 : target == Target.Cuda ? 16 : 1).SelectMany(which => kernels, (which, kernel) => new FrameKey(target, kernel, target == Target.Cpu ? 2 : which))];
            var read = Frames.Read(all);
            Assert.All(all, key => Assert.NotEmpty(read[key]));
        }
    }

    /// <summary>What a function of the library does not say it calls would be missing in a kernel.</summary>
    [Fact]
    public void Functions_of_the_library_say_what_they_call()
    {
        var names = WgslLibrary.Functions.ToDictionary(f => f.Part, f => Regex.Match(f.Text, @"\b(?:fn|struct) (\w+)").Groups[1].Value);
        foreach (var function in WgslLibrary.Functions)
        {
            Assert.Equal(function.Part.ToString(), names[function.Part].Replace("_", ""), ignoreCase: true);
            Assert.Equal(names.Where(n => n.Key != function.Part && Regex.IsMatch(function.Text, $@"\b{n.Value}\b")).Select(n => n.Key), function.Needs.Order());
            Assert.DoesNotContain("heap[", function.Shared.Replace("atomicLoad(&heap[", ""));
        }
    }

    static int Times(string code, string part) => code.Split(part).Length - 1;

    static Leaf SlowOf(KernelWriter w, Leaf value)
    {
        w.Define(1, new(I32, [value]));
        return w.Evaluate(new Call(I32, "Slow", Seq.Of<Expr>(new Local(I32, 1)))).Only;
    }

    [Fact]
    public void Equal_things_are_computed_once()
    {
        var (code, hasVectors) = Kernel(w =>
        {
            w.Store(1, w.Op(BinaryKind.Add, w.Column(0), w.Column(0)));
            w.Store(2, w.Op(BinaryKind.Add, w.Column(0), w.Column(0)));
        });
        Assert.Equal(1, Times(code, "c0["));
        Assert.Equal(1, Times(code, " + "));
        Assert.True(hasVectors);
    }

    [Fact]
    public void What_only_one_branch_needs_is_computed_there()
    {
        var (code, hasVectors) = Kernel(w => w.When(w.Op(BinaryKind.Less, w.Column(0), w.Int(5)), () => w.Store(1, w.ColumnAt(2, w.Column(3)))));
        Assert.True(code.IndexOf("c2[", StringComparison.Ordinal) > code.IndexOf("if (", StringComparison.Ordinal), code);
        Assert.True(code.IndexOf("c3[", StringComparison.Ordinal) > code.IndexOf("if (", StringComparison.Ordinal), code);
        Assert.False(hasVectors);
    }

    [Fact]
    public void What_is_needed_in_a_branch_and_after_it_is_computed_once_before_it()
    {
        var (code, _) = Kernel(w =>
        {
            var value = w.ColumnAt(2, w.Column(3));
            w.When(w.Op(BinaryKind.Less, w.Column(0), w.Int(5)), () => w.Store(1, value));
            w.Store(4, value);
        });
        Assert.Equal(1, Times(code, "c2["));
        Assert.True(code.IndexOf("c2[", StringComparison.Ordinal) < code.IndexOf("if (", StringComparison.Ordinal), code);
    }

    [Fact]
    public void What_follows_a_requirement_is_not_computed_before_it()
    {
        var (code, _) = Kernel(w =>
        {
            var value = w.ColumnAt(2, w.Column(3));
            w.When(w.Op(BinaryKind.Less, w.Column(0), w.Int(5)), () => w.Store(1, value));
            w.Require(w.Op(BinaryKind.Less, w.Column(3), w.Int(7)));
            w.Store(4, value);
            w.Store(5, value);
        });

        // Some rows meet neither, and for those there may be no such row.
        Assert.Equal(2, Times(code, "c2["));
        Assert.Equal(1, Times(code, "c3["));
        Assert.True(code.IndexOf("c2[", StringComparison.Ordinal) > code.IndexOf("if (", StringComparison.Ordinal), code);
        Assert.True(code.LastIndexOf("c2[", StringComparison.Ordinal) > code.IndexOf("continue;", StringComparison.Ordinal), code);
    }

    [Fact]
    public void Nothing_is_computed_that_nothing_needs()
    {
        var (code, _) = Kernel(w =>
        {
            w.Keep(w.Declare(w.Column(2)));
            w.Store(1, w.Column(0));
        });
        Assert.DoesNotContain("c2[", code);
    }

    [Fact]
    public void What_takes_long_and_several_branches_need_is_computed_where_it_is_first_needed()
    {
        var (code, _) = Kernel(w =>
        {
            var value = SlowOf(w, w.Column(3));
            w.When(w.Op(BinaryKind.Less, w.Column(0), w.Int(5)), () => w.Store(1, value));
            w.When(w.Op(BinaryKind.Less, w.Column(2), w.Int(5)), () => w.Store(4, value));
        });

        // Each branch asks whether it is known.
        Assert.Equal(2, Times(code, "= F"));
        Assert.Equal(2, Times(code, "if (!"));
        Assert.Equal(2, Times(code, " = true;"));
        Assert.True(code.IndexOf("= F", StringComparison.Ordinal) > code.IndexOf("if (!", StringComparison.Ordinal), code);
    }

    /// <summary>A kernel that only counts has such calls: what the other kernel stores is made of one, and nothing here has it.</summary>
    [Fact]
    public void A_call_that_nothing_has_does_not_hide_where_its_argument_is_needed()
    {
        var (code, _) = Kernel(w =>
        {
            var value = SlowOf(w, w.Column(3));
            SlowOf(w, value);
            w.When(w.Op(BinaryKind.Less, w.Column(0), w.Int(5)), () => w.Store(1, value));
            w.When(w.Op(BinaryKind.Less, w.Column(2), w.Int(5)), () => w.Store(4, value));
        });
        Assert.Equal(2, Times(code, "= F"));
        Assert.Equal(2, Times(code, " = true;"));
    }

    [Fact]
    public void What_takes_long_and_only_branches_need_that_exclude_each_other_is_not_remembered()
    {
        var (code, _) = Kernel(w =>
        {
            var value = SlowOf(w, w.Column(3));
            w.When(w.Op(BinaryKind.Less, w.Column(0), w.Int(5)), () => w.Store(1, value), () => w.Store(4, value));
        });
        Assert.Equal(2, Times(code, "= F"));
        Assert.DoesNotContain("if (!", code);
    }

    [Fact]
    public void What_takes_long_and_is_the_same_for_all_turns_of_a_loop_is_computed_once()
    {
        var (code, _) = Kernel(w =>
        {
            var row = w.Over(w.Column(0), w.Column(1));
            w.When(w.Op(BinaryKind.Less, w.ColumnAt(2, row), w.Int(5)), () => w.StoreAt([4], [w.Op(BinaryKind.Add, SlowOf(w, w.Column(3)), SlowOf(w, row))], row));
        });
        Assert.Equal(2, Times(code, "= F"));
        Assert.Equal(1, Times(code, "if (!"));
        Assert.True(code.IndexOf(" = false;", StringComparison.Ordinal) < code.IndexOf("for (", StringComparison.Ordinal), code);
    }

    static Expr Choice(Expr yes, Expr no) => new Choose(I32, new Binary(new PrimitiveType(Primitive.Bool), BinaryKind.Less, new Local(I32, 2), new Const(I32, "5")), yes, no);

    [Fact]
    public void What_both_sides_of_a_choice_need_is_computed_before_it_and_the_rest_in_its_side()
    {
        var (code, _) = Kernel(w =>
        {
            w.Bind(new Dictionary<int, Source> { [2] = new(I32, [0]), [3] = new(I32, [1]), [4] = new(I32, [2]) });
            w.Define(5, new(I32, [w.ColumnAt(5, w.Column(6))]));
            Expr Of(int function, Expr value) => new Call(I32, "Slow", Seq.Of<Expr>(new Binary(I32, (BinaryKind)function, value, new Local(I32, 5))));
            w.Store(3, w.Evaluate(Choice(Of(0, new Local(I32, 3)), Of(1, new Local(I32, 4)))).Only);
        });
        var branch = code.IndexOf("if (", StringComparison.Ordinal);
        Assert.Equal(1, Times(code, "c5["));
        Assert.True(code.IndexOf("c5[", StringComparison.Ordinal) < branch, code);
        Assert.True(code.IndexOf("c1[", StringComparison.Ordinal) > branch, code);
        Assert.True(code.IndexOf("c2[", StringComparison.Ordinal) > branch, code);
    }

    [Fact]
    public void A_choice_between_what_takes_less_than_a_wrong_guess_has_no_branch()
    {
        var (code, hasVectors) = Kernel(w =>
        {
            w.Bind(new Dictionary<int, Source> { [2] = new(I32, [0]), [3] = new(I32, [1]) });
            w.Store(3, w.Evaluate(Choice(new Local(I32, 3), new Const(I32, "0"))).Only);
        });
        Assert.DoesNotContain("if (", code);
        Assert.True(hasVectors);
    }

    [Fact]
    public void What_a_kernel_changes_is_read_in_its_order()
    {
        var (code, _) = Kernel(w =>
        {
            w.StoreAt([0], [w.Op(BinaryKind.Add, w.ColumnAt(0, w.Here), w.Int(1))], w.Here);
            w.Store(1, w.ColumnAt(0, w.Here));
        }, 0);
        Assert.Equal(3, Times(code, "c0[i]"));
    }
}
