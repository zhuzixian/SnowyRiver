param(
    [string] $PackageDirectory = 'nupkgs',
    [uri] $Source = 'https://api.nuget.org/v3/index.json',
    [switch] $AllowLoopback,
    [ValidateRange(1, 300)] [int] $PushTimeoutSeconds = 300
)

$ErrorActionPreference = 'Stop'
$identityPattern = '[a-z0-9_.-]+/[a-z0-9.+-]+'
$script:journalSequence = 0
$stepName = 'Verify existing packages and publish missing packages'

function Write-PushJournal([string] $Event, [string] $Identity = '-') {
    $script:journalSequence++
    Write-Host "SNOWYRIVER_NUGET_PUSH_V1 $script:journalSequence $Event $Identity"
}

function Read-PreviousSubmissions {
    $submitted = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    if ([int]$env:GITHUB_RUN_ATTEMPT -le 1) { return ,$submitted }

    $api = "$env:GITHUB_API_URL/repos/$env:GITHUB_REPOSITORY/actions"
    $headers = @{ Accept = 'application/vnd.github+json'; Authorization = "Bearer $env:GH_TOKEN" }
    for ($attempt = 1; $attempt -lt [int]$env:GITHUB_RUN_ATTEMPT; $attempt++) {
        $jobs = (Invoke-RestMethod "$api/runs/$env:GITHUB_RUN_ID/attempts/$attempt/jobs" -Headers $headers -TimeoutSec 30).jobs
        $publisher = $jobs | Where-Object name -CEQ 'publish'
        if (!$publisher -or $publisher.conclusion -eq 'skipped') { continue }
        $step = $publisher.steps | Where-Object name -CEQ $stepName
        if ($step.conclusion -eq 'skipped') { continue }
        if (!$step -or !$step.number) { throw "The NuGet publishing step for attempt $attempt cannot be identified." }

        $logPath = Join-Path $env:RUNNER_TEMP ([IO.Path]::GetRandomFileName())
        try {
            Invoke-WebRequest "$api/jobs/$($publisher.id)/steps/$($step.number)/logs" -Headers $headers -TimeoutSec 30 -OutFile $logPath
            $logs = Get-Content -LiteralPath $logPath -Raw -Encoding utf8
        }
        finally {
            if (Test-Path -LiteralPath $logPath) { Remove-Item -LiteralPath $logPath }
        }
        $records = [regex]::Matches($logs, "(?m)^(?:\d{4}-\d{2}-\d{2}T\S+ )?SNOWYRIVER_NUGET_PUSH_V1 (\d+) (begin|submit|reject|end) ($identityPattern|-)\r?$")
        if ($records.Count -lt 2 -or $records[0].Groups[2].Value -cne 'begin' -or $records[-1].Groups[2].Value -cne 'end') {
            throw "The NuGet push journal for attempt $attempt is incomplete. Publishing has stopped."
        }
        for ($i = 0; $i -lt $records.Count; $i++) {
            $record = $records[$i]
            if ([int]$record.Groups[1].Value -ne ($i + 1)) { throw "Missing NuGet push records in attempt $attempt." }
            if ($i -eq 0 -or $i -eq $records.Count - 1) { continue }
            $identity = $record.Groups[3].Value
            $event = $record.Groups[2].Value
            if ($identity -cnotmatch "^$identityPattern$" -or $event -cnotin @('submit', 'reject')) {
                throw "Invalid NuGet push record in attempt $attempt."
            }
            if ($event -eq 'submit') {
                if (!$submitted.Add($identity)) { throw "Repeated NuGet submission for $identity in the release journal." }
            }
            elseif (!$submitted.Remove($identity)) { throw "Missing prior NuGet submission for $identity." }
        }
    }

    return ,$submitted
}

function Confirm-FeedUri([uri] $Uri) {
    if ($AllowLoopback) {
        if (!$Uri.IsAbsoluteUri -or $Uri.Scheme -cne 'http' -or $Uri.Host -cne '127.0.0.1' -or $Uri.Port -ne $Source.Port -or $Uri.UserInfo) {
            throw 'The test NuGet source must stay on its loopback endpoint.'
        }
    }
    elseif (!$Uri.IsAbsoluteUri -or $Uri.Scheme -cne 'https' -or $Uri.Host -cnotin @('api.nuget.org', 'www.nuget.org', 'nuget.org') -or
        !$Uri.IsDefaultPort -or $Uri.UserInfo) {
        throw 'The NuGet source endpoint is outside NuGet.org.'
    }
}

function Get-PackageEntries([string] $path) {
  $entries = [System.Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
  $archive = [IO.Compression.ZipFile]::OpenRead($path)
  try {
    foreach ($entry in $archive.Entries) {
      # NuGet.org adds a repository signature to the uploaded package.
      if ($entry.FullName -ceq '.signature.p7s' -or $entry.FullName.EndsWith('/')) { continue }
      $stream = $entry.Open()
      try {
        $entries.Add($entry.FullName, (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash)
      }
      finally { $stream.Dispose() }
    }
  }
  finally { $archive.Dispose() }
  return ,$entries
}

function Test-PublishedPackage($package, [switch] $WaitForIndex) {
  $attempts = if ($WaitForIndex) { 4 } else { 1 }
  $download = Join-Path $env:RUNNER_TEMP ([IO.Path]::GetRandomFileName())
  try {
    for ($attempt = 1; $attempt -le $attempts; $attempt++) {
      try {
        $status = (Invoke-WebRequest $package.Url -OutFile $download -PassThru -SkipHttpErrorCheck -TimeoutSec 60).StatusCode
      }
      catch [System.Net.Http.HttpRequestException], [System.Threading.Tasks.TaskCanceledException] {
        if ($attempt -eq $attempts) { throw }
        Start-Sleep -Seconds (2 * $attempt)
        continue
      }
      if ($status -eq 200) {
        $expected = Get-PackageEntries $package.Path
        $published = Get-PackageEntries $download
        $differences = @($expected.Keys | Where-Object {
          !$published.ContainsKey($_) -or $expected[$_] -cne $published[$_]
        })
        if ($expected.Count -ne $published.Count -or $differences.Count -ne 0) {
          throw "$($package.Label) exists with different contents. Use the original release artifact or a new version."
        }
        Write-Host "$($package.Label) already exists with the verified contents."
        return $true
      }
      if ($attempt -lt $attempts -and ($status -eq 404 -or $status -eq 429 -or $status -ge 500)) {
        Start-Sleep -Seconds (2 * $attempt)
        continue
      }
      if ($status -eq 404) { return $false }
      throw "Version check for $($package.Label) returned HTTP $status."
    }
  }
  finally {
    if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
  }
}

function Send-Package($Client, [uri] $Endpoint, $Package) {
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Put, $Endpoint)
    try {
        $request.Headers.Add('X-NuGet-ApiKey', $env:NUGET_API_KEY)
        $request.Headers.ConnectionClose = $true
        $request.Content = [System.Net.Http.MultipartFormDataContent]::new()
        $content = [System.Net.Http.StreamContent]::new([IO.File]::OpenRead($Package.Path))
        $request.Content.Add($content, 'package', [IO.Path]::GetFileName($Package.Path))

        # The journal survives artifact and cache removal. Record the intent before issuing the PUT.
        Write-PushJournal submit $Package.Identity
        Write-Host "PUT $Endpoint ($($Package.Label))"
        $response = $Client.Send($request, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead)
        try { return [int]$response.StatusCode }
        finally { $response.Dispose() }
    }
    finally { $request.Dispose() }
}

Write-PushJournal begin
try {
    Confirm-FeedUri $Source
    $submitted = Read-PreviousSubmissions
    $packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.nupkg' -File)
    if ($packages.Count -eq 0) { throw 'The release contains no NuGet packages.' }
    $index = Invoke-RestMethod $Source -TimeoutSec 30
    $feed = ($index.resources | Where-Object { $_.'@type' -eq 'PackageBaseAddress/3.0.0' } | Select-Object -First 1).'@id'
    $endpoint = ($index.resources | Where-Object { $_.'@type' -eq 'PackagePublish/2.0.0' } | Select-Object -First 1).'@id'
    if (!$feed -or !$endpoint) { throw 'The source did not advertise its package content and publish endpoints.' }
    Confirm-FeedUri $feed
    Confirm-FeedUri $endpoint

    $feed = $feed.TrimEnd('/') + '/'
    $toPublish = [System.Collections.Generic.List[object]]::new()
    $identities = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($package in $packages) {
        $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            $manifest = $archive.Entries | Where-Object FullName -Like '*.nuspec' | Select-Object -First 1
            if (!$manifest) { throw "Package $($package.Name) has no manifest." }
            $reader = [IO.StreamReader]::new($manifest.Open())
            try { [xml]$spec = $reader.ReadToEnd() }
            finally { $reader.Dispose() }
        }
        finally { $archive.Dispose() }

        $id = $spec.package.metadata.id.ToLowerInvariant()
        $version = $spec.package.metadata.version.ToLowerInvariant()
        $identity = "$id/$version"
        if ($identity -cnotmatch "^$identityPattern$" -or !$identities.Add($identity)) {
            throw "Invalid or repeated NuGet package identity in $($package.Name)."
        }
        $releasePackage = @{
            Identity = $identity
            Label = "Package $id $version"
            Path = $package.FullName
            Url = "$feed$identity/$id.$version.nupkg"
        }
        $wasSubmitted = $submitted.Contains($identity)
        if (Test-PublishedPackage $releasePackage -WaitForIndex:$wasSubmitted) { continue }
        if ($wasSubmitted) { throw "$($releasePackage.Label) was submitted previously but is still unavailable for verification." }
        $toPublish.Add($releasePackage)
    }

    if ($toPublish.Count -eq 0) { return }
    if (!$env:NUGET_API_KEY) { throw 'The NuGet API key is missing.' }
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    try {
        $client.Timeout = [TimeSpan]::FromSeconds($PushTimeoutSeconds)
        foreach ($package in $toPublish) {
            $status = $null
            try {
                $status = Send-Package $client $endpoint $package
            }
            catch [System.Net.Http.HttpRequestException], [System.OperationCanceledException], [System.TimeoutException] {
                # Keep transport failures and timeouts as uncertain submissions.
                Write-Warning "$($package.Label) push did not return a response."
            }
            if ($status -ge 200 -and $status -lt 300) {
                Write-Host "$($package.Label) was accepted (HTTP $status)."
                continue
            }
            # A conflict can mean the package already exists. Verify its contents before proceeding.
            if ($status -in @(400, 401, 403, 413, 415, 422)) {
                Write-PushJournal reject $package.Identity
                throw "$($package.Label) was rejected (HTTP $status)."
            }
            if (Test-PublishedPackage $package -WaitForIndex) { continue }
            throw "$($package.Label) push could not be confirmed. Publishing has stopped."
        }
    }
    finally { $client.Dispose() }
}
finally { Write-PushJournal end }
