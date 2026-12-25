$NuGetBackupManifestVariants = [ordered]@{
    schema            = { param($Value) $Value + 1 }
    repository        = { param($Value) "$Value-altered" }
    run               = { param($Value) "${Value}0" }
    attempt           = { param($Value) $Value + 1 }
    commit            = { param($Value) (Get-DifferentHex $Value) }
    ref               = { param($Value) "$Value.altered" }
    version           = { param($Value) "$Value.altered" }
    'package.file'    = { param($Value) $Value -replace '\.nupkg$', '.altered.nupkg' }
    'package.id'      = { param($Value) "$Value.Altered" }
    'package.version' = { param($Value) "$Value.altered" }
    'package.size'    = { param($Value) $Value + 1 }
    'package.sha256'  = { param($Value) (Get-DifferentHex $Value) }
}

function Get-DifferentHex([string] $Value) {
    $first = if ($Value[0] -eq '0') { '1' } else { '0' }
    $first + $Value.Substring(1)
}

function New-NuGetBackupManifestVariant {
    param(
        [Parameter(Mandatory)] [System.Collections.IDictionary] $Manifest,
        [Parameter(Mandatory)] [string] $Field,
        [Parameter(Mandatory)] [string] $PackageId
    )

    if (!$NuGetBackupManifestVariants.Contains($Field)) { throw "Unknown manifest field $Field." }
    $variant = ConvertTo-Json -InputObject $Manifest -Depth 5 -Compress | ConvertFrom-Json -AsHashtable
    $target = $variant
    $key = $Field
    if ($Field.StartsWith('package.', [StringComparison]::Ordinal)) {
        $matches = @($variant.packages | Where-Object { $_.id -ceq $PackageId })
        if ($matches.Count -ne 1) { throw "Expected one manifest entry for $PackageId." }
        $target = $matches[0]
        $key = $Field.Substring('package.'.Length)
    }
    if (!$target.Contains($key)) { throw "The manifest does not contain $Field." }
    $target[$key] = & $NuGetBackupManifestVariants[$Field] $target[$key]
    $variant
}
