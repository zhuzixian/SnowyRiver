param(
    [Parameter(Mandatory)] [ValidateSet('Hide','Show')] [string] $Mode,
    [Parameter(Mandatory)] [string] $Source
)

$ErrorActionPreference = 'Stop'
if ($Source -notmatch '^http://127\.0\.0\.1:[0-9]+/v3/index\.json$') {
    throw 'Expected a loopback fixture source.'
}
$state = Join-Path $env:RUNNER_TEMP 'nuget-feed-state'
$marker = Join-Path $state 'temporarily-hidden.json'
$hiddenProof = Join-Path $state 'hidden-after-fifth.json'
$visibleProof = Join-Path $state 'visible-after-sixth.json'
$download = Join-Path $env:RUNNER_TEMP 'observe-published-package.nupkg'

if ($Mode -eq 'Hide') {
    if ($env:GITHUB_RUN_ATTEMPT -ne '5' -or (Test-Path -LiteralPath $marker)) { throw 'The hide step expects attempt five.' }
    $published = @(Get-Content -LiteralPath (Join-Path $state 'pushes.jsonl') |
        ForEach-Object { ConvertFrom-Json $_ } | Where-Object { $_.attempt -eq 4 -and $_.accepted -and $_.status -eq 201 })
    if ($published.Count -ne 50) { throw 'Expected all 50 missing packages accepted by attempt four.' }
    $package = $published[-1]
    $beforeStatus = 200
    $afterStatus = 404
} else {
    if ($env:GITHUB_RUN_ATTEMPT -ne '6') { throw 'The restore step expects attempt six.' }
    $package = Get-Content -Raw -LiteralPath $marker | ConvertFrom-Json
    $hidden = Get-Content -Raw -LiteralPath $hiddenProof | ConvertFrom-Json
    if ($package.id -cne $hidden.id -or $package.version -cne $hidden.version -or $package.sha256 -ine $hidden.sha256) {
        throw 'The hidden package identity changed.'
    }
    $beforeStatus = 404
    $afterStatus = 200
}
if ($package.id -notmatch '^[a-z0-9_.-]+$' -or $package.version -notmatch '^0\.0\.0-recovery-e2e\.[0-9]+\.fifth409$' -or
    $package.sha256 -notmatch '^[0-9a-f]{64}$') { throw 'Unexpected fixture package identity.' }
$url = $Source.Replace('/v3/index.json', "/flat/$($package.id)/$($package.version)/$($package.id).$($package.version).nupkg")
$before = (Invoke-WebRequest $url -OutFile $download -PassThru -SkipHttpErrorCheck -TimeoutSec 15).StatusCode
if ($before -ne $beforeStatus) { throw "Expected HTTP $beforeStatus before changing visibility, got $before." }
if ($before -eq 200 -and (Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash -ine $package.sha256) {
    throw 'The visible package did not match the original published bytes.'
}

$record = [ordered]@{ id=$package.id; version=$package.version; before=$beforeStatus; after=$afterStatus; sha256=$package.sha256 }
if ($Mode -eq 'Hide') {
    $record | ConvertTo-Json -Compress | Set-Content -LiteralPath $marker -Encoding utf8
} else {
    Remove-Item -LiteralPath $marker
}
$after = (Invoke-WebRequest $url -OutFile $download -PassThru -SkipHttpErrorCheck -TimeoutSec 15).StatusCode
if ($after -ne $afterStatus) { throw "Expected HTTP $afterStatus after changing visibility, got $after." }
if ($after -eq 200 -and (Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash -ine $package.sha256) {
    throw 'The restored package did not match the original published bytes.'
}
$proof = if ($Mode -eq 'Hide') { $hiddenProof } else { $visibleProof }
$record | ConvertTo-Json -Compress | Tee-Object -FilePath $proof
