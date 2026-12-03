using System.Runtime.InteropServices;

namespace HostImportLib;

public static class Page
{
    [DllImport("page", EntryPoint = "set_title"), WasmImportLinkage]
    static extern void SetTitleCore([MarshalAs(UnmanagedType.LPUTF8Str)] string title);

    [DllImport("page", EntryPoint = "add"), WasmImportLinkage]
    public static extern int Add(int a, int b);

    [DllImport("page", EntryPoint = "fire"), WasmImportLinkage]
    public static extern void Fire(int id);

    public static void SetTitle(string title) => SetTitleCore(title);

    public static int Events;

    [UnmanagedCallersOnly(EntryPoint = "page_event")]
    static void OnEvent(int id) { Events += id; System.Console.WriteLine("event " + id); }
}
