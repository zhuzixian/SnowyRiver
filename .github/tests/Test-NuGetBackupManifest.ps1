param([Parameter(Mandatory)] [string] $ScratchDirectory)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NuGetBackupManifestVariants.ps1')
$release = Join-Path $PSScriptRoot '../scripts/NuGetReleasePackages.ps1'
$workspace = (New-Item -ItemType Directory -Path (Join-Path $ScratchDirectory "nuget-manifest-$([guid]::NewGuid().ToString('N'))")).FullName
$originalPackages = (New-Item -ItemType Directory -Path (Join-Path $workspace 'packages')).FullName
$manifestName = 'nuget-release-manifest.json'
$packageId = 'SnowyRiver.Fixture.Primary'
$version = '0.0.0-recovery-e2e.manifest'
$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'The manifest regression must run in the repository checkout.' }

$env:RUNNER_TEMP = $workspace
$env:GITHUB_API_URL = 'https://fixture.invalid'
$env:GITHUB_REPOSITORY = 'test/snowyriver'
$env:GITHUB_RUN_ID = '101'
$env:GITHUB_RUN_ATTEMPT = '1'
$env:GITHUB_REF_NAME = "v$version"
$env:GITHUB_REF = "refs/tags/$env:GITHUB_REF_NAME"
$env:GH_TOKEN = 'fixture-only'
$api = "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions"
$artifactId = '900'

function Write-ZipText($Archive, [string] $EntryName, [string] $Value) {
    $entry = $Archive.CreateEntry($EntryName)
    $writer = [IO.StreamWriter]::new($entry.Open())
    try { $writer.Write($Value) } finally { $writer.Dispose() }
}

foreach ($id in @($packageId, 'SnowyRiver.Fixture.Other')) {
    $archive = [IO.Compression.ZipFile]::Open(
        (Join-Path $originalPackages "$id.$version.nupkg"), [IO.Compression.ZipArchiveMode]::Create)
    try {
        Write-ZipText $archive "$id.nuspec" "<package><metadata><id>$id</id><version>$version</version></metadata></package>"
        Write-ZipText $archive 'content.txt' "Fixture package $id"
    } finally { $archive.Dispose() }
}

$fixtureRecord = & $release -Mode Record -Version $version -PackageDirectory $originalPackages
$manifest = $fixtureRecord.Substring('NUGET_RELEASE_MANIFEST '.Length) | ConvertFrom-Json -AsHashtable
$manifestJson = ConvertTo-Json -InputObject $manifest -Depth 5 -Compress
$originalFiles = @(Get-ChildItem -LiteralPath $originalPackages -File)
$env:GITHUB_RUN_ATTEMPT = '2'

function Invoke-RestMethod {
    param([string] $Uri, [hashtable] $Headers, [int] $TimeoutSec)
    switch -CaseSensitive -Exact ($Uri) {
        "$api/runs/101" {
            return @{
                id = 101; repository = @{ full_name = $env:GITHUB_REPOSITORY }
                path = '.github/workflows/publish.yml'; event = 'push'
                head_branch = $env:GITHUB_REF_NAME; head_sha = $commit; run_attempt = 2
            }
        }
        "$api/runs/101/attempts/1/jobs" {
            return @{ jobs = @(@{ name = 'verify'; id = 200; steps = @(
                @{ name = 'Record the original NuGet package manifest'; conclusion = 'success'; number = 3 }
            ) }) }
        }
        "$api/artifacts/$artifactId" {
            return @{
                id = [int]$artifactId; expired = $false; name = 'nuget-release-backup-101'
                digest = 'sha256:' + (Get-FileHash -LiteralPath $fixtureBackupPath).Hash.ToLowerInvariant()
                workflow_run = @{ id = 102 }
            }
        }
        default { throw "Unexpected GitHub metadata request: $Uri" }
    }
}

function Invoke-WebRequest {
    param([string] $Uri, [hashtable] $Headers, [int] $TimeoutSec, [string] $OutFile)
    switch -CaseSensitive -Exact ($Uri) {
        "$api/jobs/200/steps/3/logs" { Set-Content -LiteralPath $OutFile -Value $fixtureRecord -Encoding utf8 }
        "$api/artifacts/$artifactId/zip" { Copy-Item -LiteralPath $fixtureBackupPath -Destination $OutFile }
        default { throw "Unexpected GitHub download request: $Uri" }
    }
}

function Write-FixtureBackup([string] $Name, [string] $Json) {
    $fixtureBackupPath = Join-Path $workspace "$Name.zip"
    $archive = [IO.Compression.ZipFile]::Open($fixtureBackupPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $originalFiles) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $file.Name)
        }
        Write-ZipText $archive $manifestName $Json
    } finally { $archive.Dispose() }
    $fixtureBackupPath
}

$fixtureBackupPath = Write-FixtureBackup 'original' $manifestJson
$restored = Join-Path $workspace 'restored'
& $release -Mode Recover -Version $version -ArtifactId $artifactId -PackageDirectory $restored
if (@(Get-ChildItem -LiteralPath $restored -File).Count -ne $originalFiles.Count) { throw 'Original backup did not restore all packages.' }
foreach ($file in $originalFiles) {
    if ((Get-FileHash -LiteralPath (Join-Path $restored $file.Name)).Hash -cne (Get-FileHash -LiteralPath $file.FullName).Hash) {
        throw "Recovered bytes differ for $($file.Name)."
    }
}

foreach ($field in $NuGetBackupManifestVariants.Keys) {
    $variant = New-NuGetBackupManifestVariant -Manifest $manifest -Field $field -PackageId $packageId
    $variantJson = ConvertTo-Json -InputObject $variant -Depth 5 -Compress
    if ($field.StartsWith('package.', [StringComparison]::Ordinal)) {
        $key = $field.Substring('package.'.Length)
        $originalEntry = $manifest.packages | Where-Object { $_.id -ceq $packageId }
        $changedEntry = $variant.packages[[array]::IndexOf($manifest.packages, $originalEntry)]
        if ($changedEntry[$key] -ceq $originalEntry[$key]) { throw "$field was not changed." }
        $changedEntry[$key] = $originalEntry[$key]
    } else {
        if ($variant[$field] -ceq $manifest[$field]) { throw "$field was not changed." }
        $variant[$field] = $manifest[$field]
    }
    if ((ConvertTo-Json -InputObject $variant -Depth 5 -Compress) -cne $manifestJson) {
        throw "The $field variant changed another manifest field."
    }

    $fixtureBackupPath = Write-FixtureBackup $field $variantJson
    $output = Join-Path $workspace "rejected-$field"
    try {
        & $release -Mode Recover -Version $version -ArtifactId $artifactId -PackageDirectory $output
        throw "Recovery accepted the $field variant."
    } catch {
        if ($_.Exception.Message -cne 'The backup manifest differs from the original release manifest.') { throw }
    }
    if (Test-Path -LiteralPath $output) { throw "Recovery exposed restored packages for $field." }
    Write-Output "Rejected a change to $field before restoring packages."
}
Write-Output "Verified $($NuGetBackupManifestVariants.Count) manifest variants and recovery of the original backup."
