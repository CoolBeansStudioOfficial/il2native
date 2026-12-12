# NativeAOT's time for the speed gate's programs (docs/MIDDLE-END-PLAN.md, the hard goal): each program published once with
# PublishAot (which writes the compiler's response file), then ilc.exe run three times over that file and the linker's time read from
# the build. Run on the homelab from the repository root, after `node tools/middle-gate.mjs speed` has written its programs:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\nativeaot-time.ps1
$root = Split-Path -Parent $PSScriptRoot
$work = "$root\tests\out\middle\aot"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
New-Item -ItemType Directory -Force $work | Out-Null
$speed = "$root\tests\out\middle\gate\speed"
$progs = [ordered]@{ hello = "$speed\hello.cs"; f10 = "$root\tests\Il2Native.IL.Tests\FrameworkPrograms\f10_string_empty.cs"; f179 = "$root\tests\Il2Native.IL.Tests\FrameworkPrograms\f179_canonical_lookups.cs"; bench = "$speed\bench.cs"; f449 = "$root\tests\Il2Native.IL.Tests\FrameworkPrograms\f449_expression_trees_captures.cs" }
$ilc = (Get-ChildItem "$env:USERPROFILE\.nuget\packages\runtime.win-x64.microsoft.dotnet.ilcompiler" -Recurse -Filter ilc.exe -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1).FullName
$rows = @()
foreach ($k in $progs.Keys) {
  $src = $progs[$k]; if (-not (Test-Path $src)) { "$k`: no source at $src"; continue }
  $d = "$work\$k"; Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $d | Out-Null
  Copy-Item $src "$d\Program.cs"
  @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><PublishAot>true</PublishAot>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks><Nullable>disable</Nullable><InvariantGlobalization>true</InvariantGlobalization>
    <NoWarn>$(NoWarn);CS8632;IL2026;IL3050;IL2075;IL2070;IL2072;IL2067;IL2057;IL2060;IL2055;IL2080;IL2090;IL2091;IL3000;IL2104;IL3053</NoWarn>
  </PropertyGroup>
</Project>
'@ | Out-File "$d\p.csproj" -Encoding utf8
  Push-Location $d
  $o = dotnet publish -c Release -r win-x64 -clp:PerformanceSummary -v:n 2>&1
  if ($LASTEXITCODE -ne 0) { "$k`: publish failed"; Pop-Location; continue }
  $link = 0; foreach ($line in $o) { if ($line -match '^\s*(\d+) ms\s+LinkNative\s+\d+ calls') { $link = [int]$Matches[1] } }
  $rsp = Get-ChildItem "$d\obj" -Recurse -Filter *.ilc.rsp | Select-Object -First 1
  $times = @()
  foreach ($i in 1..3) {
    Get-ChildItem $rsp.DirectoryName -Filter *.obj | Remove-Item -ErrorAction SilentlyContinue
    $sw = [Diagnostics.Stopwatch]::StartNew()
    cmd /c "`"$ilc`" @$($rsp.FullName) 2>&1" | Out-Null
    $times += $sw.ElapsedMilliseconds
  }
  $best = ($times | Measure-Object -Minimum).Minimum
  "{0,-6} ilc {1,5} ms  link {2,4} ms  total {3,5} ms" -f $k, $best, $link, ($best + $link)
  $rows += [pscustomobject]@{ name = $k; ilc = $best; link = $link; total = $best + $link }
  Pop-Location
}
$rows | ConvertTo-Json | Out-File "$root\tests\out\middle\nativeaot.json" -Encoding utf8

# The two real projects (the plan's section 0): Roslyn's compiler as a program (tools/selfhost-il/Csc) and a Stride game
# (tools/stride-bench). One publish each; the times are MSBuild's own for the IlcCompile and LinkNative targets.
$projects = [ordered]@{ roslyn = "$root\tools\selfhost-il\Csc"; stride = "$root\tools\stride-bench" }
$big = @()
foreach ($k in $projects.Keys) {
  $d = "$work\$k"; Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue; Copy-Item $projects[$k] $d -Recurse
  Remove-Item "$d\bin", "$d\obj" -Recurse -Force -ErrorAction SilentlyContinue
  Push-Location $d
  $o = dotnet publish -c Release -r win-x64 -p:PublishAot=true -clp:PerformanceSummary -v:n 2>&1
  if ($LASTEXITCODE -ne 0) { "$k`: publish failed"; Pop-Location; continue }
  $link = 0; $ilcMs = 0
  foreach ($line in $o) { if ($line -match '^\s*(\d+) ms\s+LinkNative\s+\d+ calls') { $link = [int]$Matches[1] }; if ($line -match '^\s*(\d+) ms\s+IlcCompile\s+\d+ calls') { $ilcMs = [int]$Matches[1] } }
  $warn = ($o | ? { $_ -match 'warning IL' } | Measure-Object).Count
  "{0,-6} ilc {1,5} ms  link {2,4} ms  total {3,5} ms  ({4} trim and AOT warnings)" -f $k, $ilcMs, $link, ($ilcMs + $link), $warn
  $big += [pscustomobject]@{ name = $k; ilc = $ilcMs; link = $link; total = $ilcMs + $link; warnings = $warn }
  Pop-Location
}
$big | ConvertTo-Json | Out-File "$root\tests\out\middle\nativeaot-projects.json" -Encoding utf8
