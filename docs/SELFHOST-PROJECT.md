# A project built with no .NET install (proof 4; SPEC 10, 13)

A user writes C# and a `.csproj` with `PackageReference`s and gets a running module, with no .NET on the machine: the
packages are restored from nuget.org by JavaScript, the C# is compiled by Roslyn compiled to WebAssembly, and the IL by
il2wasm compiled to WebAssembly (docs/SELFHOST-IL.md). The same build by the tools' .NET builds gives the same bytes.

```bash
node host/build.mjs samples/selfhost-project --csc il2wasm-csc.wasm --il2wasm il2wasm.self.wasm --run
node host/build.mjs samples/selfhost-project --native --run          # the same build, the tools on .NET
node tools/selfhost-project.mjs --csc il2wasm-csc.wasm --il2wasm il2wasm.self.wasm samples/selfhost-project
```

The two modules are made as docs/SELFHOST-IL.md says: `il2wasm il2wasm.dll -o il2wasm.self.wasm --max-pages 65536` and
`bash tools/selfhost-roslyn.sh` (or the same command on `tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll`).

## The pieces

| File | What |
|---|---|
| `host/nuget.mjs` | The NuGet client: versions and ranges, frameworks, nuspecs, the dependency graph, the zip reader, NuGet's content hash, the lock file. Host-agnostic: `fetch`, `DecompressionStream` and `crypto.subtle`, files through an `io` object. |
| `host/project.mjs` | What MSBuild and the .NET SDK do for a plain C# project: read the `.csproj`, restore, write the generated sources (global usings, `TargetFrameworkAttribute`, the assembly info), and give the C# compiler's command line and the files of `bin/`. Host-agnostic as well. |
| `host/build.mjs` | The Node command: plan, run the C# compiler and il2wasm (as modules under `host/run.mjs`, or their .NET builds with `--native`), lay out `bin/<configuration>/<tfm>` (the program, its packages' runtime assemblies, the runtime config), optionally run the module. |
| `tools/selfhost-il/Csc` | Roslyn behind a small command line (`il2wasm-csc`): `-define:`, `-nullable:`, `-langversion:`, `-unsafe[+|-]`, `-pathmap`, deterministic emit with a portable PDB. |
| `tools/selfhost-project.mjs` | The proof: each project copied twice and built both ways; lock file, DLL, PDB and module equal byte for byte, and the module's output equal to the project's `expected.txt` (what `dotnet run` printed). |
| `tools/nuget-check.mjs` | The client's unit checks and a live restore of the sample whose lock file must equal NuGet's (CI's first job). |
| `samples/selfhost-project` | The sample: Markdig, Microsoft.Extensions.Logging and through it Microsoft.Extensions.DependencyInjection; its lock file is the one NuGet writes. |
| `.github/workflows/proof4.yml` | The proof on GitHub (by hand): both self-hosted modules in parallel jobs, then `selfhost-project.mjs`. |

## The restore (SPEC 8: "Restore is .NET's")

- The feed is a NuGet V3 service index (nuget.org by default, `--feed`); the client uses its flat container
  (`PackageBaseAddress/3.0.0`): the version list, the nuspec and the `.nupkg` of each package.
- The graph is NuGet's for the common case: a reference takes the lowest version its range allows; a direct reference
  wins over a transitive one (nearest wins); a package two parents ask for takes the highest of their lower bounds
  (cousins); each package's dependency group is the nearest compatible framework's.
- Pruning: a dependency the target framework provides (the reference pack's `data/PackageOverrides.txt`) at the asked
  version or below is not restored, as the SDK's conflict resolution has it. For the sample on net11.0 that drops
  `Microsoft.Extensions.*.Abstractions`, `Options` and `Primitives`, which .NET 11's framework now carries.
- The lock file is NuGet's `packages.lock.json`, written as NuGet writes it (order, range forms, no final newline),
  with NuGet's content hash (the SHA-512 of the package with its signature taken out). A restore takes the lock file's
  versions and refuses a package whose hash differs; `--no-lock` resolves again. `dotnet restore` accepts the lock file
  it writes, and for the sample writes the same one (tools/nuget-check.mjs).
- The packages folder has the global-packages layout (`<id>/<version>/`, lower case), holding what a build reads: the
  nuspec, `lib/`, `ref/`, `data/` and `runtimes/browser-wasm/`. It is not NuGet's own folder (default
  `~/.il2wasm/packages`, `$IL2WASM_PACKAGES`, `--packages`): a package there is not complete for the SDK.
- The framework's reference assemblies come from the `Microsoft.NETCore.App.Ref` package of the target framework's
  version (11.0.0 for net11.0), restored the same way, so the C# compiler needs no .NET install either.
- Assets: compile against `ref/<tfm>` when the package has it, else `lib/<tfm>`; run `runtimes/browser-wasm/lib/<tfm>`
  when present, else `lib/<tfm>`; the nearest framework of each.

## The project

Read from the `.csproj` (`Sdk="Microsoft.NET.Sdk"` only): `OutputType`, `TargetFramework` (net5.0 or later),
`AssemblyName`, `Nullable`, `ImplicitUsings`, `LangVersion`, `AllowUnsafeBlocks`, `DefineConstants`,
`InvariantGlobalization`, `Version`, `Company`, `Product`, `Title`, `Configuration`, `PackageReference`, `Using`,
`Compile Remove`. The sources are `**/*.cs` outside `bin/` and `obj/`, in ordinal order, then the generated files, whose
text is the SDK 11's. The C# compiler gets the SDK's defines (`TRACE`, `RELEASE`, `NET`, `NET11_0`, ... `_OR_GREATER`),
the language version of the target framework (C# 15 for net11.0), and `-pathmap <project>/=/_/`, so the output does
not depend on where the project sits.

## Limits

- Not read: `Directory.Build.props`/`.targets`, imports, conditions, `ProjectReference`, `TargetFrameworks`, other SDKs
  (Web, Razor), MSBuild tasks and `.props`/`.targets` in packages, content files. Each is an error naming it, not a
  silent difference.
- No analyzers and no source generators: the SDK runs the framework's generators (Regex, JSON, logging, LibraryImport)
  and the packages' ones; a project that uses `[GeneratedRegex]`, `[JsonSerializable]`, `[LoggerMessage]` or
  `[LibraryImport]` does not build the same way. Running them means loading analyzer assemblies in the self-hosted
  Roslyn, which il2wasm's closed world does not have yet.
- The restore: one feed, no authentication, no floating versions (`1.*`), a version conflict takes the higher
  version where NuGet reports NU1605, runtime assets for browser-wasm only. The reference pack is not in the lock file
  (as with the SDK) and is not checked against a hash.
- The DLL equals `dotnet build`'s only up to what the SDK adds and il2wasm-csc does not (the PDB's path, analyzer
  config, `/highentropyva`): the comparison that holds is the WebAssembly toolchain against the same toolchain on .NET.
- In the browser: `host/nuget.mjs` and `host/project.mjs` take files through `io`, and `host/web/vfs.mjs` can serve
  them, but no page drives a build yet (`host/build.mjs` is the Node driver). nuget.org's flat container sends CORS
  headers, so a page can restore from it directly.

## Results
