$ErrorActionPreference = 'Stop'
if ($env:GITHUB_REF -cnotmatch '^refs/tags/v0\.0\.0-recovery-e2e\.manual\.[1-9][0-9]*\.[1-9][0-9]*$' -or
    $env:RELEASE_RUN_ID -cnotmatch '^[1-9][0-9]*$') {
    throw 'A manifest fault can only be injected for the reserved recovery test.'
}
$uri = "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions/runs/$env:RELEASE_RUN_ID"
$release = Invoke-RestMethod $uri -Headers @{
    Authorization = "Bearer $env:GH_TOKEN"
    Accept = 'application/vnd.github+json'
} -TimeoutSec 30
if ($release.head_branch -cne $env:GITHUB_REF_NAME -or $release.head_sha -cne $env:GITHUB_SHA -or
    $release.path -cne '.github/workflows/publish.yml' -or $release.event -cne 'workflow_dispatch' -or
    $release.run_attempt -ne 1 -or $release.status -cne 'completed' -or $release.conclusion -cne 'failure') {
    throw 'The recovery test must finish its partial publication before injecting a fault.'
}

. (Join-Path $PSScriptRoot 'NuGetBackupManifestVariants.ps1')
$path = 'nuget-backup/nuget-release-manifest.json'
$manifest = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
$package = $manifest.packages[0].id
$variant = New-NuGetBackupManifestVariant -Manifest $manifest -Field 'package.version' -PackageId $package
ConvertTo-Json -InputObject $variant -Depth 5 -Compress | Set-Content -LiteralPath $path -Encoding utf8
Write-Output "Changed package.version in the test backup for $package."
