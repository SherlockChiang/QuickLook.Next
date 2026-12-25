<#
.SYNOPSIS
Times a fixed set of generated images and compares this build with an earlier one.

.DESCRIPTION
Run it before a release with -Reference pointing at the previous build: its RasterHost folder, or
an app folder that contains one. Both builds take turns on the same computer, so the comparison
does not depend on numbers saved from another day or machine. The exit code is 1 when an action
became clearly slower: by more than 20% and by more than 10 ms in the median.

Build the solution in Release first. A run takes about a minute.

.EXAMPLE
pwsh -NoProfile -File tools\compare-image-speed.ps1 -Reference "D:\Lumpeek-1.1.0"
#>
param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent),
    [string]$Reference = "",
    [string]$Current = "",
    [ValidateRange(3, 50)]
    [int]$Rounds = 7,
    [string]$OutputPath = ""
)

$ErrorActionPreference = "Stop"
$Root = [IO.Path]::GetFullPath($Root)
$tests = Join-Path $Root "tests\QuickLook.Next.RasterHost.IntegrationTests"
if (-not $OutputPath) { $OutputPath = Join-Path $Root "artifacts\image-speed.json" }
$OutputPath = [IO.Path]::GetFullPath($OutputPath)

function Resolve-RasterHost([string]$Path) {
    foreach ($candidate in @($Path, (Join-Path $Path "QuickLook.Next.RasterHost.exe"),
            (Join-Path $Path "RasterHost\QuickLook.Next.RasterHost.exe"))) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    throw "No RasterHost was found in '$Path'."
}

function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    $middle = [int][Math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$middle] }
    return ($sorted[$middle - 1] + $sorted[$middle]) / 2
}

if (-not $Current) {
    $built = Get-ChildItem -LiteralPath (Join-Path $tests "bin\Release") -Recurse -Filter "QuickLook.Next.RasterHost.exe" |
        Where-Object { $_.Directory.Name -eq "RasterHost" } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $built) { throw "Build the solution in Release first." }
    $Current = $built.FullName
}
$hosts = @(Resolve-RasterHost $Current)
if ($Reference) { $hosts += Resolve-RasterHost $Reference }

. (Join-Path $PSScriptRoot "use-pinned-dotnet.ps1") -RepositoryRoot $Root
$samplesPath = Join-Path ([IO.Path]::GetTempPath()) "quicklook-next-image-speed-$([Guid]::NewGuid().ToString('N')).json"
$env:QL_IMAGE_SPEED_REPORT = $samplesPath
$env:QL_IMAGE_SPEED_HOSTS = $hosts -join "|"
$env:QL_IMAGE_SPEED_ROUNDS = $Rounds
try {
    $log = & dotnet test $tests -c Release --no-build --no-restore --nologo --filter "FullyQualifiedName~ImageSpeedComparison" 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $samplesPath)) {
        $log | Out-Host
        throw "The image speed measurement failed."
    }
    $samples = @(Get-Content -LiteralPath $samplesPath -Raw | ConvertFrom-Json)
}
finally {
    Remove-Item Env:QL_IMAGE_SPEED_REPORT, Env:QL_IMAGE_SPEED_HOSTS, Env:QL_IMAGE_SPEED_ROUNDS
    Remove-Item -LiteralPath $samplesPath -ErrorAction SilentlyContinue
}

$results = @(foreach ($group in $samples | Group-Object Picture, Action) {
    $first = $group.Group[0]
    $new = Get-Median @($group.Group | Where-Object Host -eq "current" | ForEach-Object Milliseconds)
    $old = Get-Median @($group.Group | Where-Object Host -eq "reference" | ForEach-Object Milliseconds)
    $slower = $null -ne $new -and $null -ne $old -and $new -gt $old * 1.2 -and $new -gt $old + 10
    [pscustomobject]@{
        Picture = $first.Picture
        Action = $first.Action
        ReferenceMs = $old
        CurrentMs = $new
        Change = if ($old -and $null -ne $new) { "{0:+0;-0;0}%" -f (100 * ($new - $old) / $old) } else { "" }
        Verdict = if ($slower) { "SLOWER" } elseif ($Reference -and $null -ne $old -and $null -eq $new) { "MISSING" } else { "" }
    }
})
$results | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
[IO.Directory]::CreateDirectory((Split-Path -Parent $OutputPath)) | Out-Null
[ordered]@{
    schema = "quicklook-next.image-speed.v1"
    generatedUtc = [DateTime]::UtcNow.ToString("o")
    rounds = $Rounds
    results = $results
    samples = $samples
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputPath -Encoding utf8
Write-Host "Written: $OutputPath"
if ($results | Where-Object Verdict) { exit 1 }
