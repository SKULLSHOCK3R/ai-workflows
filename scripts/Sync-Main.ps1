# Sync-Main.ps1: bring a Git worktree's branch and main together (Tool Conventions.md, "Worktrees").
# Run from inside the worktree after committing there. Step 1 merges main into the worktree's branch; step 2
# fast-forwards main in the main checkout to that branch. It never rebases, resets, forces or pushes. It stops on a
# conflict, on uncommitted tracked changes in either place, and when the main checkout is not on the main branch.
# Needs git on PATH. Windows PowerShell 5.1, ASCII only.
# Exit codes: 0 ok | 2 wrong place | 3 uncommitted changes | 4 merge stopped | 5 fast-forward failed.
param(
    [string]$Worktree = (Get-Location).Path,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._/-]{0,80}$')][string]$MainBranch = 'main'
)

function Invoke-Git([string[]]$a) {
    $out = & git @a 2>&1
    return @{ code = $LASTEXITCODE; text = ($out | Out-String).Trim() }
}
function Stop-With([int]$code, [string]$message) { [Console]::Out.WriteLine('Sync-Main: ' + $message); exit $code }

$br = Invoke-Git @('-C', $Worktree, 'rev-parse', '--abbrev-ref', 'HEAD')
if ($br.code -ne 0 -or -not $br.text -or $br.text -eq 'HEAD' -or $br.text -eq $MainBranch) {
    Stop-With 2 "run this from a worktree on its own branch (found: $($br.text))."
}
# The first entry of the worktree list is always the main checkout.
$list = Invoke-Git @('-C', $Worktree, 'worktree', 'list', '--porcelain')
$m = [regex]::Match($list.text, '^worktree (?<p>[^\r\n]+)')
if ($list.code -ne 0 -or -not $m.Success) { Stop-With 2 'cannot find the main checkout.' }
$main = $m.Groups['p'].Value.Trim()
$onMain = Invoke-Git @('-C', $main, 'rev-parse', '--abbrev-ref', 'HEAD')
if ($onMain.text -ne $MainBranch) { Stop-With 2 "the main checkout is on $($onMain.text), not $MainBranch." }

foreach ($dir in @($Worktree, $main)) {
    $dirty = Invoke-Git @('-C', $dir, 'status', '--porcelain', '--untracked-files=no')
    if ($dirty.code -ne 0 -or $dirty.text) { Stop-With 3 "commit or set aside tracked changes first in $dir" }
}
$merge = Invoke-Git @('-C', $Worktree, 'merge', '--no-edit', $MainBranch)
if ($merge.code -ne 0) { Stop-With 4 ("merging $MainBranch into $($br.text) stopped:`r`n" + $merge.text) }
$ff = Invoke-Git @('-C', $main, 'merge', '--ff-only', $br.text)
if ($ff.code -ne 0) { Stop-With 5 ("fast-forward of $MainBranch failed:`r`n" + $ff.text) }
$head = Invoke-Git @('-C', $main, 'log', '--oneline', '-1', $MainBranch)
Stop-With 0 "$MainBranch is at $($head.text)"
