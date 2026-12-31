# Checks a change in minutes: every test that is not long, on WebGPU cards of more than one vendor, on an NVIDIA card through CUDA and on the
# CPU. With -Release it is what a release needs, which takes more than an hour: every test, the random programs, and Canopy building itself.
# It fails if anything fails, and if one of these devices is not there.
param(
    [switch]$Release,

    # How many classes of tests run side by side. Each opens the cards, and the long ones need much of their memory.
    [int]$At = $(if ($Release) { 2 } else { 6 })
)

$ErrorActionPreference = 'Stop'
$canopy = [IO.Path]::GetFullPath("$PSScriptRoot\..")
$tests = "$canopy\tests\Canopy.Tests"

# Leaving cards out is for work on the language alone, and no check of a change.
if ($env:CANOPY_CARDS) { throw "CANOPY_CARDS is set, which leaves cards out. Remove it." }

# Runs dotnet and stops the script if it fails.
function Invoke-Dotnet {
    dotnet @args | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $args failed." }
}

Invoke-Dotnet build "$canopy\Canopy.slnx" -v q --nologo

# The devices first, so that one that is missing is said at once and not after all other tests. A filter that matches no test
# would pass, so the number of tests that ran is looked at too.
$found = dotnet test $tests --no-build --nologo --filter "FullyQualifiedName~There_are_cards_from_more_than_one_vendor|FullyQualifiedName~There_is_a_card_for_CUDA" --logger "console;verbosity=normal"
$found | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'A device is missing: WebGPU cards of two vendors and an NVIDIA card with CUDA are needed.' }
if (@($found -match '^\s+Passed ').Count -ne 2) { throw 'The two tests that look for the devices did not both run.' }

# In quotes, because PowerShell takes the two dashes for its own when a function is given them, and what follows was a second project then.
if (-not $Release) {
    Invoke-Dotnet test $tests --no-build --nologo --filter 'Takes!=Long' '--' "xUnit.MaxParallelThreads=$At"
    Write-Output 'Checked: every test that is not long, on every device. A release needs -Release.'
    return
}

Invoke-Dotnet test $tests --no-build --nologo '--' "xUnit.MaxParallelThreads=$At"

& "$PSScriptRoot\build-itself.ps1"
Write-Output 'Checked: every test on every device, and Canopy built itself.'
