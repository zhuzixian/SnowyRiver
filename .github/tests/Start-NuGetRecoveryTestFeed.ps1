$ErrorActionPreference = 'Stop'
if ($env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
    $env:GITHUB_REF -cnotmatch '^refs/tags/v0\.0\.0-recovery-e2e\.manual\.[1-9][0-9]*\.[1-9][0-9]*$' -or
    $env:GITHUB_RUN_ATTEMPT -cnotin @('1', '3')) {
    throw 'The temporary feed requires a reserved recovery test run.'
}
$server = (Resolve-Path '.github/tests/nuget_recovery_feed.py').Path
$state = Join-Path $env:RUNNER_TEMP 'nuget-feed-state'
$ready = Join-Path $env:RUNNER_TEMP 'nuget-feed-url.txt'
$process = Start-Process -FilePath (python -c 'import sys; print(sys.executable)') -ArgumentList @(
    '-B', ('"{0}"' -f $server), 'serve', ('"{0}"' -f $state), 'nupkgs', $env:GITHUB_RUN_ATTEMPT, ('"{0}"' -f $ready)
) -WindowStyle Hidden -PassThru
for ($check = 0; $check -lt 100 -and !(Test-Path -LiteralPath $ready); $check++) {
    if ($process.HasExited) { throw 'The temporary NuGet feed exited unexpectedly.' }
    Start-Sleep -Milliseconds 100
}
if (!(Test-Path -LiteralPath $ready)) { throw 'The temporary NuGet feed did not start.' }
$url = Get-Content -LiteralPath $ready -Raw
if ($url -cnotmatch '^http://127\.0\.0\.1:[0-9]+/v3/index\.json$') { throw 'Expected a loopback NuGet source.' }
"NUGET_RECOVERY_TEST_SOURCE=$url" >> $env:GITHUB_ENV
