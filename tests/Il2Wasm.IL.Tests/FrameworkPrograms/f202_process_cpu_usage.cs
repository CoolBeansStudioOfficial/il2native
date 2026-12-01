// The process's CPU time (Environment.CpuUsage, AppDomain.MonitoringTotalProcessorTime) answers from the host's CPU clock:
// never negative, the total the sum of the two parts, and growing with work.
using System;

static class Program
{
    static void Main()
    {
        var first = Environment.CpuUsage;
        Console.WriteLine(first.UserTime >= TimeSpan.Zero && first.PrivilegedTime >= TimeSpan.Zero);
        Console.WriteLine(first.TotalTime == first.UserTime + first.PrivilegedTime);
        var domain = AppDomain.CurrentDomain.MonitoringTotalProcessorTime;
        Console.WriteLine(domain >= TimeSpan.Zero);

        // some work, then the clock has not gone back
        double x = 0;
        var until = Environment.TickCount64 + 60;
        while (Environment.TickCount64 < until) for (int i = 1; i < 1000; i++) x += Math.Sqrt(i);
        var second = Environment.CpuUsage;
        Console.WriteLine(second.TotalTime >= first.TotalTime);
        Console.WriteLine(AppDomain.CurrentDomain.MonitoringTotalProcessorTime >= domain);
        Console.WriteLine(x > 0);
    }
}
