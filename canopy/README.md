# Canopy

Canopy is a rule language in C# and the solver for it. A program is a set of rules over tables. Canopy solves the whole set when it is
built, into one general form that a graphics card or a processor runs. The same input gives the same bytes on every device.

`docs/CANOPY.md` specifies it. `tests/Canopy.Examples` has the example of the specification and others.

## Using it

A project needs .NET 10 and C# 14, and imports one file:

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <LangVersion>14</LangVersion>
</PropertyGroup>
<Import Project="path/to/canopy/src/Canopy.Compiler/Use.props" />
```

`tools/give-out.ps1` makes the libraries without the source: `Canopy.dll`, which a project refers to and has as an analyzer, and
`Canopy.Compiler.dll`, which it has as an analyzer.

A program runs through WebGPU, through CUDA on NVIDIA cards, or on processors. WebGPU needs the Dawn library, which `tools/dawn` makes from Dawn's release.

A run keeps nothing for the next one. What a run says in `Next` is passed to the next by whoever calls it, and makes that one faster.

## Building and testing it

Canopy's own rules are written in Canopy, so an older one in `seed` builds it. `tools/build-itself.ps1` has the result build itself again
and compares the bytes. `tools/check.ps1` checks a change in minutes, and with
`-Release` runs every test on every device, the random programs, and then that.

## Known limits

`Limits.cs` says for each operation which method it uses, what is proven, and where a faster one is known. The cost report of a pipeline shows it.
