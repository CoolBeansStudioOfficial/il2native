# Canopy builds itself. The compiler's own rules are Canopy, so an older Canopy builds it first: the one in canopy/seed. What comes out
# builds it again, and that once more. The last two must write the same bytes for the compiler's rules.
param(
    # Puts the result into canopy/seed. That is only needed when the seed can no longer build the source, because the source uses
    # something that the seed does not have, or what the seed writes no longer fits the source.
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath("$PSScriptRoot\..\src\Canopy.Compiler")
$seed = [IO.Path]::GetFullPath("$PSScriptRoot\..\seed")
$work = [IO.Path]::GetFullPath("$PSScriptRoot\..\..\.local\canopy")
if (Test-Path $work) { Remove-Item $work -Recurse -Force }

# Builds the compiler with a Canopy, and returns the folder with the one that comes out and what was made for its rules.
function Build-With([string]$Canopy, [string]$Name) {
    $to = "$work\$Name"
    New-Item -ItemType Directory $to | Out-Null
    dotnet build $project -v q --nologo -c Release --no-incremental "-p:CanopyBuiltBy=$Canopy" "-p:CanopyMade=$to\made" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The compiler could not be built with $Canopy." }
    Copy-Item "$project\bin\Release\net10.0\*.dll" $to
    $to
}

function Get-Sums([string]$Folder) {
    (Get-ChildItem "$Folder\made" -Recurse -File -Filter *.g.cs | Sort-Object Name | ForEach-Object { "$($_.Name) $((Get-FileHash $_.FullName).Hash)" }) -join "`n"
}

$first = Build-With $seed 'first'
# What the rules of this compiler read of its frames goes into those that are built from here on.
dotnet run "$PSScriptRoot\write-frames.cs" -- "$first\Canopy.Compiler.dll" "$project\Rules\Frames.bin" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'The frames could not be read.' }
$second = Build-With $first 'second'
$third = Build-With $second 'third'
if ((Get-Sums $second) -ne (Get-Sums $third)) { throw 'The Canopy that was built writes something else than the one that built it.' }
if ($Keep) { Copy-Item "$third\Canopy.dll", "$third\Canopy.Compiler.dll" $seed }
Write-Output "Canopy built itself: $(@(Get-ChildItem "$third\made" -Recurse -File -Filter *.g.cs).Count) files, the same bytes twice."
