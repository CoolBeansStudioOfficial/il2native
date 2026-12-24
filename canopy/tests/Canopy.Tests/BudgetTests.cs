using Microsoft.CodeAnalysis;

namespace CanopyTests;

/// <summary>Sections 3.5 and 10 of CANOPY.md: the build says what a pipeline came to, and warns at one that is over its budget of kernels.</summary>
public class BudgetTests
{
    const string Source = """
        [Table] public readonly partial record struct N(int X);
        [Fact(Combine.Any)] public readonly partial record struct A(Ref<N> N);
        [Stage(Reads = [typeof(N)])] public static class One { [Rule] static Facts<A> R(Table<N> ns) => from n in ns.Rows where n.X == 1 select new A(n); }
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(One)], Outputs = [typeof(A)])] public static partial class P;
        """;

    [Fact]
    public void The_build_reports_each_pipeline()
    {
        var reported = Build.Reported(Source);
        var said = Assert.Single(reported, d => d.Id == "CANOPY012");
        Assert.Matches(@"P: Cpu \d+ kernels of \d+ characters; WebGpu .*; Cuda .*; 1 facts and 0 repeats", said.GetMessage());
        Assert.DoesNotContain(reported, d => d.Severity >= DiagnosticSeverity.Warning);
    }

    [Fact]
    public void A_project_that_asks_sees_the_report_in_its_build_output()
    {
        var said = Assert.Single(Build.Reported(Source, ("CanopyReport", "true")), d => d.Id == "CANOPY012");
        Assert.Equal(DiagnosticSeverity.Warning, said.Severity);
        Assert.Contains("1 facts and 0 repeats", said.GetMessage());
    }

    [Theory]
    [InlineData("CanopyMostKernels", "1")]
    [InlineData("CanopyMostKernelSize", "100")]
    public void A_pipeline_over_its_budget_is_warned_at(string property, string value)
    {
        var warnings = Build.Reported(Source, (property, value)).Where(d => d.Id == "CANOPY013").ToList();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, d => Assert.Equal((DiagnosticSeverity.Warning, 3), (d.Severity, d.Location.GetLineSpan().StartLinePosition.Line)));
    }
}
