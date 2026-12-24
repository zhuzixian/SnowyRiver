$ErrorActionPreference = 'Stop'
if ($env:GITHUB_REPOSITORY -cne 'zhuzixian/SnowyRiver' -or
    $env:GITHUB_REF -cnotmatch '^refs/tags/v0\.0\.0-recovery-e2e\.[0-9]+\.fifth409$' -or
    $env:GITHUB_RUN_ATTEMPT -cne '10' -or $env:GITHUB_RUN_ID -notmatch '^[1-9][0-9]*$') {
    throw 'Backup fault injection requires the tenth attempt of an isolated release tag.'
}

$testReleaseActions = [regex]::Escape("$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions")
$testBackupQuery = "^$testReleaseActions/runs/(?<backup>[1-9][0-9]*)/artifacts\?name=nuget-release-backup-$env:GITHUB_RUN_ID$"
$testBackupObservation = [pscustomobject]@{ Hidden = 0 }

function Invoke-RestMethod {
    param([Parameter(Mandatory)][string] $Uri, [hashtable] $Headers, [int] $TimeoutSec)

    $result = Microsoft.PowerShell.Utility\Invoke-RestMethod @PSBoundParameters
    if ($Uri -cmatch $testBackupQuery) {
        $backupRun = $Matches.backup
        $archives = @($result.artifacts | Where-Object {
            $_.name -ceq "nuget-release-backup-$env:GITHUB_RUN_ID" -and !$_.expired
        })
        if ($archives.Count -ne 1 -or "$($archives[0].workflow_run.id)" -cne $backupRun) {
            throw 'Expected exactly one available independent backup before simulating its absence.'
        }
        $testBackupObservation.Hidden++
        Write-Host "Fixture temporarily hid backup artifact $($archives[0].id) from recovery in run $backupRun."
        return [pscustomobject]@{ total_count = 0; artifacts = @() }
    }

    $result
}

try {
    & (Join-Path $PSScriptRoot '../scripts/Ensure-NuGetReleaseBackup.ps1') -Recover
} finally {
    if ($testBackupObservation.Hidden -ne 1) {
        throw 'The backup fault did not hide exactly one independent backup.'
    }
}
