<#
.SYNOPSIS
    Benchmarks the working tree against a base commit and prints a time and allocation comparison.

.DESCRIPTION
    Checks out -Base into a temporary git worktree, runs the BenchmarkDotNet suite with the same filter and job on the
    base and on the current working tree (including uncommitted changes), and compares the JSON reports. Benchmarks that
    exist only on one side are listed as new or removed. The exit code is 1 when any benchmark regresses beyond the
    thresholds, so the script can gate a PR.

.EXAMPLE
    ./eng/perf.ps1                                   # everything, against origin/main
    ./eng/perf.ps1 -Filter '*Lookup*','*Build*'      # a subset
    ./eng/perf.ps1 -Job Default -Filter '*Rooted*'   # full-precision run of the affected benchmarks
#>
[CmdletBinding()]
param(
    # Commit, branch or tag to compare against.
    [string] $Base = 'origin/main',

    # BenchmarkDotNet --filter patterns.
    [string[]] $Filter = @('*'),

    # BenchmarkDotNet job: Dry, Short, Medium, Long or Default.
    [string] $Job = 'Short',

    # A benchmark regresses when its mean time grows by more than this percentage...
    [double] $TimeThresholdPercent = 5,

    # ...and by more than this many nanoseconds (filters noise on very fast benchmarks).
    [double] $TimeThresholdNs = 1,

    # Any growth in allocated bytes per operation beyond this is a regression.
    [double] $AllocThresholdBytes = 0
)

$ErrorActionPreference = 'Stop'
$repo = (git rev-parse --show-toplevel).Trim()
$baseSha = (git -C $repo rev-parse $Base).Trim()
$work = Join-Path ([IO.Path]::GetTempPath()) "internedpaths-perf-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
New-Item -ItemType Directory -Path $work | Out-Null

function Invoke-Suite([string] $root, [string] $name) {
    $artifacts = Join-Path $work $name
    Write-Host "==> Benchmarking $name ($root)" -ForegroundColor Cyan
    $benchArgs = @('run', '-c', 'Release', '--project', (Join-Path $root 'bench/InternedPaths.Benchmarks'), '--',
        '--filter') + $Filter + @('--job', $Job, '--exporters', 'json', '--artifacts', $artifacts)
    # BenchmarkDotNet locates the project to build from the current directory, so run from inside each tree.
    Push-Location $root
    try {
        $log = Join-Path $work "$name.log"
        & dotnet @benchArgs *> $log
        if ($LASTEXITCODE -ne 0) {
            Get-Content $log -Tail 40 | Write-Host
            throw "Benchmarks failed for $name; see $log."
        }
    }
    finally {
        Pop-Location
    }

    $results = @{}
    foreach ($file in Get-ChildItem -Path $artifacts -Recurse -Filter '*-report-full-compressed.json') {
        foreach ($b in (Get-Content $file.FullName -Raw | ConvertFrom-Json).Benchmarks) {
            if ($null -ne $b.Statistics) {
                $results[$b.FullName] = [pscustomobject]@{
                    Mean = [double] $b.Statistics.Mean
                    Allocated = if ($null -ne $b.Memory) { [double] $b.Memory.BytesAllocatedPerOperation } else { 0 }
                }
            }
        }
    }

    return $results
}

try {
    git -C $repo worktree add --detach (Join-Path $work 'base-src') $baseSha | Out-Null
    $baseResults = Invoke-Suite (Join-Path $work 'base-src') 'base'
    $headResults = Invoke-Suite $repo 'head'

    $rows = foreach ($name in (@($baseResults.Keys) + @($headResults.Keys) | Sort-Object -Unique)) {
        $b = $baseResults[$name]
        $h = $headResults[$name]
        $status = if ($null -eq $b) { 'new' } elseif ($null -eq $h) { 'removed' } else { 'ok' }
        $timeDelta = $null
        if ($status -eq 'ok') {
            $timeDelta = ($h.Mean - $b.Mean) / $b.Mean * 100
            $allocDelta = $h.Allocated - $b.Allocated
            $slower = $timeDelta -gt $TimeThresholdPercent -and ($h.Mean - $b.Mean) -gt $TimeThresholdNs
            if ($slower -or $allocDelta -gt $AllocThresholdBytes) { $status = 'REGRESSED' }
            elseif ($timeDelta -lt -$TimeThresholdPercent -or $allocDelta -lt 0) { $status = 'improved' }
        }

        [pscustomobject]@{
            Status = $status
            Benchmark = $name -replace '^InternedPaths\.Benchmarks\.', ''
            'Base ns' = if ($b) { '{0:N1}' -f $b.Mean } else { '' }
            'Head ns' = if ($h) { '{0:N1}' -f $h.Mean } else { '' }
            'Time %' = if ($null -ne $timeDelta) { '{0:+0.0;-0.0;0.0}' -f $timeDelta } else { '' }
            'Base B' = if ($b) { $b.Allocated } else { '' }
            'Head B' = if ($h) { $h.Allocated } else { '' }
        }
    }

    Write-Host ''
    Write-Host "Base $Base ($($baseSha.Substring(0, 9))) vs working tree, job $Job" -ForegroundColor Cyan
    $rows | Format-Table -AutoSize | Out-String -Width 400 | Write-Host

    # Markdown for the PR description.
    $markdown = Join-Path $work 'comparison.md'
    $lines = @("Base ``$Base`` ($($baseSha.Substring(0, 9))) vs head, BenchmarkDotNet job ``$Job``.", '',
        '| Status | Benchmark | Base ns | Head ns | Time % | Base B | Head B |', '|---|---|--:|--:|--:|--:|--:|')
    $lines += $rows | ForEach-Object { "| $($_.Status) | $($_.Benchmark) | $($_.'Base ns') | $($_.'Head ns') | $($_.'Time %') | $($_.'Base B') | $($_.'Head B') |" }
    Set-Content -Path $markdown -Value $lines
    Write-Host "Markdown table for the PR: $markdown"

    $regressions = @($rows | Where-Object Status -eq 'REGRESSED')
    if ($regressions.Count -gt 0) {
        Write-Host "$($regressions.Count) benchmark(s) regressed." -ForegroundColor Red
        exit 1
    }

    Write-Host 'No regressions.' -ForegroundColor Green
}
finally {
    git -C $repo worktree remove --force (Join-Path $work 'base-src') 2>$null | Out-Null
}
