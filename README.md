# IL2Native

IL2Native compiles .NET IL ahead of time to a small, fast program with no garbage collector and no .NET runtime.
Memory is reference counting decided at compile time. The first back end emits one WebAssembly module; native back
ends come later.

What it is supposed to be is in [docs/SPEC.md](docs/SPEC.md), the only design document. What it currently is, is the
code.

## Quick start

You need the .NET SDK that `global.json` pins and Node 24. Building the framework fetches dotnet/runtime's source with
`git`.

```bash
dotnet build il2native.sln -c Release
node tools/build-corelib.mjs
```

Compile a program and run it:

```bash
src/Il2Native.Cli/bin/Release/net11.0/il2native path/to/app.dll -o out/app.wasm
node host/run.mjs out/app.wasm
```

From a .NET project, reference the NuGet package `Il2Native` and publish: `dotnet publish` writes the module and the
host that runs it into the publish directory (options are the `Il2Native*` MSBuild properties in
[build/Il2Native.targets](build/Il2Native.targets)):

```bash
dotnet add package Il2Native
dotnet publish -c Release
node bin/Release/net11.0/publish/host/run.mjs bin/Release/net11.0/publish/App.wasm
```

Make the package from this repository with `dotnet pack src/Il2Native.Package -c Release -o artifacts/packages` (after
the framework is built); `node tools/package-check.mjs` checks it end to end.

Run the tests (each program runs under .NET and through the compiler, and the outputs must match):

```bash
tests/Il2Native.IL.Tests/bin/Release/net11.0/Il2Native.IL.Tests
```

Licence: MIT ([LICENSE](LICENSE)). Third-party sources built in are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
