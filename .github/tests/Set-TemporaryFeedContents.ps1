param(
    [Parameter(Mandatory)] [ValidateSet('Replace','Restore')] [string] $Mode,
    [Parameter(Mandatory)] [string] $Source
)

$ErrorActionPreference = 'Stop'
if ($Source -notmatch '^http://127\.0\.0\.1:[0-9]+/v3/index\.json$') {
    throw 'Expected a loopback fixture source.'
}
$state = Join-Path $env:RUNNER_TEMP 'nuget-feed-state'
$previous = Get-Content -Raw -LiteralPath (Join-Path $state 'visible-after-sixth.json') | ConvertFrom-Json
if ($previous.id -notmatch '^[a-z0-9_.-]+$' -or $previous.version -notmatch '^0\.0\.0-recovery-e2e\.[0-9]+\.fifth409$' -or
    $previous.sha256 -notmatch '^[0-9a-f]{64}$' -or $previous.after -ne 200) {
    throw 'The original package visibility proof is invalid.'
}
$filename = "$($previous.id).$($previous.version).nupkg"
$url = $Source.Replace('/v3/index.json', "/flat/$($previous.id)/$($previous.version)/$filename")
$original = Join-Path 'nupkgs' $filename
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $original).Hash -ine $previous.sha256) {
    throw 'The restored artifact does not match the package validated after attempt six.'
}
$replacementProofPath = Join-Path $state 'replaced-after-seventh.json'
$evidencePath = Join-Path $state 'replaced-package.bin'
$destination = Join-Path $state $filename
$pending = Join-Path $state "$filename.pending"
$download = Join-Path $env:RUNNER_TEMP 'observe-published-contents.nupkg'

if ($Mode -eq 'Replace') {
    if ($env:GITHUB_RUN_ATTEMPT -ne '7' -or (Test-Path -LiteralPath $replacementProofPath)) {
        throw 'Expected the first replacement after attempt seven.'
    }
    $expectedBefore = $previous.sha256
} else {
    if ($env:GITHUB_RUN_ATTEMPT -ne '8') { throw 'Expected the restore step after attempt eight.' }
    $replacement = Get-Content -Raw -LiteralPath $replacementProofPath | ConvertFrom-Json
    if ($replacement.id -cne $previous.id -or $replacement.version -cne $previous.version -or
        $replacement.before_sha256 -ine $previous.sha256 -or $replacement.after_sha256 -ieq $previous.sha256 -or
        (Get-FileHash -Algorithm SHA256 -LiteralPath $evidencePath).Hash -ine $replacement.after_sha256) {
        throw 'The replacement package proof is invalid.'
    }
    $expectedBefore = $replacement.after_sha256
}
$before = (Invoke-WebRequest $url -OutFile $download -PassThru -SkipHttpErrorCheck -TimeoutSec 15).StatusCode
$beforeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash
if ($before -ne 200 -or $beforeHash -ine $expectedBefore) { throw 'The temporary feed did not serve the expected package before the change.' }

Copy-Item -LiteralPath $original -Destination $pending
if ($Mode -eq 'Replace') {
    $archive = [IO.Compression.ZipFile]::Open($pending, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.CreateEntry('content/fixture-index-variant.txt')
        $writer = [IO.StreamWriter]::new($entry.Open())
        try { $writer.WriteLine('The same version with a different payload, for the loopback feed test.') }
        finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
    Copy-Item -LiteralPath $pending -Destination $evidencePath
}
$expectedAfter = (Get-FileHash -Algorithm SHA256 -LiteralPath $pending).Hash
if ($expectedAfter -ieq $expectedBefore) { throw 'The requested temporary-source content transition has no effect.' }
[IO.File]::Move($pending, $destination, $true)
$after = (Invoke-WebRequest $url -OutFile $download -PassThru -SkipHttpErrorCheck -TimeoutSec 15).StatusCode
$afterHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash
if ($after -ne 200 -or $afterHash -ine $expectedAfter) { throw 'The source did not serve the requested content after replacement.' }

$proof = if ($Mode -eq 'Replace') { $replacementProofPath } else { Join-Path $state 'restored-after-eighth.json' }
[ordered]@{id=$previous.id;version=$previous.version;before=$before;after=$after;before_sha256=$beforeHash;after_sha256=$afterHash} |
    ConvertTo-Json -Compress | Tee-Object -FilePath $proof
