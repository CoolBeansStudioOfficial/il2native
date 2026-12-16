#nullable enable
using System;
using System.Threading;

namespace Il2Native.IL.Ir;

/// <summary>ME-S4's local probe (never landed): plan builds by kind, walks of a body's block list, liveness solves and bytes
/// allocated, in the lowering jobs' plans and in the inliner's prototypes. On with IL2NATIVE_IL_PHASES; printed at exit.</summary>
public static class S4Probe
{
    public static readonly bool On = Environment.GetEnvironmentVariable("IL2NATIVE_IL_PHASES") is { Length: > 0 };
    [ThreadStatic] public static long Walks, Solves;
    [ThreadStatic] public static int Kind;
    public static readonly string[] Names = ["job", "job-after-step", "canon", "replan-promote", "replan-loads", "proto", "callee", "other"];
    public static readonly long[] Builds = new long[8], BuildWalks = new long[8], BuildSolves = new long[8];
    public static long JobAlloc, JobWalks, JobSolves, Jobs, ProtoAlloc, ProtoWalks, ProtoSolves, Protos;

    static S4Probe()
    {
        if (On) AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            for (int i = 0; i < Names.Length; i++)
                if (Builds[i] > 0) Console.Error.WriteLine($"s4probe build {Names[i]}: {Builds[i]} builds, {BuildWalks[i]} walks ({(double)BuildWalks[i] / Builds[i]:F1} each), {BuildSolves[i]} liveness solves");
            Console.Error.WriteLine($"s4probe jobs: {Jobs} plans (PlanMethod), {JobAlloc >> 20} MB allocated, {JobWalks} walks, {JobSolves} liveness solves");
            Console.Error.WriteLine($"s4probe protos: {Protos} made, {ProtoAlloc >> 20} MB allocated, {ProtoWalks} walks, {ProtoSolves} liveness solves");
        };
    }

    public readonly struct Mark
    {
        public readonly long Alloc, Walks, Solves;
        public Mark(bool _) { Alloc = GC.GetAllocatedBytesForCurrentThread(); Walks = S4Probe.Walks; Solves = S4Probe.Solves; }
    }

    public static Mark Start() => On ? new Mark(true) : default;

    public static void EndJob(Mark m)
    {
        if (!On) return;
        Interlocked.Increment(ref Jobs);
        Interlocked.Add(ref JobAlloc, GC.GetAllocatedBytesForCurrentThread() - m.Alloc);
        Interlocked.Add(ref JobWalks, Walks - m.Walks);
        Interlocked.Add(ref JobSolves, Solves - m.Solves);
    }

    public static void EndProto(Mark m)
    {
        if (!On) return;
        Interlocked.Increment(ref Protos);
        Interlocked.Add(ref ProtoAlloc, GC.GetAllocatedBytesForCurrentThread() - m.Alloc);
        Interlocked.Add(ref ProtoWalks, Walks - m.Walks);
        Interlocked.Add(ref ProtoSolves, Solves - m.Solves);
    }

    public static void EndBuild(Mark m)
    {
        if (!On) return;
        int k = Kind;
        Interlocked.Increment(ref Builds[k]);
        Interlocked.Add(ref BuildWalks[k], Walks - m.Walks);
        Interlocked.Add(ref BuildSolves[k], Solves - m.Solves);
    }
}
