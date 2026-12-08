// Proof 4's program (SPEC 16): it builds the page's content and handles its events through host imports alone (Web API
// bindings, Il2Native.Interop), on the page's own thread and event loop: no .NET runtime, no JavaScript of its own.
// A button that adds items to a list (each one's text computed in C#), a counter, a timer that ticks three times, and
// a fetch of data.json whose numbers C# adds up. tools/proof4.mjs clicks the button and checks what the page shows.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Il2Native.Interop;

var doc = Dom.Document();
var app = Dom.QuerySelector(doc, "#app");
Add(app, Make(doc, "h1", "title", "A page made by C#"));
var button = Make(doc, "button", "add", "add an item");
var count = Make(doc, "p", "count", "items: 0");
var list = Make(doc, "ul", "list", null);
var ticks = Make(doc, "p", "ticks", "ticks: 0");
var data = Make(doc, "p", "data", "data: loading");
foreach (var e in new[] { button, count, list, ticks, data }) Add(app, e);

var items = new List<int>();
Dom.AddEventListener(button, "click", ev =>
{
    items.Add(items.Count + 1);
    int n = items.Count;
    var li = Make(doc, "li", "item" + n, $"item {n}: fib {Fib(n + 9)}, sum so far {items.Sum()}");
    Add(list, li);
    Dom.Release(li);
    Dom.SetTextContent(count, "items: " + n);
    Dom.Release(ev);
});

_ = Tick(ticks);
var response = await Dom.Fetch("data.json");
var text = await Dom.Text(response);
Dom.Release(response);
var numbers = text.Trim().TrimStart('[').TrimEnd(']').Split(',').Select(s => int.Parse(s.Trim())).ToArray();
Dom.SetTextContent(data, $"data: {numbers.Length} numbers, sum {numbers.Sum()}, max {numbers.Max()}");
Dom.SetAttribute(app, "data-state", "ready");
Console.WriteLine("ready");
return 0;

static async Task Tick(JSHandle ticks)
{
    for (int i = 1; i <= 3; i++)
    {
        await Task.Delay(20);
        Dom.SetTextContent(ticks, "ticks: " + i);
    }
}

static long Fib(int n) { long a = 0, b = 1; for (int i = 0; i < n; i++) (a, b) = (b, a + b); return a; }

static JSHandle Make(JSHandle doc, string tag, string id, string? text)
{
    var e = Dom.CreateElement(doc, tag);
    Dom.SetAttribute(e, "id", id);
    if (text != null) Dom.SetTextContent(e, text);
    return e;
}

static void Add(JSHandle parent, JSHandle child) => Dom.Release(Dom.AppendChild(parent, child));

static class Dom
{
    [DllImport("web", EntryPoint = "JSHandle.release"), WasmImportLinkage, WebMember(WebMemberKind.Release)]
    public static extern void Release(JSHandle h);

    [DllImport("web", EntryPoint = "globalThis.document"), WasmImportLinkage, WebMember(WebMemberKind.StaticGetter)]
    public static extern JSHandle Document();

    [DllImport("web", EntryPoint = "ParentNode.querySelector"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle QuerySelector(JSHandle self, string selectors);

    [DllImport("web", EntryPoint = "Document.createElement"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle CreateElement(JSHandle self, string localName);

    [DllImport("web", EntryPoint = "Element.setAttribute"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void SetAttribute(JSHandle self, string name, string value);

    [DllImport("web", EntryPoint = "Node.textContent"), WasmImportLinkage, WebMember(WebMemberKind.Setter)]
    public static extern void SetTextContent(JSHandle self, string? value);

    [DllImport("web", EntryPoint = "Node.appendChild"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern JSHandle AppendChild(JSHandle self, JSHandle node);

    [DllImport("web", EntryPoint = "EventTarget.addEventListener"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern void AddEventListener(JSHandle self, string type, Action<JSHandle> callback);

    [DllImport("web", EntryPoint = "globalThis.fetch"), WasmImportLinkage, WebMember(WebMemberKind.StaticMethod)]
    public static extern Task<JSHandle> Fetch(string input);

    [DllImport("web", EntryPoint = "Body.text"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
    public static extern Task<string> Text(JSHandle self);
}
