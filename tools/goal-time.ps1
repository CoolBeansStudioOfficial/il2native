# The goal's measurement (docs/MIDDLE-END-PLAN.md section 0, ME-D.1): the command line compiled ahead of time, alone, IL to the
# finished module, cache off, beside NativeAOT's ilc plus link of the same programs (tools/nativeaot-time.ps1's saved numbers,
# tests/out/middle/nativeaot.json). Run on the homelab from the repository root (`node tools/middle-gate.mjs goal` calls it):
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\goal-time.ps1 [-Programs hello,f179,bench,f449] [-Runs 3] [-Phases]
# The compiler first: dotnet publish src\Il2Native.Cli -c Release -r win-x64 -p:Aot=true -o artifacts\il2native-aot
#
# Each program's C# is compiled to IL first, outside the timed region, with `dotnet build` of a project as NativeAOT's measurement
# has it (net11.0, unsafe code allowed, nullable off, invariant globalization: tools/nativeaot-time.ps1's project without
# PublishAot), so both start from the same kind of IL: the program's assembly against the reference assemblies. The timed run is
# `il2native <program.dll> -o <module> --framework artifacts\framework`, given the assembly (a project would be built inside the
# timed region), with IL2NATIVE_CACHE=off; the runtime settings are the published compiler's own (src/Il2Native.Cli's project:
# server collector, 8 GiB heap limit), and the DOTNET_ variables that would override them are cleared. Best wall and best CPU
# (process total, every thread) of -Runs runs. -Phases: the runs with IL2NATIVE_IL_PHASES=1 (slower), and the best run's
# start-up marks printed (process start, main, compile, first import).
# Writes tests/out/middle/goal.json.
param([string]$Programs = 'hello,f179,bench,f449', [int]$Runs = 3, [switch]$Phases, [string]$Compiler = '')
$root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
if ($Compiler -eq '') { $Compiler = "$root\artifacts\il2native-aot\il2native.exe" }
if (-not (Test-Path $Compiler)) { "goal: no compiler at $Compiler (dotnet publish src\Il2Native.Cli -c Release -r win-x64 -p:Aot=true -o artifacts\il2native-aot)"; exit 2 }
$fw = "$root\artifacts\framework"
if (-not (Test-Path "$fw\System.Private.CoreLib.dll")) { "goal: no framework at $fw (node tools/build-corelib.mjs)"; exit 2 }
$work = "$root\tests\out\middle\goal"
New-Item -ItemType Directory -Force $work | Out-Null

# (the speed gate's programs, by the same names: tools/middle-gate.mjs speed, tools/nativeaot-time.ps1)
$fwPrograms = "$root\tests\Il2Native.IL.Tests\FrameworkPrograms"
$hello = "using System;`nclass P { static int Main() { Console.WriteLine(`"Hello, World!`"); return 0; } }`n"
$bench = [IO.File]::ReadAllText("$root\tools\bench\Programs.cs") + "`nstatic class IlMain { static void Main() => Bench.RunAll(); }`n"
$sources = @{ hello = $hello; bench = $bench; f10 = "$fwPrograms\f10_string_empty.cs"; f179 = "$fwPrograms\f179_canonical_lookups.cs"; f449 = "$fwPrograms\f449_expression_trees_captures.cs" }

$naot = @{}
$naotFile = "$root\tests\out\middle\nativeaot.json"
if (Test-Path $naotFile) { foreach ($r in (Get-Content $naotFile -Raw | ConvertFrom-Json)) { $naot[$r.name] = $r } }
else { "goal: no $naotFile (tools\nativeaot-time.ps1): NativeAOT's column is empty" }

$rows = @()
foreach ($k in $Programs.Split(',')) {
  $k = $k.Trim()
  if (-not $sources.ContainsKey($k)) { "goal: no program $k (hello, f10, f179, bench, f449)"; continue }
  $d = "$work\$k"
  Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue
  New-Item -ItemType Directory -Force $d | Out-Null
  $src = $sources[$k]
  if ($src.EndsWith('.cs') -and (Test-Path $src)) { Copy-Item $src "$d\Program.cs" } else { [IO.File]::WriteAllText("$d\Program.cs", $src) }
  @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><AssemblyName>p</AssemblyName><UseAppHost>false</UseAppHost>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks><Nullable>disable</Nullable><InvariantGlobalization>true</InvariantGlobalization>
    <NoWarn>$(NoWarn);CS8632</NoWarn>
  </PropertyGroup>
</Project>
'@ | Out-File "$d\p.csproj" -Encoding utf8
  # (C# to IL, not timed)
  Push-Location $d
  $o = dotnet build -c Release -nologo -v q 2>&1
  $built = $LASTEXITCODE
  Pop-Location
  $dll = "$d\bin\Release\net11.0\p.dll"
  if ($built -ne 0 -or -not (Test-Path $dll)) { "goal: $k`: dotnet build failed"; $o | Select-Object -Last 10; continue }

  $best = $null; $bestCpu = [long]::MaxValue; $bestLog = ''
  foreach ($i in 1..$Runs) {
    $si = New-Object System.Diagnostics.ProcessStartInfo
    $si.FileName = $Compiler
    $si.Arguments = "`"$dll`" -o `"$d\$k.wasm`" --framework `"$fw`""
    $si.UseShellExecute = $false
    $si.RedirectStandardError = $true
    $si.RedirectStandardOutput = $true
    $si.WorkingDirectory = $d
    $si.EnvironmentVariables['IL2NATIVE_CACHE'] = 'off'
    foreach ($v in 'IL2NATIVE_CACHE_DIR', 'IL2NATIVE_IL_PHASES', 'DOTNET_gcServer', 'DOTNET_GCHeapHardLimit', 'DOTNET_gcConcurrent', 'DOTNET_GCgen0size') { $si.EnvironmentVariables.Remove($v) }
    if ($Phases) { $si.EnvironmentVariables['IL2NATIVE_IL_PHASES'] = '1' }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = [Diagnostics.Process]::Start($si)
    $errTask = $p.StandardError.ReadToEndAsync()
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $p.WaitForExit()
    $sw.Stop()
    $wall = $sw.ElapsedMilliseconds
    $cpu = [long]$p.TotalProcessorTime.TotalMilliseconds
    $log = $errTask.Result + $outTask.Result
    [IO.File]::WriteAllText("$d\run$i.log", $log)
    if ($p.ExitCode -ne 0) { "goal: $k`: the compile exited $($p.ExitCode)"; ($log -split "`n") | Select-Object -First 20; $best = $null; break }
    if ($best -eq $null -or $wall -lt $best) { $best = $wall; $bestLog = $log }
    if ($cpu -lt $bestCpu) { $bestCpu = $cpu }
  }
  if ($best -eq $null) { continue }
  $n = $naot[$k]
  $naotTotal = 0; $ratio = ''
  if ($n -ne $null) { $naotTotal = [int]$n.total; $ratio = '{0:F2}' -f ($best / $naotTotal) }
  "{0,-6} ours wall {1,6} ms  cpu {2,6} ms   NativeAOT ilc {3,5} + link {4,4} = {5,5} ms   ours / NativeAOT {6}" -f $k, $best, $bestCpu, $n.ilc, $n.link, $naotTotal, $ratio
  if ($Phases) { ($bestLog -split "`n") | Where-Object { $_ -match '^start ' } | ForEach-Object { '         ' + $_.TrimEnd() } }
  $rows += [pscustomobject]@{ name = $k; wall = $best; cpu = $bestCpu; runs = $Runs; naot = $naotTotal; ratio = $ratio }
}
$rows | ConvertTo-Json | Out-File "$root\tests\out\middle\goal.json" -Encoding utf8
$asked = @($Programs.Split(',')).Count
$met = @($rows | Where-Object { $_.naot -gt 0 -and $_.wall -le $_.naot }).Count
"goal: $met of $asked programs at or under NativeAOT's time ($(@($rows).Count) measured)"
if ($met -lt $asked) { exit 1 }
