param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("quicklook-release-notes-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
try {
    git -C $tempRoot init --quiet
    git -C $tempRoot config user.name 'Release Notes Test'
    git -C $tempRoot config user.email 'release-notes@example.invalid'
    Set-Content -LiteralPath (Join-Path $tempRoot 'fixture.txt') -Value 'one' -Encoding ascii
    git -C $tempRoot add fixture.txt
    git -C $tempRoot commit --quiet -m 'chore: baseline'
    git -C $tempRoot tag v1.0.0

    Add-Content -LiteralPath (Join-Path $tempRoot 'fixture.txt') -Value 'two'
    git -C $tempRoot add fixture.txt
    $messagePath = Join-Path $tempRoot 'commit-message.txt'
    @('ci: internal work', '', 'Release-Note: Visible maintenance', 'Release-Note-ZH: 可见维护') |
        Set-Content -LiteralPath $messagePath -Encoding utf8
    git -C $tempRoot commit --quiet -F $messagePath
    Add-Content -LiteralPath (Join-Path $tempRoot 'fixture.txt') -Value 'three'
    git -C $tempRoot add fixture.txt
    git -C $tempRoot commit --quiet -m 'fix: hidden fix' -m 'Release-Note: skip'
    Add-Content -LiteralPath (Join-Path $tempRoot 'fixture.txt') -Value 'release'
    git -C $tempRoot add fixture.txt
    git -C $tempRoot commit --quiet -m 'release: publish fixture'

    Push-Location $tempRoot
    try {
        $output = Join-Path $tempRoot 'notes.md'
        $result = & (Join-Path $Root 'tools\new-release-notes.ps1') `
            -Version '1.0.1' -PreviousTag 'v1.0.0' -OutputPath $output
    }
    finally { Pop-Location }

    if ($result.CommitCount -ne 3 -or $result.UserVisibleChangeCount -ne 1 -or $result.ChineseNoteCount -ne 1) {
        throw "Release note counts are incorrect (commits=$($result.CommitCount), visible=$($result.UserVisibleChangeCount), Chinese=$($result.ChineseNoteCount))."
    }
    $notes = Get-Content -LiteralPath $output -Raw
    $hasEnglish = $notes -match 'Visible maintenance'
    $hasChinese = $notes -match '可见维护'
    $hasSkipped = $notes -match 'hidden fix'
    $hasReleaseCommit = $notes -match 'publish fixture'
    if (-not $hasEnglish -or -not $hasChinese -or $hasSkipped -or $hasReleaseCommit) {
        throw "Release note footer or skip behavior is incorrect (English=$hasEnglish, Chinese=$hasChinese, Skipped=$hasSkipped, ReleaseCommit=$hasReleaseCommit)."
    }
    if ($result.WrittenNotes) { throw 'Notes were collected from commits but reported as written.' }

    # Notes written for a version take the place of the collected ones, only for that version.
    $writtenRoot = Join-Path $tempRoot 'docs\release-notes'
    New-Item -ItemType Directory -Path $writtenRoot -Force | Out-Null
    $writtenPath = Join-Path $writtenRoot '1.0.1.md'
    Set-Content -LiteralPath $writtenPath -Encoding utf8 -Value @(
        '## 更新内容', '', '### 图片', '- 写给用户的说明', '', "## What's new", '', '### Images', '- Written for readers')
    function Invoke-FixtureNotes([string]$Version) {
        Push-Location $tempRoot
        try {
            & (Join-Path $Root 'tools\new-release-notes.ps1') -Version $Version -PreviousTag 'v1.0.0' `
                -OutputPath $output -Repository 'example/fixture'
        }
        finally { Pop-Location }
    }
    $result = Invoke-FixtureNotes '1.0.1'
    $notes = Get-Content -LiteralPath $output -Raw
    if (-not $result.WrittenNotes -or $result.UserVisibleChangeCount -ne 1 -or
        $notes -notmatch '\A# Lumpeek 1\.0\.1\r?\n\r?\n## 更新内容' -or
        $notes -notmatch '写给用户的说明' -or $notes -notmatch 'Written for readers' -or
        $notes -match 'Visible maintenance|可见维护' -or
        $notes -notmatch 'compare/v1\.0\.0\.\.\.v1\.0\.1' -or $notes -notmatch 'attestations') {
        throw "Written release notes were not used as they are:`n$notes"
    }
    $null = Invoke-FixtureNotes '1.0.2'
    if ((Get-Content -LiteralPath $output -Raw) -match 'Written for readers') {
        throw 'Notes written for one version were used for another.'
    }
    foreach ($incomplete in @(
            @('## 更新内容', '', '- 只有中文'),
            @('## 更新内容', '', '- 中文', '', "## What's new", ''),
            @("## What's new", '', '- English first', '', '## 更新内容', '', '- 中文'))) {
        Set-Content -LiteralPath $writtenPath -Encoding utf8 -Value $incomplete
        $rejected = $false
        try { $null = Invoke-FixtureNotes '1.0.1' } catch { $rejected = $true }
        if (-not $rejected) { throw "Incomplete written notes were accepted: $($incomplete -join ' | ')" }
    }
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host 'release notes tests passed' -ForegroundColor Green
