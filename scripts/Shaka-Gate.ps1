# Shaka-Gate.ps1: PreToolUse hook for the Shaka tool gate (Shaka Ethics.md, "Enforced on the Claude Code side";
# Tool Conventions.md, "Tool gate"). Wire it in .claude/settings.json for the gated tools (see settings.example.json).
# Reads the hook JSON from stdin, appends one line "<ISO time>|<event>|<tool_name>|<mode>|<session_id>" to
# <root>\state\shaka-gate.log (git-ignored; rotated to .1 above 1 MB) and answers "deny", or "ask" only when the
# parsed tool_name starts with mcp__computer-use__ (computer control). It fails closed: unreadable or unparsed
# input, or any other tool, gets "deny" (except a Chrome call that passes the blocked-site check
# below, which gets no decision). It never logs tool_input, and reads it only for the Chrome action tools
# (below). On any failure it still prints the decision and exits 0. Windows PowerShell 5.1, ASCII only; output stays
# far under the 10,000-character hook cap.
# The permissions.deny rules in settings.json are the hard gate; this hook is the evidence trail and a second
# layer. Ask is never the only guard: in one workspace on 2026-10-17 ask rules did not prompt in auto mode,
# so everything except computer control is deny.
# Stop switch: while <root>\state\take-control.on exists, computer control and the Chrome action tools are denied
# outright, in every mode.
# Blocked sites: a Chrome action tool (mcp__claude-in-chrome__*) is denied unless scripts\shaka-blocked-sites.txt
# exists and lists at least one host (start from examples\shaka-blocked-sites.example.txt). With a list, a call
# that names a listed host or a subdomain of one is denied, and any other call gets no decision, so the normal
# permission rules apply. It sees only host names written in the call: a click in an open tab names none, and a page
# script can build an address from pieces. Redirects, short links, IP addresses and lookalike or punycode names pass
# it too. It sees a plain navigate only if the matcher in settings.json covers it.

$denyDecision = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Shaka: this tool sends, shares, spends, schedules, deletes or changes settings. It is blocked for every assistant; the user does it themselves."}}'
$askDecision = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"ask","permissionDecisionReason":"Shaka: this tool controls the computer. The user''s yes in chat is needed."}}'
$stopDecision = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Shaka: the user has taken control (state/take-control.on). No assistant may control the computer or the browser until they remove that file."}}'
$siteDecision = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Shaka: this browser action names a blocked site, or no blocked-site list has been set up (scripts/shaka-blocked-sites.txt). The user does it themselves."}}'
$decision = $denyDecision
$toolInput = $null
# The project root is the folder above scripts/.
$root = $null
if ($PSScriptRoot) { $root = Split-Path -Parent $PSScriptRoot }

function Clean([object]$v, [int]$max) {
    if ($null -eq $v) { return '' }
    $s = [string]$v
    $s = $s.Replace("`r", ' ').Replace("`n", ' ').Replace('|', '/')
    if ($s.Length -gt $max) { $s = $s.Substring(0, $max) }
    return $s
}

try {
    $hookEvent = 'PreToolUse'; $tool = ''; $mode = ''; $session = ''
    try {
        $raw = [Console]::In.ReadToEnd()
        if ($raw -and $raw.Length -lt 50000000) {
            Add-Type -AssemblyName System.Web.Extensions -ErrorAction Stop
            $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
            $ser.MaxJsonLength = [int]::MaxValue
            $obj = $ser.DeserializeObject($raw)
            if ($obj -is [System.Collections.IDictionary]) {
                if ($obj.ContainsKey('hook_event_name')) { $hookEvent = Clean $obj['hook_event_name'] 40 }
                if ($obj.ContainsKey('tool_name')) { $tool = Clean $obj['tool_name'] 200 }
                if ($obj.ContainsKey('permission_mode')) { $mode = Clean $obj['permission_mode'] 40 }
                if ($obj.ContainsKey('session_id')) { $session = Clean $obj['session_id'] 80 }
                if ($obj.ContainsKey('tool_input')) { $toolInput = $ser.Serialize($obj['tool_input']) }
            }
        }
    } catch {
        if (-not $tool) { $tool = 'unparsed' }
    }

    # Unknown root or an unreadable path counts as stopped.
    $stopped = $true
    try { if ($root) { $stopped = Test-Path -LiteralPath (Join-Path $root 'state\take-control.on') -ErrorAction Stop } } catch {}

    if ($tool -and $tool.StartsWith('mcp__computer-use__', [StringComparison]::Ordinal)) {
        if ($stopped) { $decision = $stopDecision } else { $decision = $askDecision }
    } elseif ($stopped -and $tool -and $tool.StartsWith('mcp__claude-in-chrome__', [StringComparison]::Ordinal)) {
        $decision = $stopDecision
    } elseif ($tool -and $tool.StartsWith('mcp__claude-in-chrome__', [StringComparison]::Ordinal)) {
        $decision = $siteDecision
        try {
            $sites = @([IO.File]::ReadAllLines((Join-Path $root 'scripts\shaka-blocked-sites.txt')) |
                ForEach-Object { (($_.Trim().ToLowerInvariant() -replace '^[a-z][a-z0-9+.-]*://', '') -replace '^\*\.', '' -replace '[\s/:?#].*$', '').Trim('.') } | Where-Object { $_ })
            if ($sites.Count -gt 0 -and $null -ne $toolInput -and $toolInput.Length -le 2000000) {
                # Undo URL escapes, then read the call twice: once with each backslash escape as a space, once with only
                # the backslashes as spaces, so no host stays glued to the tail of an escape. Then test every host-like
                # word. The match has a time limit; a timeout denies.
                $text = $toolInput.ToLowerInvariant()
                for ($i = 0; $i -lt 4; $i++) { $text = $text.Replace('%25', '%') }
                # Decode every escaped character a host name can hold (%62, \u0062 and \x62 are all "b").
                foreach ($c in 45..122) {
                    $ch = ([string][char]$c).ToLowerInvariant()
                    if ($ch -notmatch '^[a-z0-9.-]$') { continue }
                    $hex = $c.ToString('x2')
                    $text = $text.Replace("%$hex", $ch).Replace("\\u00$hex", $ch).Replace("\u00$hex", $ch).Replace("\\x$hex", $ch)
                }
                $text = [regex]::Replace($text, '%[0-9a-f]{2}', ' ')
                $text = [regex]::Replace($text, '\\+u[0-9a-f]{4}|\\+.', ' ') + ' ' + $text.Replace('\', ' ')
                $hit = $false
                $hostWord = New-Object System.Text.RegularExpressions.Regex('(?<![a-z0-9-])[a-z0-9-]+(?:\.[a-z0-9-]+)+', [System.Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(4))
                foreach ($m in $hostWord.Matches($text)) {
                    foreach ($s in $sites) {
                        if ($m.Value -eq $s -or $m.Value.EndsWith('.' + $s, [StringComparison]::Ordinal)) { $hit = $true; break }
                    }
                    if ($hit) { break }
                }
                if ($hit) { $mode = "$mode/blocked-site" } else { $decision = $null }
            }
        } catch { $decision = $siteDecision }
    }

    try {
        # If the project root cannot be found, skip logging; the decision still stands.
        if ($root) {
            $dir = Join-Path $root 'state'
            if (-not (Test-Path -LiteralPath $dir -PathType Container)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            $log = Join-Path $dir 'shaka-gate.log'
            if (Test-Path -LiteralPath $log -PathType Leaf) {
                $len = (Get-Item -LiteralPath $log).Length
                if ($len -gt 1048576) {
                    $old = "$log.1"
                    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue }
                    Move-Item -LiteralPath $log -Destination $old -Force -ErrorAction SilentlyContinue
                }
            }
            $stamp = (Get-Date).ToString('yyyy-MM-ddTHH:mm:sszzz', [Globalization.CultureInfo]::InvariantCulture)
            $line = "$stamp|$hookEvent|$tool|$mode|$session`n"
            [IO.File]::AppendAllText($log, $line, (New-Object System.Text.UTF8Encoding($false)))
        }
    } catch {}
} catch {}

if ($null -ne $decision) { [Console]::Out.WriteLine($decision) }
exit 0
