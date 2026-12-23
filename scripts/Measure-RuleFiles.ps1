param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot)
)

# Read-only first step of a rule-file maintenance pass (Tool Conventions.md, "Rule-file upkeep").
# Takes the byte budgets from the $sizeBudgets table in Show-StartupContext.ps1 (the single source), measures each file
# (bytes and SHA-256), compares with outputs\lesson-maintenance\last-pass.json and applies the trigger rule
# (grown by more than 3 KB, or over budget and grown), so a pass reads the rule files only when something triggered. Prints one JSON object. Writes nothing.
# At the end of a pass, write last-pass.json yourself: {"files": {"lessons.md": {"bytes": 6383}, ...}}.
# If a scheduled task runs this, give it one fixed command and one exact allow rule. ASCII only.

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch {}

function Out-Json($obj) {
    Add-Type -AssemblyName System.Web.Extensions
    $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
    [Console]::Out.WriteLine($ser.Serialize($obj))
}

try {
    $enc = New-Object System.Text.UTF8Encoding($false)
    $startup = [IO.File]::ReadAllText((Join-Path $Root 'scripts\Show-StartupContext.ps1'), $enc)
    $m = [regex]::Match($startup, '\$sizeBudgets\s*=\s*\[ordered\]@\{(?<body>[^}]{1,4000})\}')
    if (-not $m.Success) { throw 'sizeBudgets table not found' }
    $budgets = [ordered]@{}
    foreach ($line in ($m.Groups['body'].Value -split "\r?\n")) {
        $b = [regex]::Match($line, "^\s*'(?<name>[^']{1,100})'\s*=\s*(?<n>\d{1,7})\s*$")
        if ($b.Success) { $budgets[$b.Groups['name'].Value] = [int]$b.Groups['n'].Value }
    }
    if ($budgets.Count -eq 0) { throw 'sizeBudgets table is empty' }

    $last = $null
    $lastPath = Join-Path $Root 'outputs\lesson-maintenance\last-pass.json'
    if (Test-Path -LiteralPath $lastPath -PathType Leaf) {
        Add-Type -AssemblyName System.Web.Extensions
        $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $last = $ser.DeserializeObject([IO.File]::ReadAllText($lastPath, $enc))
    }

    $files = @()
    $any = $false
    $sha = [Security.Cryptography.SHA256]::Create()
    foreach ($name in $budgets.Keys) {
        $path = Join-Path $Root $name
        $entry = [ordered]@{ file = $name; budget = $budgets[$name]; bytes = $null; sha256 = $null; recordedBytes = $null; triggered = $false; reason = '' }
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            $entry.triggered = $true; $entry.reason = 'missing'; $any = $true; $files += $entry; continue
        }
        $bytes = [IO.File]::ReadAllBytes($path)
        $entry.bytes = $bytes.Length
        $entry.sha256 = -join ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') })
        $rec = $null
        if ($last -and $last.ContainsKey('files') -and $last['files'].ContainsKey($name)) { $rec = $last['files'][$name] }
        if ($null -eq $rec) {
            $entry.triggered = $true; $entry.reason = 'no record in last-pass.json'
        } else {
            $entry.recordedBytes = [int]$rec['bytes']
            if ($entry.bytes - $entry.recordedBytes -gt 3072) {
                $entry.triggered = $true; $entry.reason = 'grew more than 3 KB'
            } elseif ($entry.bytes -gt $entry.budget -and $entry.bytes -gt $entry.recordedBytes) {
                $entry.triggered = $true; $entry.reason = 'over budget and grown'
            }
        }
        if ($entry.triggered) { $any = $true }
        $files += $entry
    }
    Out-Json ([ordered]@{ ok = $true; triggered = $any; lastPassFound = ($null -ne $last); files = $files })
} catch {
    Out-Json ([ordered]@{ ok = $false; error = $_.Exception.Message })
}
exit 0
