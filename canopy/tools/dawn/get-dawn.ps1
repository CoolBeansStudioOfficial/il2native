# Fetches the pinned release of Dawn, checks it, and links the WebGPU library that Canopy's tests load.
# The release holds only static libraries, so this needs Visual Studio's C++ tools.
param(
    # A copy of the archive, if there already is one.
    [string]$Archive
)

$ErrorActionPreference = 'Stop'
$release = 'v20261218.113410'
$name = 'Dawn-3ccc7b5f'
$hash = '9207c1c0796154f4167b458e0a94b90b68648f9e2cac5f2845f0098335e656ab'
$target = [IO.Path]::GetFullPath("$PSScriptRoot\..\..\..\.local\dawn")
$work = Join-Path $target 'work'
New-Item -ItemType Directory -Force $work | Out-Null

if (-not $Archive) {
    $assets = (Invoke-RestMethod "https://api.github.com/repos/google/dawn/releases/tags/$release").assets
    $asset = $assets | Where-Object { $_.name -like "$name*-windows-latest-Release.tar.gz" }
    if (-not $asset) { throw "Release $release has no Windows archive." }
    $Archive = Join-Path $work 'dawn.tar.gz'
    Invoke-WebRequest $asset.browser_download_url -OutFile $Archive -UseBasicParsing
}

if ((Get-FileHash $Archive -Algorithm SHA256).Hash -ne $hash) { throw "$Archive is not the pinned release." }
& "$env:SystemRoot\System32\tar.exe" -xf $Archive -C $work --strip-components=1
if ($LASTEXITCODE -ne 0) { throw 'The archive could not be unpacked.' }

# Every function that webgpu.h declares becomes an export.
$header = Get-Content (Get-ChildItem "$work\include" -Recurse -Filter webgpu.h | Where-Object { $_.FullName -match '\\dawn\\' } | Select-Object -First 1).FullName -Raw
$library = Get-ChildItem "$work\lib" -Filter webgpu_dawn.lib
$studio = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $studio) { throw 'Visual Studio with C++ tools was not found.' }
$functions = [regex]::Matches($header, 'WGPU_EXPORT[^;(]*?\b(wgpu\w+)\(') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique |
    ForEach-Object { if ($_ -eq 'wgpuCreateInstance') { "$_=CreateInstanceWithSystemLibraries" } else { $_ } }
Set-Content "$work\dawn.def" (@('LIBRARY webgpu_dawn', 'EXPORTS') + $functions) -Encoding ascii
Copy-Item "$PSScriptRoot\shim.cpp" $work
Set-Content "$work\link.bat" -Encoding ascii @"
@call "$studio\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
@cd /d "$work"
@cl /nologo /std:c++20 /EHsc /O2 /MD /I include /c shim.cpp || exit /b 1
@link /nologo /DLL /OUT:"$target\webgpu_dawn.dll" /DEF:dawn.def /ignore:4221 /ignore:4099 /OPT:REF shim.obj "$($library.FullName)" user32.lib onecore_apiset.lib dxguid.lib advapi32.lib || exit /b 1
"@
& cmd /c "$work\link.bat"
if ($LASTEXITCODE -ne 0) { throw 'Linking failed.' }
Remove-Item $work -Recurse -Force
Write-Output "$target\webgpu_dawn.dll"
