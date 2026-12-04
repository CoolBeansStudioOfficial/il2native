using System.Runtime.InteropServices;
using HostImportLib;

Page.SetTitle("héllo from C#");
System.Console.WriteLine("add " + Page.Add(40, 2));
Page.Fire(3);
Page.Fire(4);
System.Threading.Thread.Sleep(1); // (a blocking wait on the main thread: the build notice IL2W4001)
System.Console.WriteLine("events " + Page.Events);
try { Native.Missing(); }
catch (System.DllNotFoundException) { System.Console.WriteLine("missing: DllNotFoundException"); }

static class Native
{
    // (a library with no WASM build: the call throws, and the build warns IL2W1001 at this program's source line)
    [DllImport("nosuchlib")]
    public static extern int Missing();
}
