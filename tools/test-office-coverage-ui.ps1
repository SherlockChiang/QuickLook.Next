param(
    [string]$Root = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = "Stop"
$failures = [Collections.Generic.List[string]]::new()

function Add-Failure([string]$Message) {
    $script:failures.Add($Message)
}

function Read-RequiredFile([string]$RelativePath) {
    $path = Join-Path $Root $RelativePath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        Add-Failure "Missing Office coverage input: $RelativePath"
        return ""
    }
    return Get-Content -LiteralPath $path -Raw
}

function Require-Pattern([string]$Text, [string]$Pattern, [string]$Message) {
    if ($Text -notmatch $Pattern) {
        Add-Failure $Message
    }
}

Write-Host "== Office coverage UI guard ==" -ForegroundColor Cyan
Write-Host "root: $Root"

$xaml = Read-RequiredFile "src/QuickLook.Next.App/MainWindow.xaml"
$mainWindow = Read-RequiredFile "src/QuickLook.Next.App/MainWindow.xaml.cs"
$presenter = Read-RequiredFile "src/QuickLook.Next.App/OfficePreviewPresenter.cs"
$pageSource = Read-RequiredFile "src/QuickLook.Next.App/OfficePageSource.cs"
$pageSourceTests = Read-RequiredFile "tests/QuickLook.Next.Core.Tests/OfficePageSourceTests.cs"
$policy = Read-RequiredFile "src/QuickLook.Next.App/OfficeCoveragePolicy.cs"
$panelController = Read-RequiredFile "src/QuickLook.Next.App/PreviewPanelController.cs"
$contracts = Read-RequiredFile "src/QuickLook.Next.Contracts/Contracts.cs"
$tests = Read-RequiredFile "tests/QuickLook.Next.Core.Tests/CoreBoundaryTests.cs"
$testProject = Read-RequiredFile "tests/QuickLook.Next.Core.Tests/QuickLook.Next.Core.Tests.csproj"
$parserIntegrationTests = Read-RequiredFile "tests/QuickLook.Next.ParserHost.IntegrationTests/ParserHostIntegrationTests.cs"
$uiStrings = Read-RequiredFile "src/QuickLook.Next.App/UiStrings.cs"

Require-Pattern $contracts 'record\s+OfficeLayout\(string LayoutKind\)[\s\S]{0,360}?RepresentedPageCount[\s\S]{0,120}?TotalPageCount[\s\S]{0,120}?PageLimit' `
    "The managed Office layout contract must preserve Rust represented/total/limit metadata."
Require-Pattern $policy 'Evaluate\([\s\S]{0,260}?availablePages[\s\S]{0,160}?reportedRepresentedPages[\s\S]{0,160}?reportedTotalPages[\s\S]{0,160}?reportedPageLimit[\s\S]{0,160}?presentationPageLimit' `
    "Office coverage policy must combine source metadata with the WinUI presentation limit."
Require-Pattern $policy 'Math\.Clamp\(reportedRepresentedPages,\s*representedPages,\s*boundedAvailablePages\)[\s\S]{0,420}?Math\.Max\(reportedTotalPages,\s*sourceRepresentedPages\)[\s\S]{0,420}?Math\.Min\(sourcePageLimit,\s*boundedPresentationLimit\)' `
    "Office coverage policy must defensively bound inconsistent host counts."
Require-Pattern $testProject 'OfficeCoveragePolicy\.cs[\s\S]{0,100}?Link="AppModel\\OfficeCoveragePolicy\.cs"' `
    "Core tests must compile the pure Office coverage policy."
Require-Pattern $tests 'Office_coverage_policy_combines_native_and_presenter_limits[\s\S]{0,1400}?Office_coverage_policy_bounds_hostile_and_legacy_metadata' `
    "Office coverage tests must cover both layered limits and hostile/legacy metadata."
Require-Pattern $tests 'Preview_office_layout_json_preserves_coverage_and_lazy_image_reference_metadata[\s\S]{0,900}?RepresentedPageCount[\s\S]{0,240}?TotalPageCount[\s\S]{0,240}?PageLimit' `
    "Managed JSON tests must preserve Rust Office coverage metadata."
Require-Pattern $parserIntegrationTests 'Generated_docx_returns_office_text_and_layout[\s\S]{0,3200}?RepresentedPageCount[\s\S]{0,240}?TotalPageCount[\s\S]{0,240}?PageLimit[\s\S]{0,4200}?Generated_xlsx_pptx_and_pptm_return_office_layouts[\s\S]{0,7000}?workbook\.RepresentedPageCount[\s\S]{0,500}?workbook\.TotalPageCount[\s\S]{0,500}?workbook\.PageLimit[\s\S]{0,1400}?presentation\.RepresentedPageCount[\s\S]{0,500}?presentation\.TotalPageCount[\s\S]{0,500}?presentation\.PageLimit' `
    "ParserHost integration tests must preserve Office coverage from Rust through the managed contract."

Require-Pattern $xaml '<ScrollViewer\s+[^>]*x:Name="OfficeScrollViewer"[^>]*Padding="20,58,20,20"[\s\S]{0,700}?</ScrollViewer>\s*<Border\s+[^>]*x:Name="OfficeCoveragePanel"[^>]*Visibility="Collapsed"[^>]*IsHitTestVisible="False"[^>]*>[\s\S]{0,600}?x:Name="OfficeCoverageText"[\s\S]{0,300}?AutomationProperties\.LiveSetting="Polite"' `
    "Office coverage must use a stable non-interactive live panel without covering the first page."
Require-Pattern $xaml 'x:Name="PdfScrollViewer"[\s\S]*x:Name="OfficeScrollViewer"[\s\S]*<Border\s+x:Name="PagerBar"' `
    "The shared page bar must lie above the PDF and Office viewers, or they cover it and take its clicks."
Require-Pattern $mainWindow 'new\s+PreviewPanelController\([\s\S]{0,340}?OfficeScrollViewer,[\s\S]{0,80}?OfficeCoveragePanel,' `
    "The panel controller must own the Office coverage panel."
Require-Pattern $mainWindow 'new\s+OfficePreviewPresenter\([\s\S]{0,220}?OfficePagesPanel,[\s\S]{0,80}?OfficeCoveragePanel,[\s\S]{0,80}?OfficeCoverageText,\s*_pagerBar,' `
    "OfficePreviewPresenter must receive the stable coverage controls and the shared page bar."
Require-Pattern $panelController '_officeCoveragePanel\.Visibility\s*=\s*Visibility\.Collapsed' `
    "Switching preview kinds must hide stale Office coverage."

Require-Pattern $presenter 'MaxPresentedPages\s*=\s*NativeAbi\.MaxOfficePages;' `
    "Office rendering must retain the shared bound on presented pages."
Require-Pattern $pageSource 'SetPageCount\(count,\s*layout\.TotalPageCount\)[\s\S]*SetPageCount\(layout\.RepresentedPageCount,\s*layout\.TotalPageCount\)[\s\S]*Math\.Clamp\(shown,\s*0,\s*NativeAbi\.MaxOfficePages\)[\s\S]*Math\.Max\(total,\s*PageCount\)' `
    "The Office page source must bound the page counts reported by the first and later answers."
Require-Pattern $pageSource 'bool\s+hasMore\s*=\s*loadPages\s+is\s+not\s+null\s*&&\s*!string\.IsNullOrWhiteSpace\(parentPreviewRequestId\)[\s\S]{0,160}?layout\.RepresentedPageCount\s*>\s*layout\.Pages\.Length' `
    "Previews without a parent to ask must present only the pages they brought along."
Require-Pattern $presenter 'ViewChanging \+= \(_, args\)\s*=> _turn\.OnViewChanging\(args\.FinalView\.VerticalOffset, _scrollViewer\.ScrollableHeight\);[\s\S]*_turn\.AimAt\(place\);\s*_scrollViewer\.ChangeView\(null, place, null, disableAnimation: !_turn\.IsTurning\);[\s\S]*_turn\.AimAt\(place\);\s*_scrollViewer\.ChangeView\(null, place, null, disableAnimation: false\);' `
    "Scrolling elsewhere during an Office page turn must give the page up, so that arriving pages do not bring the reader back."
Require-Pattern $pageSourceTests 'Scrolling_back_steadily_reads_whole_batches_and_never_starts_over[\s\S]*Running_request_that_brings_the_page_in_view_is_not_started_over' `
    "Tests must cover steady scrolling back and pages that are already on their way."
Require-Pattern $pageSourceTests 'Failed_reverse_prefetch_waits_for_visibility_then_reads_just_that_page[\s\S]*Failed_single_page_prefetch_that_became_visible_gets_one_retry' `
    "Office page-source tests must cover bounded visible recovery after failed prefetch."
Require-Pattern $pageSourceTests 'Estimated_page_count_is_replaced_by_the_exact_one_without_scrolling[\s\S]*Preview_without_follow_up_pages_shows_only_what_it_brought' `
    "Office page-source tests must cover estimated counts and previews without follow-up pages."
Require-Pattern $presenter 'OfficeCoveragePolicy\.Evaluate\(\s*_pages\.PageCount,\s*_pages\.PageCount,\s*_pages\.TotalPageCount,\s*layout\.PageLimit,\s*MaxPresentedPages\)' `
    "Office rendering must combine the reported page counts with the WinUI presentation bound."
Require-Pattern $presenter 'bool\s+showsCoverage\s*=\s*IsWorkbook\(layout\)\s*\|\|\s*\(_coverage\.IsPartial && !_pages.TotalIsEstimate\);\s*if\s*\(showsCoverage\)\s*ShowCoverage\(layout\.LayoutKind,\s*_coverage\);\s*else\s*HideCoverage\(\);' `
    "Office previews that cannot show every page must say so."
Require-Pattern $presenter 'AutomationProperties\.SetName\(slot\.Host,[\s\S]{0,220}?_coverage\.TotalPages[\s\S]{0,260}?SetSizeOfSet\(slot\.Host,\s*_coverage\.TotalPages\)' `
    "Office page accessibility totals must use normalized coverage."
Require-Pattern $presenter 'ShowCoverage\([\s\S]{0,900}?OfficeSlideCoverageFormat[\s\S]{0,180}?OfficeSheetCoverageFormat[\s\S]{0,180}?OfficePageCoverageFormat[\s\S]{0,420}?coverage\.RepresentedPages[\s\S]{0,120}?coverage\.TotalPages[\s\S]{0,120}?coverage\.PageLimit[\s\S]{0,420}?Visibility\.Visible' `
    "Office coverage must visibly distinguish slides, sheets, and approximate document pages."
Require-Pattern $presenter 'public\s+void\s+Clear\(\)[\s\S]{0,600}?HideCoverage\(\)' `
    "Closing or reopening Office content must clear its visible coverage state."
Require-Pattern $presenter 'void\s+ShowPictures\(PageSlot\s+slot\)[\s\S]{0,300}?slot\.Pictures[\s\S]{0,80}?_images\.Show\(' `
    "Office pictures must load only for pages that are built, which the presentation bound limits."
$metadataFormatter = Read-RequiredFile "src/QuickLook.Next.App/PreviewMetadataFormatter.cs"
$chrome = Read-RequiredFile "src/QuickLook.Next.App/PreviewChromePresenter.cs"
Require-Pattern $mainWindow 'new PreviewChromePresenter\([\s\S]{0,200}InfoDetailsList,' "The chrome presenter must receive the XAML details list."
Require-Pattern $chrome 'PreviewMetadataFormatter\.Build\(ready, coordinator\.Session\.CurrentPath, coordinator\.CurrentProbe\);[\s\S]{0,300}rail\.SetEnabled\(showRasterTools\);\s*ShowMetadata\(metadata\);' "The details rail must receive the current metadata."
Require-Pattern $chrome 'ShowMetadata\(PreviewMetadata metadata\)\s*\{\s*header\.Meta\.Text = metadata\.BuildSummary\([^;]+\);\s*details\.Show\(\s*\[\s*new\(UiStrings\.Get\("PreviewDetailDimensions"\), metadata\.Dimensions\)' "Header and details must use the same dimensions."
Require-Pattern $mainWindow '_officePresenter\.PageCountResolved \+= _chrome\.UpdateOfficePageCount;' "Resolved Office counts must reach the header."
Require-Pattern $chrome 'UpdateOfficePageCount[\s\S]{0,250}IsCurrentRequest\(requestId\)[\s\S]{0,120}ShowMetadata\(current.Metadata with \{ Dimensions = PreviewMetadataFormatter\.FormatPageCount\(total\)' "Only the current preview may correct its page count."
Require-Pattern $presenter '_pager\.Update\(index, _pages\.PageCount, GoToPage, _pages\.TotalIsEstimate\)[\s\S]*UiStrings.OfficePagePendingNameFormat' "The pager and screen reader must distinguish an estimate."
Require-Pattern $metadataFormatter 'string dimensions = BuildDimensionsText\(ready\);[\s\S]{0,1150}new PreviewMetadata\([\s\S]{0,180}dimensions, size, type, modified' "Preview metadata must include the formatted dimensions."
Require-Pattern $metadataFormatter 'BuildDimensionsText\(PreviewReady ready\)[\s\S]{0,700}?Math\.Max\(layout\.Pages\.Length,\s*layout\.TotalPageCount\)' `
    "Preview details must report the source total rather than only retained Office pages."
if ($metadataFormatter -match 'Preferred(?:Width|Height)') {
    $failures.Add("Preview details must not report the window size as the size of the file.")
}

$resourceKeys = @(
    "PageCountPending",
    "PageIndicatorPendingFormat",
    "OfficePagePendingNameFormat",
    "OfficeSimplifiedPageFormat",
    "OfficeSlideCoverageFormat",
    "OfficeSheetCoverageFormat",
    "OfficePageCoverageFormat"
)
foreach ($key in $resourceKeys) {
    Require-Pattern $uiStrings ('public\s+static\s+string\s+' + $key + '\s*=>\s*Get\(nameof\(' + $key + '\)\)') `
        "UiStrings is missing Office coverage resource $key."
}
foreach ($locale in @("en-US", "zh-CN", "zh-TW")) {
    $resources = Read-RequiredFile "src/QuickLook.Next.App/Strings/$locale/Resources.resw"
    foreach ($key in $resourceKeys) {
        Require-Pattern $resources ('<data\s+name="' + $key + '"') `
            "$locale resources are missing Office coverage key $key."
    }
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "Office coverage UI guard failed:" -ForegroundColor Red
    foreach ($failure in $failures) {
        Write-Host " - $failure" -ForegroundColor Red
    }
    exit 1
}

Write-Host "Office coverage UI guard passed" -ForegroundColor Green
exit 0
