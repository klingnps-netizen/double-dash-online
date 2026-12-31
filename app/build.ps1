<#
Double Dash Online - build script (lead / integrator owns this file).

  powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package <name> [-Test]

  -Package Contracts | NetL2 | NetOverlay | Rooms | Engine | Ui | Tests | App | All
  -Test     run the self-test exe(s) that were just built; a failing test fails the build

What each package build compiles (nothing else, so one builder's unfinished code
can never break another builder's build):

  Contracts   src\Contracts\**            -> out\Contracts\Contracts.dll
                                          -> out\Contracts\Contracts.SelfTest.exe
  <Package>   src\Contracts\**            -> out\<Package>\Contracts.dll   (private copy)
              src\<Package>\**            -> out\<Package>\<Package>.dll   (references Contracts.dll only)
              src\<Package>\** + SelfTest -> out\<Package>\<Package>.SelfTest.exe
  Tests       as a package, sources from src\Tests\** and app\tests\**
  App         every package's sources     -> out\App\DoubleDashOnline.exe  (WinExe, x64)
              the same + Tests sources    -> out\App\DoubleDashOnline.Tests.exe (console)
  All         every package on its own, then App

Folder conventions inside a package:
  SelfTest\      compiled only into <Package>.SelfTest.exe. Entry point must be
                 class Ddo.<Package>.SelfTest.Program with  static int Main(string[] args).
  Integration\   (Tests package only) compiled only into DoubleDashOnline.Tests.exe, where
                 every package is present. Entry point Ddo.Tests.Integration.Program.
  obj\ bin\      ignored.

Compiler: C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe, C# 5, warnings are
errors except obsolete-API warnings (CS0612, CS0618). Exit code 0 = everything asked
for was built (and, with -Test, passed).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Contracts', 'NetL2', 'NetOverlay', 'Rooms', 'Engine', 'Ui', 'Tests', 'App', 'All')]
    [string]$Package,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Src = Join-Path $Root 'src'
$Out = Join-Path $Root 'out'
$Fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$Csc = Join-Path $Fw 'csc.exe'

if (-not (Test-Path $Csc)) {
    Write-Host "BUILD FAIL: compiler not found at $Csc"
    exit 2
}

$BaseRefs = @(
    'System.dll', 'System.Core.dll', 'System.Numerics.dll', 'System.Xml.dll',
    'System.Web.Extensions.dll', 'System.IO.Compression.dll',
    'System.IO.Compression.FileSystem.dll', 'Microsoft.CSharp.dll'
) | ForEach-Object { Join-Path $Fw $_ }

$WpfRefs = @(
    'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\WindowsBase.dll',
    'System.Xaml.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll'
) | ForEach-Object { Join-Path $Fw $_ }

# The packages that end up inside the product exe, in a fixed order.
$ProductPackages = @('NetL2', 'NetOverlay', 'Rooms', 'Engine', 'Ui')
$WpfPackages = @('Ui', 'App')

function Get-PackageDirs([string]$name) {
    $dirs = @()
    $main = Join-Path $Src $name
    if (Test-Path $main) { $dirs += $main }
    if ($name -eq 'Tests') {
        $alt = Join-Path $Root 'tests'
        if (Test-Path $alt) { $dirs += $alt }
    }
    return , $dirs
}

# kind: 'lib' = no SelfTest, no Integration; 'selftest' = no Integration; 'all' = everything
function Get-Sources([string]$name, [string]$kind) {
    $files = @()
    foreach ($dir in (Get-PackageDirs $name)) {
        $found = Get-ChildItem -Path $dir -Recurse -Filter *.cs -File -ErrorAction SilentlyContinue
        foreach ($f in $found) {
            $rel = $f.FullName.Substring($dir.Length)
            if ($rel -match '\\(obj|bin)\\') { continue }
            if ($kind -ne 'all' -and $rel -match '\\Integration\\') { continue }
            if ($kind -eq 'lib' -and $rel -match '\\SelfTest\\') { continue }
            $files += $f.FullName
        }
    }
    return , $files
}

function Test-HasFolder([string]$name, [string]$folder) {
    foreach ($dir in (Get-PackageDirs $name)) {
        $hit = Get-ChildItem -Path $dir -Recurse -Filter *.cs -File -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName.Substring($dir.Length) -match ('\\' + $folder + '\\') } |
            Select-Object -First 1
        if ($hit) { return $true }
    }
    return $false
}

function Invoke-Csc {
    param(
        [string]$Target, # library | exe | winexe
        [string]$OutFile,
        [string[]]$Sources,
        [string[]]$Refs,
        [string]$Main,
        [string[]]$Extra
    )
    $outDir = Split-Path -Parent $OutFile
    if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
    $lines = @(
        '/nologo', '/langversion:5', '/warn:4',
        '/warnaserror+', '/warnaserror-:612,618',
        '/platform:x64', '/optimize+', '/debug:pdbonly', '/codepage:65001', '/utf8output',
        "/target:$Target",
        ('/out:"' + $OutFile + '"')
    )
    if ($Main) { $lines += "/main:$Main" }
    if ($Extra) { $lines += $Extra }
    foreach ($r in $Refs) { $lines += ('/reference:"' + $r + '"') }
    foreach ($s in $Sources) { $lines += ('"' + $s + '"') }
    $rsp = $OutFile + '.rsp'
    [System.IO.File]::WriteAllLines($rsp, $lines, (New-Object System.Text.UTF8Encoding($false)))
    # /noconfig only works on the command line itself, not inside a response file.
    $output = & $Csc '/noconfig' ('@' + $rsp) 2>&1
    $code = $LASTEXITCODE
    foreach ($line in $output) { Write-Host $line }
    if ($code -ne 0) {
        if (Test-Path $OutFile) { Remove-Item -Force $OutFile -ErrorAction SilentlyContinue }
        return $false
    }
    return $true
}

function Invoke-SelfTest([string]$exe) {
    Write-Host "TEST  $exe"
    # Send the test's lines to the host, not into this function's return value.
    & $exe 2>&1 | ForEach-Object { Write-Host $_ }
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        Write-Host "TEST FAIL (exit code $code): $exe"
        return $false
    }
    Write-Host "TEST OK: $exe"
    return $true
}

# Returns 'ok', 'skip' (no sources yet) or 'fail'.
function Build-Contracts([string]$outDir, [bool]$withSelfTest) {
    $lib = Get-Sources 'Contracts' 'lib'
    if ($lib.Count -eq 0) { Write-Host 'BUILD FAIL: src\Contracts has no sources'; return 'fail' }
    $dll = Join-Path $outDir 'Contracts.dll'
    if (-not (Invoke-Csc -Target library -OutFile $dll -Sources $lib -Refs $BaseRefs)) { return 'fail' }
    if ($withSelfTest -and (Test-HasFolder 'Contracts' 'SelfTest')) {
        $all = Get-Sources 'Contracts' 'selftest'
        $exe = Join-Path $outDir 'Contracts.SelfTest.exe'
        if (-not (Invoke-Csc -Target exe -OutFile $exe -Sources $all -Refs $BaseRefs -Main 'Ddo.Contracts.SelfTest.Program')) { return 'fail' }
        if ($Test -and -not (Invoke-SelfTest $exe)) { return 'fail' }
    }
    return 'ok'
}

function Build-Package([string]$name) {
    Write-Host "=== $name ==="
    if ($name -eq 'Contracts') {
        return (Build-Contracts (Join-Path $Out 'Contracts') $true)
    }
    $lib = Get-Sources $name 'lib'
    $all = Get-Sources $name 'selftest'
    if ($all.Count -eq 0) {
        Write-Host "SKIP  ${name}: no sources yet"
        return 'skip'
    }
    $outDir = Join-Path $Out $name
    # A private copy of Contracts.dll, so builders running at the same moment never share an output file.
    if ((Build-Contracts $outDir $false) -ne 'ok') { return 'fail' }
    $contracts = Join-Path $outDir 'Contracts.dll'
    $refs = @($BaseRefs) + @($contracts)
    if ($WpfPackages -contains $name) { $refs += $WpfRefs }
    if ($lib.Count -gt 0) {
        $dll = Join-Path $outDir ($name + '.dll')
        if (-not (Invoke-Csc -Target library -OutFile $dll -Sources $lib -Refs $refs)) { return 'fail' }
    }
    if (Test-HasFolder $name 'SelfTest') {
        $exe = Join-Path $outDir ($name + '.SelfTest.exe')
        $main = 'Ddo.' + $name + '.SelfTest.Program'
        if (-not (Invoke-Csc -Target exe -OutFile $exe -Sources $all -Refs $refs -Main $main)) { return 'fail' }
        if ($Test -and -not (Invoke-SelfTest $exe)) { return 'fail' }
    }
    else {
        Write-Host "NOTE  ${name}: no SelfTest folder, so no self-test exe was built"
    }
    return 'ok'
}

function Build-App {
    Write-Host '=== App (single exe) ==='
    $outDir = Join-Path $Out 'App'
    $product = New-Object 'System.Collections.Generic.List[string]'
    foreach ($p in @('Contracts') + $ProductPackages) {
        foreach ($f in (Get-Sources $p 'lib')) { $product.Add($f) }
    }
    $appSources = New-Object 'System.Collections.Generic.List[string]'
    foreach ($f in (Get-Sources 'App' 'lib')) { $appSources.Add($f) }
    if ($appSources.Count -eq 0) { Write-Host 'BUILD FAIL: src\App has no sources'; return 'fail' }
    $refs = @($BaseRefs) + @($WpfRefs)
    # The product exe is built WITHOUT debug information: with it, the compiler writes the full path
    # of the .pdb file - and so the Windows user name of whoever built it - into the exe that is
    # handed to friends. (The test exe keeps its .pdb; it is never given away.)
    $extra = @('/define:DDO_SINGLE_EXE', '/debug-')
    $stalePdb = Join-Path $outDir 'DoubleDashOnline.pdb'
    if (Test-Path $stalePdb) { Remove-Item -Force $stalePdb -ErrorAction SilentlyContinue }
    $manifest = Join-Path (Join-Path $Src 'App') 'app.manifest'
    if (Test-Path $manifest) { $extra += ('/win32manifest:"' + $manifest + '"') }
    $icon = Join-Path (Join-Path $Src 'App') 'app.ico'
    if (Test-Path $icon) { $extra += ('/win32icon:"' + $icon + '"') }
    $exe = Join-Path $outDir 'DoubleDashOnline.exe'
    $exeSources = @($product.ToArray()) + @($appSources.ToArray())
    if (-not (Invoke-Csc -Target winexe -OutFile $exe -Sources $exeSources -Refs $refs -Main 'Ddo.App.Program' -Extra $extra)) { return 'fail' }

    $testSources = New-Object 'System.Collections.Generic.List[string]'
    foreach ($f in (Get-Sources 'Tests' 'all')) { $testSources.Add($f) }
    if ($testSources.Count -gt 0) {
        $main = 'Ddo.Tests.SelfTest.Program'
        if (Test-HasFolder 'Tests' 'Integration') { $main = 'Ddo.Tests.Integration.Program' }
        $texe = Join-Path $outDir 'DoubleDashOnline.Tests.exe'
        # The app's own sources are linked in too, so the integration tests can drive the real
        # controller (src\App\AppController.cs). /main picks the test entry point.
        $texeSources = @($product.ToArray()) + @($appSources.ToArray()) + @($testSources.ToArray())
        if (-not (Invoke-Csc -Target exe -OutFile $texe -Sources $texeSources -Refs $refs -Main $main -Extra @('/define:DDO_SINGLE_EXE'))) { return 'fail' }
        if ($Test -and -not (Invoke-SelfTest $texe)) { return 'fail' }
    }
    else {
        Write-Host 'NOTE  App: no Tests sources yet, so DoubleDashOnline.Tests.exe was not built'
    }
    return 'ok'
}

$results = [ordered]@{}
if ($Package -eq 'All') {
    foreach ($p in @('Contracts') + $ProductPackages + @('Tests')) { $results[$p] = Build-Package $p }
    $results['App'] = Build-App
}
elseif ($Package -eq 'App') {
    $results['App'] = Build-App
}
else {
    $results[$Package] = Build-Package $Package
}

Write-Host ''
$failed = 0
foreach ($key in $results.Keys) {
    $r = $results[$key]
    if ($r -eq 'fail') { $failed++ }
    Write-Host ('BUILD {0,-5} {1}' -f $r.ToUpper(), $key)
}
if ($failed -gt 0) { exit 1 }
exit 0
