param(
    [Parameter(Mandatory)] [ValidateSet('Record', 'Verify', 'Restore', 'Recover', 'Backup', 'VerifyBackup')] [string] $Mode,
    [Parameter(Mandatory)] [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')] [string] $Version,
    [string] $PackageDirectory = 'src/nupkgs',
    [ValidatePattern('^[1-9][0-9]*$')] [string] $RunId = $env:GITHUB_RUN_ID,
    [Alias('BackupArtifactId')] [ValidatePattern('^[1-9][0-9]*$')] [string] $ArtifactId
)

$ErrorActionPreference = 'Stop'

function Get-PackageSet([string] $Directory) {
    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $files = @(Get-ChildItem -LiteralPath $Directory -File -Force | Sort-Object Name)
    if (!$files.Count) { throw 'No NuGet packages were found.' }

    foreach ($file in $files) {
        if ($file.Name -notmatch '^[A-Za-z0-9_.-]+\.nupkg$') { throw "Unexpected file $($file.Name)." }
        $package = [IO.Compression.ZipFile]::OpenRead($file.FullName)
        try {
            $manifest = @($package.Entries | Where-Object { $_.FullName -eq $_.Name -and $_.Name -like '*.nuspec' })
            if ($manifest.Count -ne 1) { throw "$($file.Name) must contain one NuGet manifest." }
            $stream = $manifest[0].Open()
            try {
                $document = [xml]::new()
                $document.Load($stream)
                $metadata = $document.package.metadata
                if ($metadata.version -ine $Version) {
                    throw "$($file.Name) has version $($metadata.version), expected $Version."
                }
                if (!$metadata.id -or !$seen.Add([string]$metadata.id)) {
                    throw "$($file.Name) has a missing or duplicate package ID."
                }
            }
            finally { $stream.Dispose() }
        }
        finally { $package.Dispose() }
        [ordered]@{
            file = $file.Name
            id = [string]$metadata.id
            version = [string]$metadata.version
            size = $file.Length
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
}

function Confirm-PackageSet([string] $Directory, $Expected) {
    $actual = @(Get-PackageSet $Directory)
    if ($actual.Count -ne $Expected.Count) { throw 'The package count differs from the original release.' }
    foreach ($file in $Expected) {
        $match = @($actual | Where-Object file -CEQ $file.file)
        if ($match.Count -ne 1 -or $match[0].id -cne $file.id -or $match[0].version -cne $file.version) {
            throw "The original package $($file.file) is missing or has different metadata."
        }
        if ($match[0].sha256 -ine $file.sha256) {
            throw "SHA-256 mismatch for $($file.file)."
        }
    }
}

$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') { throw 'Unable to identify the checked-out commit.' }
$prefix = 'NUGET_RELEASE_MANIFEST '
if ($Mode -eq 'Record') {
    $manifest = [ordered]@{
        schema = 1
        repository = $env:GITHUB_REPOSITORY
        run = $RunId
        attempt = [int]$env:GITHUB_RUN_ATTEMPT
        commit = $commit
        ref = $env:GITHUB_REF
        version = $Version
        packages = @(Get-PackageSet $PackageDirectory)
    }
    Write-Output ($prefix + ($manifest | ConvertTo-Json -Depth 5 -Compress))
    return
}

if (!$RunId -or !$env:GH_TOKEN) { throw 'The release run ID and GitHub authentication are required.' }
$api = "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions"
$headers = @{ Accept = 'application/vnd.github+json'; Authorization = "Bearer $env:GH_TOKEN" }
$run = Invoke-RestMethod "$api/runs/$RunId" -TimeoutSec 30 -Headers $headers
# Only the reserved recovery-test tag may use a dispatched source run.
$expectedEvent = if ($env:GITHUB_REF -cmatch '^refs/tags/v0\.0\.0-recovery-e2e\.manual\.[1-9][0-9]*\.[1-9][0-9]*$') {
    'workflow_dispatch'
} else { 'push' }
if ($run.id -ne $RunId -or $run.repository.full_name -ine $env:GITHUB_REPOSITORY -or
    $run.path -cne '.github/workflows/publish.yml' -or $run.event -cne $expectedEvent -or
    $run.head_branch -cne $env:GITHUB_REF_NAME -or $run.head_sha -ine $commit) {
    throw 'The original run is not a publish workflow run for this repository, ref and commit.'
}
if ($Mode -eq 'Restore' -and ($run.status -ne 'completed' -or $run.conclusion -notin @('failure', 'cancelled', 'timed_out'))) {
    throw 'The original release run must have completed unsuccessfully before restoring a backup.'
}

# The dedicated step log belongs to the original run and survives artifact removal on a full rerun.
$lastAttempt = [int]$run.run_attempt
if ($Mode -eq 'Recover') {
    if ($RunId -ne $env:GITHUB_RUN_ID -or [int]$env:GITHUB_RUN_ATTEMPT -le 1) {
        throw 'Automatic recovery requires a rerun of the original release workflow.'
    }
    $lastAttempt = [int]$env:GITHUB_RUN_ATTEMPT - 1
}
$expected = $null
for ($attempt = 1; $attempt -le $lastAttempt; $attempt++) {
    $jobs = (Invoke-RestMethod "$api/runs/$RunId/attempts/$attempt/jobs" -TimeoutSec 30 -Headers $headers).jobs
    $verify = $jobs | Where-Object name -CEQ 'verify'
    $record = @($verify.steps | Where-Object { $_.name -ceq 'Record the original NuGet package manifest' -and $_.conclusion -eq 'success' })
    if (!$record.Count) { continue }
    if ($record.Count -ne 1) { throw 'The original release manifest step is ambiguous.' }

    $logPath = Join-Path $env:RUNNER_TEMP ([IO.Path]::GetRandomFileName())
    Invoke-WebRequest "$api/jobs/$($verify.id)/steps/$($record[0].number)/logs" -TimeoutSec 30 -Headers $headers -OutFile $logPath
    $logs = Get-Content -LiteralPath $logPath -Raw -Encoding utf8
    $records = [regex]::Matches($logs, '(?m)^(?:\d{4}-\d{2}-\d{2}T\S+ )?' + $prefix + '(\{[^\r\n]+\})\r?$')
    if ($records.Count -ne 1) { throw 'The original release step did not contain exactly one package manifest.' }
    $expected = $records[0].Groups[1].Value | ConvertFrom-Json
    if ($expected.schema -ne 1 -or $expected.repository -ine $env:GITHUB_REPOSITORY -or $expected.run -ne $RunId -or
        $expected.attempt -ne $attempt -or $expected.commit -ine $commit -or $expected.ref -cne $env:GITHUB_REF -or
        $expected.version -cne $Version -or !$expected.packages.Count) {
        throw 'The original release manifest does not match the selected run, ref, commit or version.'
    }
    break
}
if (!$expected) { throw 'No original NuGet package manifest is available in the release run logs.' }

if ($Mode -eq 'Verify') {
    Confirm-PackageSet $PackageDirectory $expected.packages
    Write-Host "Restored packages match run $RunId attempt $($expected.attempt)."
    return
}

if (!$ArtifactId -or ($Mode -ne 'VerifyBackup' -and (Test-Path -LiteralPath $PackageDirectory))) {
    throw 'Provide an artifact ID and a new package directory.'
}
$artifact = Invoke-RestMethod "$api/artifacts/$ArtifactId" -TimeoutSec 30 -Headers $headers
if ($artifact.id -ne $ArtifactId -or $artifact.expired -or $artifact.digest -notmatch '^sha256:[0-9a-f]{64}$') {
    throw 'The requested artifact is unavailable or has no SHA-256 archive digest.'
}
if ($Mode -eq 'Backup' -and ($artifact.name -cne 'nuget-packages' -or $artifact.workflow_run.id -ne $RunId)) {
    throw 'The artifact to back up must belong to the original publish run.'
}
$isAutomatedBackup = $artifact.name -ceq "nuget-release-backup-$RunId"
if ($Mode -eq 'Recover' -and !$isAutomatedBackup) { throw 'Automatic recovery requires the independent backup for this release.' }
$staging = Join-Path $env:RUNNER_TEMP ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
$download = Join-Path $env:RUNNER_TEMP ([IO.Path]::GetRandomFileName())
Invoke-WebRequest "$api/artifacts/$ArtifactId/zip" -TimeoutSec 120 -Headers $headers -OutFile $download
if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ine $artifact.digest.Substring(7)) {
    throw 'The downloaded package archive failed its GitHub SHA-256 check.'
}

$manifestName = 'nuget-release-manifest.json'
$manifestJson = ConvertTo-Json -InputObject $expected -Depth 5 -Compress
$zip = [IO.Compression.ZipFile]::OpenRead($download)
try {
    $backupManifest = $zip.GetEntry($manifestName)
    if (($Mode -eq 'VerifyBackup' -or $isAutomatedBackup) -and (!$backupManifest -or $artifact.workflow_run.id -eq $RunId)) {
        throw 'The independent backup does not contain its release manifest.'
    }
    $expectedCount = $expected.packages.Count + [int]($null -ne $backupManifest)
    if ($zip.Entries.Count -ne $expectedCount) { throw 'The backup package count differs from the original release.' }
    if ($backupManifest) {
        $reader = [IO.StreamReader]::new($backupManifest.Open())
        try { $recorded = ConvertFrom-Json -InputObject $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        if ((ConvertTo-Json -InputObject $recorded -Depth 5 -Compress) -cne $manifestJson) {
            throw 'The backup manifest differs from the original release manifest.'
        }
    }
    foreach ($file in $expected.packages) {
        if ($file.file -notmatch '^[A-Za-z0-9_.-]+\.nupkg$') { throw 'The original manifest contains an invalid file name.' }
        $entry = $zip.GetEntry($file.file)
        if (!$entry) { throw "The backup is missing $($file.file)." }
        if ($entry.Length -ne $file.size) { throw "The backup size differs for $($file.file)." }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $staging $file.file))
    }
}
finally { $zip.Dispose() }

Confirm-PackageSet $staging $expected.packages
if ($Mode -eq 'VerifyBackup') {
    Write-Host "Verified independent backup $ArtifactId for run $RunId attempt $($expected.attempt)."
    return
}
New-Item -ItemType Directory -Path $PackageDirectory | Out-Null
foreach ($file in $expected.packages) {
    Copy-Item -LiteralPath (Join-Path $staging $file.file) -Destination $PackageDirectory
}
if ($Mode -eq 'Backup') {
    $manifestJson | Set-Content -LiteralPath (Join-Path $PackageDirectory $manifestName) -Encoding utf8
}
Write-Host "Validated artifact $ArtifactId against run $RunId attempt $($expected.attempt), version $Version."
