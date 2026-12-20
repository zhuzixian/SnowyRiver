param(
    [Parameter(Mandatory, ParameterSetName = 'Backup')] [ValidatePattern('^[1-9][0-9]*$')] [string] $SourceArtifactId,
    [Parameter(Mandatory, ParameterSetName = 'Recover')] [switch] $Recover
)

$ErrorActionPreference = 'Stop'
$api = "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions"
$headers = @{
    Accept = 'application/vnd.github+json'
    Authorization = "Bearer $env:GH_TOKEN"
    'X-GitHub-Api-Version' = '2026-03-10'
}
$workflow = "$api/workflows/backup-nuget-release.yml"
$name = "nuget-release-backup-$env:GITHUB_RUN_ID"
$title = "NuGet backup for release run $env:GITHUB_RUN_ID"
$ref = $env:GITHUB_REF_NAME
$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') { throw 'Unable to identify the checked-out release commit.' }

function Get-BackupRuns {
    (Invoke-RestMethod "$workflow/runs?event=workflow_dispatch&head_sha=$commit&per_page=100" -Headers $headers -TimeoutSec 30).workflow_runs |
        Where-Object { $_.head_branch -ceq $ref -and $_.head_sha -ieq $commit -and $_.display_title -ceq $title -and $_.id -ne $env:GITHUB_RUN_ID }
}

function Get-BackupArtifact($Run) {
    $artifacts = @((Invoke-RestMethod "$api/runs/$($Run.id)/artifacts?name=$name" -Headers $headers -TimeoutSec 30).artifacts |
        Where-Object { $_.name -ceq $name -and !$_.expired })
    if ($artifacts.Count -gt 1) { throw "Backup run $($Run.id) has ambiguous artifacts." }
    if ($artifacts.Count) { $artifacts[0] }
}

$runs = @(Get-BackupRuns)
$artifact = $null
foreach ($candidate in $runs | Where-Object conclusion -CEQ 'success') {
    $artifact = Get-BackupArtifact $candidate
    if ($artifact) { break }
}

if ($Recover) {
    if ($artifact) {
        & (Join-Path $PSScriptRoot 'NuGetReleasePackages.ps1') -Mode Recover -Version $ref.Substring(1) -ArtifactId $artifact.id
        Write-Host "Restored original packages from independent backup $($artifact.id), run $($artifact.workflow_run.id)."
        'recovered=true' >> $env:GITHUB_OUTPUT
        return
    }

    # An earlier attempt can be repacked only if it never recorded an original package set or started publishing.
    for ($attempt = 1; $attempt -lt [int]$env:GITHUB_RUN_ATTEMPT; $attempt++) {
        $jobs = (Invoke-RestMethod "$api/runs/$env:GITHUB_RUN_ID/attempts/$attempt/jobs" -Headers $headers -TimeoutSec 30).jobs
        $record = ($jobs | Where-Object name -CEQ 'verify').steps | Where-Object name -CEQ 'Record the original NuGet package manifest'
        if ($record.conclusion -eq 'success') {
            throw 'The original packages were recorded but their independent NuGet backup is unavailable.'
        }
        foreach ($job in $jobs | Where-Object { $_.name -ceq 'publish' -and $_.conclusion -ne 'skipped' }) {
            $publish = $job.steps | Where-Object name -CEQ 'Verify existing packages and publish missing packages'
            if (!$publish -or $publish.conclusion -ne 'skipped') {
                throw 'The independent NuGet backup is unavailable and publishing may already have started.'
            }
        }
    }
    return
}

if (!$artifact) {
    $knownRuns = @($runs.id)
    $pending = @($runs | Where-Object status -CNE 'completed' | Select-Object -First 1)
    $childId = if ($pending.Count) { $pending[0].id }
    if (!$childId) {
        $body = @{
            ref = $ref
            inputs = @{ release_run_id = $env:GITHUB_RUN_ID; source_artifact_id = $SourceArtifactId }
        } | ConvertTo-Json -Depth 4 -Compress
        $response = Invoke-WebRequest "$workflow/dispatches" -Method Post -Headers $headers -Body $body `
            -ContentType 'application/json' -TimeoutSec 30
        if ($response.Content) { $childId = ($response.Content | ConvertFrom-Json).workflow_run_id }
        Write-Host "Requested independent backup for release run $env:GITHUB_RUN_ID."
    }

    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(10)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        $child = if ($childId) {
            $response = Invoke-RestMethod "$api/runs/$childId" -Headers $headers -TimeoutSec 30 -SkipHttpErrorCheck -StatusCodeVariable status
            # The dispatch can return a run ID before the run is visible through the API.
            if ($status -eq 200) { $response }
            elseif ($status -ne 404) { throw "Could not read independent backup run $childId (HTTP $status)." }
        } else {
            Get-BackupRuns | Where-Object { $_.id -notin $knownRuns } | Select-Object -First 1
        }
        if ($child) {
            $childId = $child.id
            # GitHub evaluates the dispatch run title after creating the run.
            if ($child.status -eq 'completed') {
                if ($child.path -cne '.github/workflows/backup-nuget-release.yml' -or $child.event -cne 'workflow_dispatch' -or
                    $child.head_branch -cne $ref -or $child.head_sha -ine $commit -or $child.display_title -cne $title) {
                    throw "Run $childId is not the independent NuGet backup for this release."
                }
                if ($child.conclusion -ne 'success') { throw "Independent backup run $childId failed ($($child.conclusion))." }
                $artifact = Get-BackupArtifact $child
                if (!$artifact) { throw "Independent backup run $childId did not save the package archive." }
                break
            }
        }
        Start-Sleep -Seconds 5
    }
    if (!$artifact) { throw 'The independent NuGet backup did not become available before the deadline.' }
}

& (Join-Path $PSScriptRoot 'NuGetReleasePackages.ps1') -Mode VerifyBackup -Version $ref.Substring(1) -ArtifactId $artifact.id
Write-Host "Backup artifact $($artifact.id), independent run $($artifact.workflow_run.id)."
"Independent NuGet backup [artifact $($artifact.id)]($env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/actions/runs/$($artifact.workflow_run.id)/artifacts/$($artifact.id)) expires at $($artifact.expires_at)." >> $env:GITHUB_STEP_SUMMARY
