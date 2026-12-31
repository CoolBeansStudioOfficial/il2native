using Canopy;
using Canopy.Examples;
using Canopy.Examples.Calls;
using CanopyTests;
#if FRONT
using IL2Native.Front;
using IL2Native.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
#endif

/// <summary>
/// The programs that choosing times. Choosing compiles this file again in its own process, with the programs and what fills their inputs,
/// once for each table of numbers, and so gets the same program with other kernels.
/// </summary>
public static class Timed
{
    /// <summary>The name of each program and of the class of its pipeline.</summary>
    public static readonly (string Name, string Pipeline)[] Programs =
    [
#if FRONT
        ("front", "FrontEnd"),
#endif
        ("reachability", "Reachable"), ("ownership in rounds", "OwnedInRounds"), ("ownership by tree", "OwnedByTree"),
        ("the specification's example", "Specification"), ("encoded operations", "Encoded"),
    ];

    static readonly Lazy<CallGraphRuns> Graph = new(() => new CallGraphRuns());
#if FRONT
    static readonly Lazy<Assemblies> Front = new(() => new Assemblies([typeof(Compilation).Assembly.Location, typeof(CSharpCompilation).Assembly.Location]));
#endif

    /// <summary>A program on a device, as what runs it once and says how many milliseconds that took. The input is filled before.</summary>
    public static Func<double> On(string program, Device device)
    {
        switch (program)
        {
#if FRONT
            case "front":
                var front = Front.Value.Input;
                return Once.Of(options => FrontEnd.Run(front, device, options), program, device);
#endif
            case "reachability":
                var reachable = Graph.Value.Reachable(1);
                return Once.Of(options => Reachable.Run(reachable, device, options), program, device);
            case "ownership in rounds":
                var inRounds = Graph.Value.InRounds(1);
                return Once.Of(options => OwnedInRounds.Run(inRounds, device, options), program, device);
            case "ownership by tree":
                var byTree = Graph.Value.ByTree(1);
                return Once.Of(options => OwnedByTree.Run(byTree, device, options), program, device);
            case "the specification's example":
                var specification = Specified();
                return Once.Of(options => Specification.Run(specification, device, options), program, device);
            default:
                var encoded = ToEncode();
                return Once.Of(options => Encoded.Run(encoded, device, options), program, device);
        }
    }

    // Methods of a hundred operations, each calling a few others, and some locals.
    static Specification.Input Specified()
    {
        var (random, input) = (new Random(1), new Specification.Input());
        const int methods = 10_000;
        var all = input.Method.Reserve(methods);
        for (var i = 0; i < methods; i++) input.Method[all[i]] = new(new(0, i), input.Op.AddRange([.. Enumerable.Range(0, 100).Select(_ => new Op((OpKind)random.Next(3)))]));
        input.Call.AddRange([.. Enumerable.Range(0, 3 * methods).Select(_ => new Call(all[random.Next(methods)], all[random.Next(methods)]))]);
        input.Root.AddRange([.. Enumerable.Range(0, 10).Select(i => new Canopy.Examples.Root(all[i]))]);
        input.Local.AddRange([.. Enumerable.Range(0, 100_000).Select(_ => new Local((Canopy.Examples.TypeKind)random.Next(4)))]);
        return input;
    }

    static Encoded.Input ToEncode()
    {
        var (random, input) = (new Random(1), new Encoded.Input());
        for (var first = 0; first < 1_000_000; first += 1000)
        {
            var body = input.Op.AddRange([.. Enumerable.Range(0, 1000).Select(_ => new Op((OpKind)random.Next(3)))]);
            input.Method.Add(new(new(0, first), body));
        }

        return input;
    }
}
