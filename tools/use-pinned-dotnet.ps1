param([Parameter(Mandatory)][string]$RepositoryRoot)

$RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$pinnedVersion = (Get-Content -LiteralPath (Join-Path $RepositoryRoot 'global.json') -Raw | ConvertFrom-Json).sdk.version
$pinnedSdk = Join-Path $RepositoryRoot "artifacts/tools/dotnet-$pinnedVersion"
if (Test-Path -LiteralPath (Join-Path $pinnedSdk 'dotnet.exe') -PathType Leaf) {
    $env:DOTNET_ROOT = $pinnedSdk
    $env:DOTNET_ROOT_X64 = $pinnedSdk
    if (($env:PATH -split [IO.Path]::PathSeparator)[0] -ne $pinnedSdk) {
        $env:PATH = $pinnedSdk + [IO.Path]::PathSeparator + $env:PATH
    }
}
