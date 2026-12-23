# Build-Release.ps1 - build one CoDTriggers download per game: the program, that game's one profile, its own
# README and the licence, as a folder and a zip (forward-slash entry names, round-trip verified).
# PowerShell 5.1. Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -Command "& .\Build-Release.ps1 -OutDir <folder> [-Game aw,bo1] [-Version 1.1.0]"
# (with -File, a -Game list arrives as one string and fails)
# With no -Game, every profile that has a notes\<id>.txt is built.
# Each package's profile is the source profile without its "status" and "notes" fields (development notes stay in
# the repository); every other field is copied unchanged. The README is README-template.txt with the game's notes
# file put in at {GAME_NOTES} and {GAME_NAME}, {GAME_ID}, {VERSION}, {READS}, {NEVER} filled in.
param([Parameter(Mandatory = $true)][string]$OutDir, [string[]]$Game = @(), [string]$Version = '1.1.0')
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path      # .NET calls below ignore PowerShell's current folder
$rel = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $rel
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$utf8 = New-Object Text.UTF8Encoding($false)

# compile once into the output folder, then run the full self-test against every profile in the repository
$built = Join-Path $OutDir 'CoDTriggers.exe'
& $csc /nologo /optimize /platform:x64 /reference:System.Web.Extensions.dll "/out:$built" "$root\CoDTriggers.cs"
if ($LASTEXITCODE -ne 0) { throw "compile failed ($LASTEXITCODE)" }
$selfDir = Join-Path $OutDir '_selftest'
New-Item -ItemType Directory -Force -Path "$selfDir\profiles" | Out-Null
Copy-Item -LiteralPath $built -Destination $selfDir
Copy-Item -Path "$root\profiles\*.json" -Destination "$selfDir\profiles"
& "$selfDir\CoDTriggers.exe" --selftest | Select-Object -Last 1
if ($LASTEXITCODE -ne 0) { throw "self-test failed" }
Remove-Item -LiteralPath $selfDir -Recurse -Force

Add-Type -AssemblyName System.Web.Extensions
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$json = New-Object Web.Script.Serialization.JavaScriptSerializer
$template = [IO.File]::ReadAllText("$rel\README-template.txt", $utf8)
if ($Game.Count -eq 0) { $Game = Get-ChildItem -LiteralPath "$rel\notes" -Filter '*.txt' | ForEach-Object { $_.BaseName } | Sort-Object }

foreach ($id in $Game) {
    $profPath = "$root\profiles\$id.json"
    $notesPath = "$rel\notes\$id.txt"
    if (-not (Test-Path -LiteralPath $profPath)) { throw "no profile: $profPath" }
    if (-not (Test-Path -LiteralPath $notesPath)) { throw "no notes: $notesPath" }
    $p = $json.DeserializeObject([IO.File]::ReadAllText($profPath, $utf8))
    if (-not $p['enabled']) { throw "$id is not enabled" }
    $name = "CoDTriggers-$id-$Version"
    $stage = Join-Path $OutDir $name
    if (Test-Path -LiteralPath $stage) { throw "already exists: $stage (choose a new version or folder)" }
    New-Item -ItemType Directory -Force -Path "$stage\profiles" | Out-Null

    # the profile without development notes; keys keep their order
    $clean = New-Object 'System.Collections.Generic.Dictionary[string,object]'
    foreach ($k in $p.Keys) { if ($k -ne 'status' -and $k -ne 'notes') { $clean[$k] = $p[$k] } }
    # the bridge's "about" text is development history (dates, retired layouts); the README describes the bridge
    if ($clean.ContainsKey('controller_bridge')) { $b = $clean['controller_bridge']; if ($b.ContainsKey('about')) { [void]$b.Remove('about') } }
    $out = $json.Serialize($clean)
    [IO.File]::WriteAllText("$stage\profiles\$id.json", $out, $utf8)

    $readme = $template.Replace('{GAME_NOTES}', [IO.File]::ReadAllText($notesPath, $utf8).TrimEnd())
    $readme = $readme.Replace('{GAME_NAME}', [string]$p['name']).Replace('{GAME_ID}', $id).Replace('{VERSION}', $Version)
    $readme = $readme.Replace('{READS}', ((@($p['allowed_exes']) | ForEach-Object { "$_" }) -join ', '))
    $never = @($p['blocked_exes']) | ForEach-Object { "$_" }
    $neverText = if ($never.Count) { $never -join ', ' }
        elseif ($p['needs_mode_check']) { '(none listed: one program runs every mode; the campaign check refuses the rest)' }
        else { '(none: the game has no multiplayer program)' }
    $readme = $readme.Replace('{NEVER}', $neverText)
    if ($readme -match '\{[A-Z_]+\}') { throw "$id README has an unfilled placeholder: $($Matches[0])" }
    [IO.File]::WriteAllText("$stage\README.txt", ($readme -replace "(?<!`r)`n", "`r`n"), $utf8)
    Copy-Item -LiteralPath $built -Destination "$stage\CoDTriggers.exe"
    Copy-Item -LiteralPath "$root\CoDTriggers.cs" -Destination "$stage\CoDTriggers.cs"
    Copy-Item -LiteralPath "$rel\LICENSE" -Destination "$stage\LICENSE"

    # the package must load on its own: exactly this one profile, recognised and ready
    $list = & "$stage\CoDTriggers.exe" --list 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $list -notmatch "(?m)^$id\s.*ready") { throw "$id package does not list itself as ready:`n$list" }
    $others = ([regex]::Matches($list, '(?m)^[a-z0-9]+\s{2,}')).Count
    if ($others -ne 1) { throw "$id package lists $others profiles" }

    $zip = Join-Path $OutDir "$name.zip"
    $fs = [IO.File]::Open($zip, [IO.FileMode]::CreateNew)
    $za = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in Get-ChildItem -LiteralPath $stage -File -Recurse) {
            $relPath = $f.FullName.Substring($stage.Length + 1).Replace('\', '/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $f.FullName, "$name/$relPath") | Out-Null
        }
    } finally { $za.Dispose(); $fs.Dispose() }
    $za = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($e in $za.Entries) {
            if ($e.FullName -match '\\') { throw "backslash in entry name: $($e.FullName)" }
            $ms = New-Object IO.MemoryStream; $s = $e.Open(); $s.CopyTo($ms); $s.Dispose()
            $disk = [IO.File]::ReadAllBytes((Join-Path $stage ($e.FullName.Substring($name.Length + 1).Replace('/', '\'))))
            $sha = [Security.Cryptography.SHA256]::Create()
            if ([BitConverter]::ToString($sha.ComputeHash($ms.ToArray())) -ne [BitConverter]::ToString($sha.ComputeHash($disk))) { throw "zip entry differs: $($e.FullName)" }
        }
    } finally { $za.Dispose() }
    "{0,-36} ok  SHA-256 {1}" -f "$name.zip", (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
}
Remove-Item -LiteralPath $built
