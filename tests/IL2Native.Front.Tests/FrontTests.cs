using System.Reflection;
using System.Runtime.InteropServices;
using Canopy;
using Canopy.Cuda;
using Canopy.WebGpu;
using IL2Native.Front;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace IL2Native.Tests;

public class FrontTests
{
    static void Check(Assemblies program, OneByOne expected, Device device)
    {
        var result = FrontEnd.Run(program.Input, device, new() { Memory = 2500L << 20 });
        // A run that lacks memory or rounds says so, and with which options another one has more.
        while (result.Status != RunStatus.Done && result.Next is { } next) result = FrontEnd.Run(program.Input, device, next);
        Assert.True(result.Status == RunStatus.Done, $"{device.Name}: {result.Status} {result.Problem}");
        var output = result.Output!;
        int At(Ref<byte> at) => program.AllCode.IndexOf(at)!.Value;
        OneByOne.Name Of(Ref<Value> value) => new(At(value.At), value.Slot, value.IsParameter);
        Same(expected.Possible, output.Possible.Select(p => program.AllMethods.IndexOf(p.Method)!.Value), "methods");
        Same(expected.Edges, output.Edge.Select(e => (At(e.From), At(e.To), e.IsEmpty)), "edges");
        Same(expected.Depths.Select(d => (d.Key, d.Value)), output.Depth.Select(d => (At(d.Block), d.Values)), "depths");
        Same(expected.Arguments.Select(a => (a.Key.At, a.Key.Index, a.Value)), output.Argument.Select(a => (At(a.At), a.Index, Of(a.Value))), "arguments");
        Same(expected.Incoming, output.Incoming.Select(i => (Of(i.Parameter), Of(i.Value))), "what parameters get");

        void Same<T>(IEnumerable<T> right, IEnumerable<T> given, string what)
        {
            var (a, b) = (right.ToHashSet(), given.ToHashSet());
            Assert.True(a.SetEquals(b), $"{device.Name}, {what}: {a.Count} expected and {b.Count} given. Missing: {string.Join(" ", a.Except(b).Take(5))}. Too many: {string.Join(" ", b.Except(a).Take(5))}");
        }
    }

    static void OnCards(Action<Device> check)
    {
        // A card that cannot hold a run must not keep the ones after it from being checked, so what is wrong is said at the end.
        var (problems, seen) = (new List<string>(), new List<string>());
        void Check(Device card)
        {
            seen.Add(card.Name);
            try { check(card); }
            catch (Exception problem) { problems.Add(problem.Message); }
        }

        if (CudaDriver.Open() is { } driver)
            using (driver)
                foreach (var card in driver.Devices) Check(card);
        var path = typeof(FrontTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "WebGpu").Value!;
        using var library = WebGpuLibrary.Open(path);
        foreach (var card in library.Devices) Check(card);
        Assert.True(problems.Count == 0, $"{string.Join("\n", problems)}\nChecked: {string.Join(", ", seen)}");
    }

    static string OfRuntime(string name) => Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), name);

    [Fact]
    public void A_small_library_is_read_right_on_every_device()
    {
        var program = new Assemblies([OfRuntime("System.Collections.dll")]);
        var expected = new OneByOne(program);
        foreach (var device in (Device[])[Device.Scalar, Device.SingleCore, Device.Cores]) Check(program, expected, device);
        OnCards(card => Check(program, expected, card));
    }

    [Fact]
    public void Roslyn_is_read_right_on_every_parallel_device()
    {
        var program = new Assemblies([typeof(Compilation).Assembly.Location, typeof(CSharpCompilation).Assembly.Location]);
        var expected = new OneByOne(program);
        Assert.Equal(0, expected.TooHigh);
        foreach (var device in (Device[])[Device.SingleCore, Device.Cores]) Check(program, expected, device);
        OnCards(card => Check(program, expected, card));
    }
}
