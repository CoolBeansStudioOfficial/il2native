# Getting started

From a fresh clone to a .NET program running as WebAssembly: build il2wasm, compile hello and a small project with a
class library and a NuGet package, and run them in Node. Every command below was run, in this order, in a fresh Linux
container with empty NuGet and il2wasm caches (2026-12-06). Times are from a 4-core machine.

Steps marked **(to be replaced)** are today's way. [PRODUCT.md](PRODUCT.md) section 4 plans to replace them with
packages, templates and a loader; the note on each step says with what.

## 1. Requirements

- **.NET SDK 11.0.100** or a later 11.0 feature band. It must be a released SDK: `global.json` does not accept a
  preview of 11. **(To be replaced:** section 4.1 relaxes `global.json` to "11.0 with roll-forward".) On Linux the
  official install script works:

  ```bash
  curl -sSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
  ```

  ```bash
  bash dotnet-install.sh --channel 11.0
  ```

  It installs to `~/.dotnet`. Put that directory on `PATH` and set `DOTNET_ROOT` to it (the compiler's apphost needs
  `DOTNET_ROOT` when the SDK is not installed system-wide). On Windows and macOS, use the installer from
  https://dotnet.microsoft.com/download/dotnet/11.0.
- **Node 24** (WASM exception handling with `exnref`, shared memory), from https://nodejs.org.
- **git**: the framework build fetches part of dotnet/runtime's sources with it.

Check:

```bash
dotnet --version
```

```bash
node --version
```

The first should print `11.0.100` or later, the second `v24.` and more.

## 2. Build il2wasm

```bash
git clone https://github.com/CoolBeansStudioOfficial/il2wasm
```

```bash
cd il2wasm
```

```bash
dotnet build il2wasm.sln -c Release
```

This builds the compiler, the command line and the test runner (about 15 s). Then build the framework, il2wasm's
System.Private.CoreLib and the stock library assemblies beside it, into `artifacts/framework`:

```bash
node tools/build-corelib.mjs
```

**(To be replaced:** section 4.1 ships a prebuilt framework, restored like a runtime pack, so no user builds CoreLib.)
The first run takes about a minute:

- It fetches dotnet/runtime's sources at `v11.0.0` with `git` (about 60 MB). They are cached in `IL2WASM_CACHE` when
  that variable is set; otherwise in the local application data folder (`%LOCALAPPDATA%\il2wasm` on Windows,
  `~/.local/share/il2wasm` on Linux).
- It restores the browser-wasm runtime pack through NuGet (about 165 MB in the NuGet cache).
- The framework itself is about 27 MB.

Later runs reuse both caches.

## 3. Hello

A project anywhere on disk. The commands below create it next to the clone, and they are run from the folder that holds
both `il2wasm` and `hello`:

```bash
dotnet new console -o hello
```

```bash
il2wasm/src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm hello -o out/hello.wasm
```

**(To be replaced:** section 4.1's NuGet package brings the compiler and the `dotnet new` templates; section 4.3 makes
`dotnet run` do this.) On Windows the command is `il2wasm\src\Il2Wasm.Cli\bin\Release\net11.0\il2wasm.exe`.

- The command line runs `dotnet build` on the project (NuGet restore included) and compiles its output. An assembly
  may be given instead of a project.
- It writes `out/hello.wasm` (about 280 KB) and the source map beside it (`hello.wasm.map`).
- Diagnostics come in MSBuild's form: `file(line,col): warning IL2W1001: ...`.
- `il2wasm` with no arguments lists the options.

Run it:

```bash
node il2wasm/host/run.mjs out/hello.wasm
```

```
Hello, World!
```

**(To be replaced:** section 4.2's loader, `il2wasm.mjs`, runs a module in a page or in Node. `host/run.mjs` is the
reference host for tests and development.)

## 4. A small project: a class library and a NuGet package

The same folder. An app and a library, with Humanizer from NuGet:

```bash
mkdir todo
```

```bash
cd todo
```

```bash
dotnet new classlib -o TodoLib
```

```bash
dotnet new console -o TodoApp
```

```bash
dotnet add TodoApp reference TodoLib/TodoLib.csproj
```

```bash
dotnet add TodoApp package Humanizer.Core
```

```bash
rm TodoLib/Class1.cs
```

`TodoLib/TodoList.cs`:

```csharp
namespace TodoLib;

public sealed record TodoItem(int Id, string Title, DateTime Due, bool Done = false);

public sealed class TodoList
{
    readonly List<TodoItem> _items = [];

    public TodoItem Add(string title, DateTime due)
    {
        var item = new TodoItem(_items.Count + 1, title, due);
        _items.Add(item);
        return item;
    }

    public void Complete(int id)
    {
        int i = _items.FindIndex(t => t.Id == id);
        if (i < 0) throw new KeyNotFoundException($"no item {id}");
        _items[i] = _items[i] with { Done = true };
    }

    public IEnumerable<TodoItem> Open() => _items.Where(t => !t.Done).OrderBy(t => t.Due);
}
```

`TodoApp/Program.cs`:

```csharp
using Humanizer;
using TodoLib;

var now = new DateTime(2026, 1, 1, 9, 0, 0);
var list = new TodoList();
list.Add("write the report", now.AddDays(2));
list.Add("review the design", now.AddHours(5));
list.Add("book the train", now.AddDays(7));
list.Complete(1);

foreach (var item in list.Open())
    Console.WriteLine($"{item.Id}. {item.Title.Humanize(LetterCasing.Sentence)}, due {item.Due.Humanize(utcDate: false, dateToCompareAgainst: now)}");

try { list.Complete(42); }
catch (KeyNotFoundException e) { Console.WriteLine("error: " + e.Message); }

await Task.Delay(100);
Console.WriteLine($"{"item".ToQuantity(list.Open().Count())} left; arguments: {string.Join(" ", args)}");
```

First under .NET, the oracle:

```bash
dotnet run --project TodoApp -- a b
```

Then compile it and run the module. The arguments after `--` are the program's:

```bash
../il2wasm/src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm TodoApp -o out/todo.wasm
```

```bash
node ../il2wasm/host/run.mjs out/todo.wasm -- a b
```

Both print:

```
2. Review the design, due 5 hours from now
3. Book the train, due 7 days from now
error: no item 42
2 items left; arguments: a b
```

The compile takes about a minute. The module is about 3 MB: Humanizer brings its resources and much of the library.

## 5. `dotnet publish`

`build/Il2Wasm.targets` compiles a project as part of `dotnet publish`. **(To be replaced:** section 4.1's package
brings the targets by a package reference, and section 4.2's publish produces a static folder for the web.) The sample
in the repository imports it already. From the clone:

```bash
dotnet publish samples/publish-hello -c Release -p:Il2WasmPublish=true
```

```bash
node host/run.mjs samples/publish-hello/bin/Release/net11.0/publish/PublishHello.wasm
```

```
hello from dotnet publish
```

For your own project, import the targets in its `.csproj`, before `</Project>`. The path is relative to the project's
folder: from `todo/TodoApp` it is

```xml
  <Import Project="../../il2wasm/build/Il2Wasm.targets" />
```

Then, from `todo`:

```bash
dotnet publish TodoApp -c Release -p:Il2WasmPublish=true
```

The module and its source map are in `TodoApp/bin/Release/net11.0/publish/` (`TodoApp.wasm`, `TodoApp.wasm.map`).
The targets' properties are listed at the top of `build/Il2Wasm.targets`:

- `Il2WasmChecked`;
- `Il2WasmNoThreads` (a page's main thread without workers);
- `Il2WasmMaxPages`;
- `Il2WasmKeepMetadata`;
- `Il2WasmSourceMapUrl`;
- `Il2WasmStateExports`;
- the item `Il2WasmPlugin`.

## 6. The checked build

`--checked` (or `-p:Il2WasmChecked=true` with publish) makes the checked build: freed memory is poisoned and never reused,
and reference counts are verified. Use it when a module misbehaves:

```bash
../il2wasm/src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm TodoApp -o out/todo-checked.wasm --checked
```

```bash
node ../il2wasm/host/run.mjs out/todo-checked.wasm -- a b
```

## Next

- Exports and imports: a static method marked `[UnmanagedCallersOnly(EntryPoint = "name")]` is an export. A package
  gives code something of its host with `[DllImport("module"), WasmImportLinkage]` and a `module.imports.mjs` beside
  its assembly ([PACKAGES.md](PACKAGES.md)). Calling exports with arguments from JavaScript needs your own host code
  today, built on `host/engine.mjs`. **(To be replaced:** section 4.2's loader exposes exports with arguments, and
  section 4.5 generates `.d.ts` for them.)
- The browser: `host/web/` and [host/README.md](../host/README.md) (a page's main thread, workers, the headers a
  threaded module needs).
- What works and what is open: [STATUS.md](STATUS.md). The design: [SPEC.md](SPEC.md).
