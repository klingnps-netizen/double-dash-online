# The friend pack: dist\ must hold the program that was built last, and nothing that does not belong there.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests\pack.ps1             put the exe and the patch into dist\, then check
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests\pack.ps1 -Check      only check; changes nothing
#   ... -Zip C:\some\where\pack.zip                                                also write the zip for friends (with -Check: look into it)
#
# The last step of every change to the program, after  build.ps1 -Package App .
# Exit code 0 = the pack is complete and is this program; 1 = it is not, and every reason is printed.
# Nothing is ever deleted: a file that does not belong into the pack is only named.
param(
    [switch]$Check,
    [string]$Zip = '',
    [string]$Dist = ''
)

$ErrorActionPreference = 'Stop'
$app = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$project = Split-Path -Parent $app
if ($Dist -eq '') { $Dist = Join-Path $project 'dist' }
$built = Join-Path $app 'out\App\DoubleDashOnline.exe'
$packed = Join-Path $Dist 'DoubleDashOnline.exe'
$patchDir = Join-Path $Dist 'patch'
$patchSource = Join-Path $project 'gamepatch\out'
$packages = @('Contracts', 'NetL2', 'NetOverlay', 'Rooms', 'Engine', 'Ui', 'App')

$script:problems = 0
function Problem([string]$text) { $script:problems++; Write-Output ('FAIL pack: ' + $text) }
function Fine([string]$text) { Write-Output ('PASS pack: ' + $text) }

function Hash([string]$file) { return (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash }

# "0.1.0 (build 20261231.0818)", the text the app shows in its window (src\App\BuildNumber.cs).
function BuildOf([string]$file) {
    $b = [IO.File]::ReadAllBytes($file)
    $pe = [BitConverter]::ToInt32($b, 0x3C)
    $at = (New-Object DateTime(1970, 1, 1, 0, 0, 0, ([DateTimeKind]::Utc))).AddSeconds([BitConverter]::ToUInt32($b, $pe + 8))
    $version = '?'
    $m = [regex]::Match([IO.File]::ReadAllText((Join-Path $app 'src\Contracts\Proto.cs')), 'AppVersion\s*=\s*"([^"]+)"')
    if ($m.Success) { $version = $m.Groups[1].Value }
    return $version + ' (build ' + $at.ToString('yyyyMMdd.HHmm', [Globalization.CultureInfo]::InvariantCulture) + ')'
}

# 1. The exe in out\App is made of the sources as they are now.
if (-not (Test-Path -LiteralPath $built)) {
    Problem 'out\App\DoubleDashOnline.exe is missing. Build it first: build.ps1 -Package App'
    Write-Output ('RESULT pack: ' + $script:problems + ' problem(s)')
    exit 1
}
$sources = @()
foreach ($p in $packages) {
    $dir = Join-Path $app ('src\' + $p)
    $sources += @(Get-ChildItem -LiteralPath $dir -Recurse -Filter *.cs -File | Where-Object { $_.FullName.Substring($dir.Length) -notmatch '\\(obj|bin|SelfTest|Integration)\\' })
}
$builtAt = (Get-Item -LiteralPath $built).LastWriteTimeUtc
$newer = @($sources | Where-Object { $_.LastWriteTimeUtc -gt $builtAt })
$list = $built + '.rsp'
$changed = 0
if (Test-Path -LiteralPath $list) {
    $then = @{}
    foreach ($line in [IO.File]::ReadAllLines($list)) { if ($line -match '^"(.+\.cs)"$') { $then[$Matches[1].ToLowerInvariant()] = 1 } }
    $now = @{}
    foreach ($s in $sources) { $now[$s.FullName.ToLowerInvariant()] = 1 }
    foreach ($k in $now.Keys) { if (-not $then.ContainsKey($k)) { $changed++ } }
    foreach ($k in $then.Keys) { if (-not $now.ContainsKey($k)) { $changed++ } }
}
$fresh = ($newer.Count -eq 0) -and ($changed -eq 0)
if ($fresh) { Fine ('out\App holds ' + (BuildOf $built) + ', built from the sources as they are now (' + $sources.Count + ' files)') }
else {
    $example = ''
    if ($newer.Count -gt 0) { $example = ', for example ' + $newer[0].FullName.Substring($app.Length + 1) }
    Problem ('the exe in out\App is older than its sources: ' + $newer.Count + ' changed' + $example + '; ' + $changed + ' added or removed. Build again: build.ps1 -Package App')
}

# 2. Copy. (Never an exe that is known to be old.)
if (-not $Check -and $fresh) {
    if (-not (Test-Path -LiteralPath $patchDir)) { New-Item -ItemType Directory -Force -Path $patchDir | Out-Null }
    try { Copy-Item -LiteralPath $built -Destination $packed -Force }
    catch { Problem ('dist\DoubleDashOnline.exe could not be replaced (is it running from there?): ' + $_.Exception.Message) }
    $have = @(Get-ChildItem -LiteralPath $patchDir -Filter 'onlinerace-*.mkddpatch' -File)
    if ($have.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $patchSource $have[0].Name))) {
        Copy-Item -LiteralPath (Join-Path $patchSource $have[0].Name) -Destination $have[0].FullName -Force
    }
}

# 3. dist\ is complete, holds this very program, and nothing else.
if (-not (Test-Path -LiteralPath $packed)) { Problem 'dist\DoubleDashOnline.exe is missing' }
elseif ((Hash $packed) -ne (Hash $built)) { Problem ('dist\DoubleDashOnline.exe is another program: ' + (BuildOf $packed) + ', but ' + (BuildOf $built) + ' was built last. Run pack.ps1') }
else { Fine 'dist\DoubleDashOnline.exe is the program in out\App, byte for byte' }

if (-not (Test-Path -LiteralPath (Join-Path $Dist 'README.txt'))) { Problem 'dist\README.txt is missing' }

$patches = @()
if (Test-Path -LiteralPath $patchDir) { $patches = @(Get-ChildItem -LiteralPath $patchDir -Filter 'onlinerace-*.mkddpatch' -File) }
if ($patches.Count -ne 1) { Problem ('dist\patch must hold exactly one onlinerace-*.mkddpatch, it holds ' + $patches.Count) }
else {
    $original = Join-Path $patchSource $patches[0].Name
    if (-not (Test-Path -LiteralPath $original)) { Problem ('gamepatch\out has no ' + $patches[0].Name + ' to compare the one in dist\patch with') }
    elseif ((Hash $original) -ne (Hash $patches[0].FullName)) { Problem ('dist\patch\' + $patches[0].Name + ' differs from the one in gamepatch\out') }
    else { Fine ('dist\patch\' + $patches[0].Name + ' is the one in gamepatch\out') }
}

$base = (Get-Item -LiteralPath $Dist).FullName.TrimEnd('\')
$strange = @()
$told = @()
foreach ($f in @(Get-ChildItem -LiteralPath $Dist -Recurse -File -Force)) {
    $rel = $f.FullName.Substring($base.Length + 1)
    if ($rel -notmatch '^(DoubleDashOnline\.exe|README\.txt|patch\\onlinerace-[0-9.]+\.mkddpatch)$') { $strange += $rel }
    # Whoever built the pack stays out of it.
    $bytes = [IO.File]::ReadAllBytes($f.FullName)
    if ($env:USERNAME -and $env:USERNAME.Length -ge 4) {
        $latin = [Text.Encoding]::GetEncoding(28591).GetString($bytes)
        $wide = $env:USERNAME -replace '(.)', "`$1`0"
        if ($latin.IndexOf($env:USERNAME, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $latin.IndexOf($wide, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $told += $rel }
    }
}
if ($strange.Count -gt 0) { Problem ('these files do not belong into the pack: ' + ($strange -join ', ')) }
else { Fine 'no file in dist\ that does not belong there' }
if ($told.Count -gt 0) { Problem ('the Windows user name of this PC is written in: ' + ($told -join ', ')) }
else { Fine 'the Windows user name of this PC is in none of the files' }

# 4. The zip for friends, if one was asked for.
if ($Zip -ne '') {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (-not $Check -and $script:problems -eq 0) {
        $new = $Zip + '.new'
        if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new -Force -Confirm:$false }
        # (CreateFromDirectory writes backslashes into the names here, which not every unpacker understands.)
        $out = [IO.Compression.ZipFile]::Open($new, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($f in @(Get-ChildItem -LiteralPath $Dist -Recurse -File -Force | Sort-Object FullName)) {
                $name = $f.FullName.Substring($base.Length + 1).Replace('\', '/')
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($out, $f.FullName, $name, [IO.Compression.CompressionLevel]::Optimal)
            }
        }
        finally { $out.Dispose() }
        Move-Item -LiteralPath $new -Destination $Zip -Force
    }
    if (-not (Test-Path -LiteralPath $Zip)) { Problem 'the zip is missing' }
    else {
        $different = @()
        $names = @{}
        $sha = [Security.Cryptography.SHA256]::Create()
        $z = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $Zip).FullName)
        try {
            foreach ($e in $z.Entries) {
                if ($e.FullName.EndsWith('/') -or $e.FullName.EndsWith('\')) { continue }
                $rel = $e.FullName.Replace('/', '\')
                $names[$rel.ToLowerInvariant()] = 1
                $here = Join-Path $base $rel
                $s = $e.Open()
                try { $h = [BitConverter]::ToString($sha.ComputeHash($s)).Replace('-', '') } finally { $s.Dispose() }
                if (-not (Test-Path -LiteralPath $here) -or (Hash $here) -ne $h) { $different += $rel }
            }
        }
        finally { $z.Dispose() }
        foreach ($f in @(Get-ChildItem -LiteralPath $Dist -Recurse -File -Force)) {
            $rel = $f.FullName.Substring($base.Length + 1)
            if (-not $names.ContainsKey($rel.ToLowerInvariant())) { $different += ($rel + ' (missing)') }
        }
        if ($different.Count -gt 0) { Problem ('the zip does not hold what is in dist\: ' + ($different -join ', ')) }
        else { Fine 'the zip holds exactly what is in dist\' }
    }
}

if ($script:problems -gt 0) {
    Write-Output ('RESULT pack: ' + $script:problems + ' problem(s). Do not hand this pack out.')
    exit 1
}
Write-Output ('RESULT pack: fine. The window shows "Version ' + (BuildOf $packed) + '".')
exit 0
