# Makes the compiler as other projects use it, for the system that this runs on. Its own rules are much code of which most runs once in
# each compilation, and .NET takes longer to translate that than to run it. So it is translated before. The folder that comes out has
# all that a project needs: Canopy.Compiler.dll as its analyzer, and Canopy.dll as its analyzer and its reference.
# For x64 the translation takes a processor with AVX2. On one without it the translated code is not used and .NET translates as the
# compiler runs, so that it still works, only as slowly as a compiler that was not translated before.
param(
    [string]$To = "$PSScriptRoot\..\..\.local\canopy\out",

    # The Canopy that builds it. tools/build-itself.ps1 makes one from the same source, and the seed gives the same rules.
    [string]$BuiltBy = "$PSScriptRoot\..\seed"
)

$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath("$PSScriptRoot\..\src\Canopy.Compiler")
$to = [IO.Path]::GetFullPath($To)
$system = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier -replace '^win\d*-', 'win-'
if (-not $system) { $system = 'win-x64' }
if (Test-Path $to) { Remove-Item $to -Recurse -Force }
dotnet publish $project -v q --nologo -c Release -r $system --self-contained false '-p:PublishReadyToRun=true' "-p:CanopyBuiltBy=$([IO.Path]::GetFullPath($BuiltBy))" -o "$to\all" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'The compiler could not be made.' }
Copy-Item "$to\all\Canopy.dll", "$to\all\Canopy.xml", "$to\all\Canopy.Compiler.dll" $to -ErrorAction SilentlyContinue
Remove-Item "$to\all" -Recurse -Force
Write-Output "$(@(Get-ChildItem $to -Filter *.dll).Count) libraries for $system in $to"
