// An async Main (the compiler's AsyncHelpers.HandleAsyncEntryPoint): the program runs to its end and its exit code is Main's result.
// dotnet/runtime's browser file hands the result to the page's JavaScript; a module's host has none, so the non-browser body is used
// (the task is waited for).
using System;
using System.Threading.Tasks;

static class Program
{
    static async Task<int> Main()
    {
        Console.WriteLine("start");
        await Task.Yield();
        int v = await Task.Run(() => 40 + 2);
        Console.WriteLine("value " + v);
        return 0;
    }
}
