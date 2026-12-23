# Script-Write-Guard.ps1: PreToolUse hook for Bash (Tool Conventions.md, "Writing scripts").
# Blocks the forms that have mangled scripts before: a heredoc that feeds Python (python - <<EOF) or writes a script
# file (cat > x.py <<EOF), and a multi-line python -c program. It answers "deny" with a reason that says to use the
# Write tool instead; single-line python -c checks and heredocs for plain text (commit messages, Markdown) still run.
# This is a style guard, not a Shaka gate: it fails open (allows) on unreadable input. It reads tool_input.command but
# never logs or prints it. PowerShell 5.1, ASCII only.

$deny = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Script-Write-Guard: write Python and other script files with the Write tool, then run them; never a heredoc into python, a heredoc that writes a script file, or a multi-line python -c (Tool Conventions, Writing scripts)."}}'

try {
    $raw = [Console]::In.ReadToEnd()
    if (-not $raw -or $raw.Length -gt 5000000) { exit 0 }
    Add-Type -AssemblyName System.Web.Extensions -ErrorAction Stop
    $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
    $ser.MaxJsonLength = [int]::MaxValue
    $obj = $ser.DeserializeObject($raw)
    if (-not ($obj -is [System.Collections.IDictionary]) -or -not $obj.ContainsKey('tool_input')) { exit 0 }
    $ti = $obj['tool_input']
    if (-not ($ti -is [System.Collections.IDictionary]) -or -not $ti.ContainsKey('command')) { exit 0 }
    $cmd = [string]$ti['command']
    if ($cmd.Length -gt 200000) { $cmd = $cmd.Substring(0, 200000) }

    $opts = [Text.RegularExpressions.RegexOptions]::IgnoreCase
    $timeout = [TimeSpan]::FromSeconds(2)
    $scriptExt = '(py|pyw|ps1|psm1|js|mjs|ts|cmd|bat|sh|vbs)'
    $patterns = @(
        # heredoc fed to a Python interpreter: python - <<EOF, python.exe -B - <<'EOF', py - <<EOF
        '(?<![\w.-])(python[\w.]*|py)(\.exe)?["'']?(\s+-[A-Za-z]+)*\s+-\s*<<',
        # heredoc that writes a script file: cat > x.py <<EOF  or  cat <<EOF > x.py  or tee x.py <<EOF
        ('>\s*["'']?[^\s"'']+\.' + $scriptExt + '["'']?\s*<<'),
        ('<<-?\s*["'']?\w+["'']?\s*>{1,2}\s*["'']?[^\s"'']+\.' + $scriptExt + '\b'),
        ('\btee\s+(-a\s+)?["'']?[^\s"'']+\.' + $scriptExt + '["'']?\s*<<')
    )
    foreach ($p in $patterns) {
        if ([Text.RegularExpressions.Regex]::IsMatch($cmd, $p, $opts, $timeout)) { [Console]::Out.WriteLine($deny); exit 0 }
    }
    # multi-line python -c: the -c argument spans a newline
    $m = [Text.RegularExpressions.Regex]::Match($cmd, '(?<![\w.-])(python[\w.]*|py)(\.exe)?["'']?(\s+-[A-Za-z]+)*\s+-c\s', $opts, $timeout)
    if ($m.Success) {
        $rest = $cmd.Substring($m.Index + $m.Length)
        $q = $rest.TrimStart()[0]
        if ($q -eq '"' -or $q -eq "'") {
            $start = $rest.IndexOf($q)
            $end = $rest.IndexOf($q, $start + 1)
            $arg = if ($end -gt $start) { $rest.Substring($start + 1, $end - $start - 1) } else { $rest.Substring($start + 1) }
            if ($arg.Contains("`n")) { [Console]::Out.WriteLine($deny); exit 0 }
        }
    }
} catch { exit 0 }
exit 0
