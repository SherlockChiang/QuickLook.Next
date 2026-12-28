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
        Add-Failure "Missing PDF text-search contract input: $RelativePath"
        return ""
    }
    return Get-Content -LiteralPath $path -Raw
}

function Require-Pattern(
    [string]$Text,
    [string]$Pattern,
    [string]$Message
) {
    if ($Text -notmatch $Pattern) {
        Add-Failure $Message
    }
}

Write-Host "== PDF text-search contract guard ==" -ForegroundColor Cyan
Write-Host "root: $Root"

$xaml = Read-RequiredFile "src/QuickLook.Next.App/MainWindow.xaml"
$mainWindow = Read-RequiredFile "src/QuickLook.Next.App/MainWindow.xaml.cs"
$keyboardRouter = Read-RequiredFile "src/QuickLook.Next.App/PreviewKeyboardRouter.cs"
$keyboardPolicy = Read-RequiredFile "src/QuickLook.Next.App/PreviewKeyboardPolicy.cs"
$search = Read-RequiredFile "src/QuickLook.Next.App/PreviewSearchController.cs"
$bar = Read-RequiredFile "src/QuickLook.Next.App/PreviewSearchBar.cs"
Require-Pattern $mainWindow 'new\(PdfSearchBar, PdfSearchBox, PdfSearchCountText, PdfSearchPreviousButton, PdfSearchNextButton\)' `
    "Pdf search must bind its own bar, query, count and navigation controls."
Require-Pattern $bar 'void Open\(\)\s*\{\s*root\.Visibility = Visibility\.Visible;\s*queryBox\.Focus\(FocusState\.Programmatic\);\s*queryBox\.SelectAll\(\);' `
    "Opening search must show the search row and focus its query box."
Require-Pattern $mainWindow 'public MainWindow\(\)\s*\{(?:(?!AttachPreviewEvents\(\);)[\s\S])*?_search = new PreviewSearchController\([^;]*_pdfPresenter,[^;]*\);[\s\S]*?_contentView = CreateContentView\(thumbnailScheduler\);[\s\S]*?AttachPreviewEvents\(\);' `
    "MainWindow must attach search after creating its presenters."
Require-Pattern $mainWindow 'void AttachPreviewEvents\(\)\s*\{[^{}]*_search\.Attach\(\);' `
    "Preview initialization must attach the shared search controller."
Require-Pattern $search 'void Attach\(\)\s*\{\s*ApplyTextSearchState\(default\);\s*ApplyPdfSearchState\(pdfTextController\.State\);\s*pdfPresenter\.CurrentPageChanged \+= _ => ApplyPdfSearchState\(pdfTextController\.State\);' `
    "Search must initialize both bars and refresh copy availability when the PDF page changes."
$controller = Read-RequiredFile "src/QuickLook.Next.App/PdfTextController.cs"
$presenter = Read-RequiredFile "src/QuickLook.Next.App/PdfPreviewPresenter.cs"
$uiStrings = Read-RequiredFile "src/QuickLook.Next.App/UiStrings.cs"

if ($xaml.Length -gt 0) {
    Require-Pattern $xaml '<Border\s+[^>]*x:Name="PdfSearchBar"[^>]*Visibility="Collapsed"[^>]*>' `
        "PdfSearchBar must remain a stable, collapsed XAML control."
    Require-Pattern $xaml '<TextBox\s+[^>]*x:Name="PdfSearchBox"[^>]*MaxLength="256"[^>]*TextChanged="OnPdfSearchTextChanged"[^>]*KeyDown="OnPdfSearchBoxKeyDown"[^>]*/>' `
        "PdfSearchBox must retain its query cap and stable keyboard/text handlers."
    foreach ($control in @(
        "PdfMatchContext",
        "PdfSearchProgressRing",
        "PdfSearchStatusText",
        "PdfSearchCountText",
        "PdfSearchPreviousButton",
        "PdfSearchNextButton",
        "PdfCopyPageTextButton",
        "PdfSearchCloseButton"
    )) {
        Require-Pattern $xaml ('x:Name="' + $control + '"') `
            "PDF text search is missing stable XAML control $control."
    }
    Require-Pattern $xaml 'x:Name="PdfSearchStatusText"[\s\S]{0,260}?AutomationProperties\.LiveSetting="Polite"' `
        "PDF text extraction status must remain a polite accessibility live region."
    Require-Pattern $xaml 'x:Name="PdfSearchCountText"[\s\S]{0,320}?AutomationProperties\.LiveSetting="Polite"' `
        "PDF search match counts must remain a polite accessibility live region."
}

if ($mainWindow.Length -gt 0 -and $keyboardRouter.Length -gt 0 -and $keyboardPolicy.Length -gt 0 -and $search.Length -gt 0) {
    $mainWindowRequirements = @(
        @('_search\.AttachPdfLayout\(PreviewContentHost,\s*PagerBar,\s*_pdfSide\)',
            "Position PDF search against the available preview area and the pager."),
        @('RootGrid\.KeyDown \+= _keyboard\.OnRootGridKeyDown;',
            "MainWindow must wire RootGrid key routing through PreviewKeyboardRouter."),
        @('OnPdfSearchBoxKeyDown\([^\r\n]*\)\s*=>\s*_search\.OnPdfSearchBoxKeyDown\(e,\s*PreviewKeyboardRouter\.IsVirtualKeyDown\(Windows\.System\.VirtualKey\.Shift\)\)',
            "PDF search box keys must forward to PreviewSearchController."),
        @('OnPdfCopyPageTextClick\([^\r\n]*\)\s*=>\s*await\s+_search\.CopyPdfPageTextAsync\(\)',
            "PDF page-text copy must forward to PreviewSearchController."),
        @('IPreviewOpenTarget\.Present\([\s\S]{0,220}=> _presentation\.Present\(_contentView, session, input, ready, decision, _hosts\.ExtractAnimationAsync\)',
            "MainWindow must delegate preview preparation and reveal to the presentation controller."),
        @('_contentView = CreateContentView\(thumbnailScheduler\);[\s\S]*?new PreviewDocumentRenderer\(\s*_previewSession, _reveal, _pdfPresenter,[\s\S]{0,250}var sidecars = new ImageSidecarScheduler\([\s\S]{0,420}new PreviewContentView\([^;]*documents, images\)',
            "The content view must dispatch document rendering through the configured PDF presenter.")
    )
    foreach ($requirement in $mainWindowRequirements) {
        Require-Pattern $mainWindow $requirement[0] $requirement[1]
    }

    $keyboardPolicyRequirements = @(
        @('if\s*\(context\.PdfPreviewVisible\)\s*\{\s*if\s*\(context\.ControlDown\s*&&\s*key\s*==\s*PreviewKeyKind\.F\)\s*return\s+PreviewKeyCommand\.OpenPdfSearch;',
            "Ctrl+F must open PDF search only for a visible PDF preview."),
        @('context\.PdfSearchOpen[\s\S]{0,180}?PreviewKeyKind\.F3[\s\S]{0,180}?MovePdfSearchPrevious[\s\S]{0,120}?MovePdfSearchNext',
            "F3 and Shift+F3 must navigate PDF matches while search is open."),
        @('context\.PdfSearchOpen[\s\S]{0,160}?PreviewKeyKind\.Escape[\s\S]{0,120}?ClosePdfSearch',
            "Escape must close PDF search when another search control has focus.")
    )
    foreach ($requirement in $keyboardPolicyRequirements) {
        Require-Pattern $keyboardPolicy $requirement[0] $requirement[1]
    }

    $keyboardRouterRequirements = @(
        @('PreviewKeyCommand\.OpenPdfSearch:\s*search\.OpenPdfSearch\(\)',
            "Router must open PDF search through PreviewSearchController."),
        @('PreviewKeyCommand\.MovePdfSearchNext:\s*search\.MovePdfSearch\(1\)[\s\S]{0,160}?PreviewKeyCommand\.MovePdfSearchPrevious:\s*search\.MovePdfSearch\(-1\)',
            "Router must navigate PDF matches forward and backward."),
        @('PreviewKeyCommand\.ClosePdfSearch:\s*search\.ClosePdfSearch\(\)',
            "Router must close PDF search through PreviewSearchController.")
    )
    foreach ($requirement in $keyboardRouterRequirements) {
        Require-Pattern $keyboardRouter $requirement[0] $requirement[1]
    }

    $searchRequirements = @(
        @('matchPreview\.Show\(pdfBar\.IsOpen\s*\?\s*pdfTextController\.CurrentExcerpt\(\)\s*:\s*null\)',
            "Only an open PDF search may display an excerpt."),
        @('!highlights\.Navigate\(\)\s*&&\s*state\.PageIndex\s*!=\s*pdfPresenter\.CurrentPageIndex\)\s*pdfPresenter\.GoToPage\(state\.PageIndex, animate: false\)',
            "Try exact placement first. Only fall back to a page jump for another page."),
        @('OnPdfSearchBoxKeyDown\([^\r\n]*\)[\s\S]{0,420}?VirtualKey\.Enter[\s\S]{0,120}?MovePdfSearch\(shiftDown\s*\?\s*-1\s*:\s*1\)',
            "Enter and Shift+Enter must navigate PDF matches in both directions."),
        @('OnPdfSearchBoxKeyDown\([^\r\n]*\)[\s\S]{0,620}?VirtualKey\.Escape[\s\S]{0,100}?ClosePdfSearch\(\)',
            "Escape must close PDF search from the query box."),
        @('OpenPdfSearch\(\)[\s\S]{0,520}?pdfBar\.Open\(\)[\s\S]{0,320}?EnsurePdfSearchLoadedAsync\(navigateCurrent:\s*true\)',
            "Opening PDF search must be the lazy text-extraction trigger."),
        @('Task<bool>\s+EnsurePdfSearchLoadedAsync\(bool navigateCurrent\)[\s\S]{0,820}?session\.Generation[\s\S]{0,220}?EnsureLoadedAsync\(cancellationToken\)[\s\S]{0,150}?await loadTask;\s*\}\s*catch \(OperationCanceledException\) when \(cancellationToken\.IsCancellationRequested\)\s*\{\s*return false;\s*\}\s*if \(!session\.IsCurrent\(generation,\s*cancellationToken\)[\s\S]{0,140}?return\s+false',
            "PDF text completion must remain bound to the current preview generation."),
        @('NavigateToPdfSearchMatch\(PdfTextSearchState state\)[\s\S]{0,180}?state\.PageIndex\s*>=\s*0[\s\S]{0,140}?pdfPresenter\.GoToPage\(state\.PageIndex, animate: false\)',
            "PDF search results must navigate through PdfPreviewPresenter.GoToPage."),
        @('CopyPdfPageTextAsync\(\)[\s\S]{0,520}?!await EnsurePdfSearchLoadedAsync\(navigateCurrent:\s*false\)[\s\S]{0,120}?return;[\s\S]{0,260}?CurrentPageIndex[\s\S]{0,120}?pdfTextController\.GetPageText\(pageIndex\)[\s\S]{0,450}?package\.SetText\(text\)',
            "PDF copy must use only extracted text for the presenter's current page."),
        @('OnPdfSearchTextChanged\(\)\s*\{\s*if \(pdfBar\.IsClearing\)\s*return;',
            "PDF search must ignore changes from clearing its query."),
        @('ClosePdfSearch\(\)\s*\{\s*pdfBar\.Close\(\);\s*ApplyPdfSearchState\(pdfTextController\.ClearSearch\(\)\);\s*pdfPresenter\.FocusContent\(\);',
            "Closing the PDF bar must clear only the query and return focus to the document."),
        @('ResetPdfSearchUi\(\)\s*\{\s*pdfBar\.Close\(\);\s*pdfTextController\.Clear\(\)[\s\S]{0,140}?ApplyPdfSearchState',
            "PDF reset must cancel extraction and release the retained source through PdfTextController.Clear.")
    )
    foreach ($requirement in $searchRequirements) {
        Require-Pattern $search $requirement[0] $requirement[1]
    }

    $presentation = Read-RequiredFile "src/QuickLook.Next.App/PreviewPresentationController.cs"
    Require-Pattern $presentation 'view\.Render\(Prepare\(input, ready, decision\.Route\), ready\);[\s\S]{0,120}view\.Reveal\(' "Rendering must use the prepared PDF source before revealing the document."
    Require-Pattern $presentation 'bool raster = route == PreviewRoute\.RasterHost;\s*if \(raster && ready\.Kind == "pdf"\)\s*\{\s*input\.TransferPdfTextSource\(pdfText\);\s*if \(pdfDocument is not null\)\s*input\.TransferPdfDocumentSource\(pdfDocument, ready\.PageCount\);\s*\}' "Only a successful PDF preview may transfer the retained sidecar HANDLEs to the text and document controllers."
    $inputText = Read-RequiredFile "src/QuickLook.Next.App/PreviewInputPreparer.cs"
    $opener = Read-RequiredFile "src/QuickLook.Next.App/PreviewHostOpener.cs"
    Require-Pattern $inputText 'RetainPdfTextSource\(\)\s*\{\s*if \(!Probe\.Kind\.Equals\("pdf"[\s\S]{0,120}Length > NativeAbi\.MaxPdfTextInputBytes[\s\S]{0,180}source = _handle[\s\S]{0,200}_pdfText = WindowsHandleTransfer\.ReopenReadOnlyFile\(source, Length\)' "The PDF sidecar must reopen the exact size-limited pinned source."
    Require-Pattern $opener 'input\.RetainPdfTextSource\(\);\s*var pinned = BeginPinnedRasterOpen\(\s*raster, input\.Path, input\.Probe, input\.TakeSource\(\)' "The PDF sidecar must be reopened before RasterHost takes ownership."
    Require-Pattern $inputText 'controller\.SetSource\(_pdfText, Length, Path\);\s*_pdfText = null;' "Transfer sidecar ownership once."

    $contentView = Read-RequiredFile "src/QuickLook.Next.App/PreviewContentView.cs"
    $documents = Read-RequiredFile "src/QuickLook.Next.App/PreviewDocumentRenderer.cs"
    Require-Pattern $contentView 'documents\.Render\(renderer, ready, maxContent\)' "Prepared documents must reach the document renderer."
    Require-Pattern $documents 'PreviewRenderer\.Pdf => pdf\.Render\(ready\.RequestId, ready, maxContent\)' "PDF rendering must use the prepared request."
    if (($contentView + $documents) -match 'PdfText|EnsurePdfSearchLoaded|ExtractPdfText|ParserHost') {
        Add-Failure "PDF first render must not start text extraction."
    }
}

if ($controller.Length -gt 0) {
    $requirements = @(
        @('public\s+const\s+int\s+MaxQueryChars\s*=\s*256',
            "PDF text queries must remain capped at 256 characters."),
        @('public\s+const\s+int\s+MaxMatches\s*=\s*TextSearchIndex\.MaxMatches',
            "PDF text matches must share the bounded 10,000-result search index cap."),
        @('_query\.Length\s*>\s*MaxQueryChars[\s\S]{0,100}?_query\s*=\s*_query\[\.\.MaxQueryChars\]',
            "PDF text queries must be truncated before rebuilding matches."),
        @('_matches\.Count\s*>=\s*MaxMatches[\s\S]{0,160}?break[\s\S]{0,100}?_matches\.Count\s*>=\s*MaxMatches',
            "PDF cross-page search must stop at the global match cap."),
        @('int\s+version\s*=\s*_sourceVersion[\s\S]{0,420}?LoadCoreAsync\(\s*version,',
            "PDF text loading must capture the current source version before dispatch."),
        @('LoadCoreAsync\(\s*int version,[\s\S]{0,1500}?version\s*!=\s*_sourceVersion[\s\S]{0,100}?return\s+State',
            "PDF text loading must discard stale source-version completions."),
        @('public\s+void\s+Clear\(\)[\s\S]{0,520}?_sourceVersion\+\+[\s\S]{0,120}?_loadCts\?\.Cancel\(\)[\s\S]{0,180}?_source\?\.Dispose\(\)',
            "Clearing PDF text state must invalidate, cancel, and dispose the retained source."),
        @('LoadCoreAsync\([\s\S]{0,620}?WindowsHandleTransfer\.ReopenReadOnlyFile\(source,\s*sourceLength\)[\s\S]{0,260}?_extract\(\s*lease,\s*sourceLength,\s*logicalPath,\s*loadCts\.Token\)',
            "ParserHost extraction must receive a lease reopened from the retained exact PDF HANDLE.")
    )
    foreach ($requirement in $requirements) {
        Require-Pattern $controller $requirement[0] $requirement[1]
    }
    if ($controller -match 'File\.(Open|OpenRead)|new\s+FileStream\s*\(\s*_?logicalPath') {
        Add-Failure "PdfTextController must never reopen untrusted PDF input by logical path."
    }
}

if ($presenter.Length -gt 0) {
    Require-Pattern $presenter 'public\s+bool\s+GoToPage\(int pageIndex\)\s*\r?\n\s*=>\s*ScrollToPage\(pageIndex\)' `
        "PdfPreviewPresenter must retain a bounded page-index navigation API for search results."
    Require-Pattern $presenter 'public\s+int\s+CurrentPageIndex\s*=>\s*_currentPageIndex' `
        "PDF page-text copy must read the presenter's current page index."
    Require-Pattern $presenter 'void\s+FocusContent\(\)\s*\{[^{}]*_scrollViewer\.IsTabStop = true;\s*_scrollViewer\.Focus\(FocusState\.Programmatic\);' `
        "The PDF pages must be a tab stop while they take the focus, or the focus stays where it was."
}

$resourceKeys = @(
    "PdfSearchPlaceholder",
    "PdfSearchAccessibleName",
    "PdfSearchPreviousMatch",
    "PdfSearchNextMatch",
    "PdfSearchClose",
    "PdfSearchLoading",
    "PdfSearchUnavailable",
    "PdfSearchNoText",
    "PdfSearchEncrypted",
    "PdfSearchFailed",
    "PdfSearchTruncated",
    "PdfSearchPartialFormat",
    "PdfCopyPageText",
    "PdfPageTextCopied",
    "PdfPageTextUnavailable"
)
foreach ($key in $resourceKeys) {
    Require-Pattern $uiStrings ('public\s+static\s+string\s+' + $key + '\s*=>\s*Get\(nameof\(' + $key + '\)\)') `
        "UiStrings is missing PDF text-search resource $key."
}
foreach ($locale in @("en-US", "zh-CN", "zh-TW")) {
    $resourceText = Read-RequiredFile "src/QuickLook.Next.App/Strings/$locale/Resources.resw"
    foreach ($key in $resourceKeys) {
        Require-Pattern $resourceText ('<data\s+name="' + $key + '"') `
            "$locale resources are missing PDF text-search key $key."
    }
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "PDF text-search contract guard failed:" -ForegroundColor Red
    foreach ($failure in $failures) {
        Write-Host " - $failure" -ForegroundColor Red
    }
    exit 1
}

Write-Host "PDF text-search contract guard passed" -ForegroundColor Green
exit 0
