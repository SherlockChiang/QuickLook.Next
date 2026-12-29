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
        Add-Failure "Missing text-search contract input: $RelativePath"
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

Write-Host "== text-search contract guard ==" -ForegroundColor Cyan
Write-Host "root: $Root"

$xaml = Read-RequiredFile "src/QuickLook.Next.App/MainWindow.xaml"
$mainWindow = Read-RequiredFile "src/QuickLook.Next.App/MainWindow.xaml.cs"
$keyboardRouter = Read-RequiredFile "src/QuickLook.Next.App/PreviewKeyboardRouter.cs"
$keyboardPolicy = Read-RequiredFile "src/QuickLook.Next.App/PreviewKeyboardPolicy.cs"
$search = Read-RequiredFile "src/QuickLook.Next.App/PreviewSearchController.cs"
$bar = Read-RequiredFile "src/QuickLook.Next.App/PreviewSearchBar.cs"
Require-Pattern $mainWindow 'new\(TextSearchBar, TextSearchBox, TextSearchCountText, TextSearchPreviousButton, TextSearchNextButton\)' `
    "Text search must bind its own bar, query, count and navigation controls."
Require-Pattern $bar 'void Open\(\)\s*\{\s*root\.Visibility = Visibility\.Visible;\s*queryBox\.Focus\(FocusState\.Programmatic\);\s*queryBox\.SelectAll\(\);' `
    "Opening search must show the search row and focus its query box."
Require-Pattern $bar 'void Close\(\)\s*\{\s*root\.Visibility = Visibility\.Collapsed;\s*IsClearing = true;\s*try\s*\{\s*queryBox\.Text = "";\s*\}\s*finally\s*\{\s*IsClearing = false;' `
    "Closing either search bar must suppress query changes only while clearing its own text."
Require-Pattern $search 'OnTextSearchTextChanged\(\)\s*\{\s*if \(textBar\.IsClearing\)\s*return;' `
    "Text search must ignore changes from clearing its query."
$presenter = Read-RequiredFile "src/QuickLook.Next.App/TextPreviewPresenter.cs"
$uiStrings = Read-RequiredFile "src/QuickLook.Next.App/UiStrings.cs"
$native = Read-RequiredFile "native/quicklook_next_native/src/lib.rs"
Require-Pattern $native 'explorer_foreground && preview_visible && !foreground_text_input' `
    "Native Esc must be restricted to Explorer; Win32 focus classes cannot identify XAML search boxes."
Require-Pattern $keyboardRouter 'PreviewKeyCommand\.HandleEscape[\s\S]{0,260}TryHandleWindowEscape\(\)' `
    "Unhandled preview-window Escape must close the preview after search controls have first refusal."
$keyboardHook = Read-RequiredFile 'src/QuickLook.Next.App/PreviewKeyboardHook.cs'
Require-Pattern $keyboardHook 'VK_ESCAPE = 0x1B[\s\S]*_onEscape = onEscape[\s\S]*if \(!repeat\)[\s\S]{0,100}?_escapeDownHandled = _onEscape\(\)[\s\S]{0,100}?return 0' `
    'HWND-only focus must route one Escape through the App and consume it without repeated dismissal.'
$previewDialogs = Read-RequiredFile 'src/QuickLook.Next.App/PreviewDialogs.cs'
Require-Pattern $previewDialogs 'IsOpen\s*=\s*true;[\s\S]{0,200}dialog\.ShowAsync\(\)[\s\S]{0,600}await showOperation;[\s\S]{0,200}finally\s*\{\s*IsOpen\s*=\s*false;' `
    'Modal dialog tracking must stay active while ContentDialog is open and always clear in finally.'
Require-Pattern $keyboardPolicy 'ResolveEscape\([\s\S]{0,360}?if \(!previewActive \|\| modalDialogOpen\)[\s\S]{0,160}?CloseTextSearch[\s\S]{0,160}?ClosePdfSearch[\s\S]{0,120}?focusedEditor[\s\S]{0,120}?ClosePreview' `
    'The Escape policy must preserve modal, search, and focused editor ownership.'
Require-Pattern $keyboardRouter 'public bool TryHandleWindowEscape\(\)\s*\{\s*if \(grid\.IsOpen && TryGridKey\(VirtualKey\.Escape,[^\r\n]*\)\)\s*return true;[\s\S]{0,480}?PreviewKeyboardPolicy\.ResolveEscape\([\s\S]{0,260}?dialogs\.IsOpen[\s\S]{0,500}?IsEditor\(FocusManager\.GetFocusedElement\(\)\)[\s\S]{0,300}?search\.CloseTextSearch\(\)[\s\S]{0,200}?search\.ClosePdfSearch\(\);\s*return true;\s*case PreviewEscapeAction\.ClosePreview:\s*if \(!selection\.TryReturnToGrid\(\)\)\s*CloseFromKeyboard\(\)' `
    'Escape must dismiss the grid, preserve modal, search and editor ownership, and return to the grid before closing its preview.'
Require-Pattern $keyboardRouter 'bool IsEditor\(object\? focusedElement\)\s*=>\s*focusedElement is TextBox or PasswordBox or AutoSuggestBox;' `
    'Every kind of text box must count as an editor.'
Require-Pattern $keyboardRouter '!search\.PdfSearchOpen && clearPdfSelection\(\)' `
    'Escape must close an open PDF search before it clears the selected text.'
Require-Pattern $keyboardRouter '!dialogs\.IsOpen && !IsVirtualKeyDown\(VirtualKey\.Menu\) && !IsEditor\(focusedElement\)\s*&& handlePdfKey\(' `
    'Keys of the PDF text and table of contents must not be taken from text boxes, dialogs, or Alt.'

if ($xaml.Length -gt 0) {
    Require-Pattern $xaml '<Border\s+[^>]*x:Name="TextSearchBar"[^>]*Grid\.Row="1"[^>]*Visibility="Collapsed"[^>]*>' `
        "TextSearchBar must be a collapsed, XAML-declared row in the text preview layout."
    Require-Pattern $xaml '<TextBox\s+[^>]*x:Name="TextSearchBox"[^>]*TextChanged="OnTextSearchTextChanged"[^>]*KeyDown="OnTextSearchBoxKeyDown"[^>]*/>' `
        "TextSearchBox must route query and keyboard changes through stable XAML handlers."
    foreach ($control in @("TextScrollViewer", "TextListView", "MarkdownListView")) {
        Require-Pattern $xaml ('x:Name="' + $control + '"[\s\S]{0,220}?Grid\.Row="2"') `
            "$control must remain below TextSearchBar in normal Grid layout."
    }
    foreach ($control in @("TextSearchPreviousButton", "TextSearchNextButton", "TextSearchCloseButton")) {
        Require-Pattern $xaml ('x:Name="' + $control + '"') `
            "Text search is missing stable XAML control $control."
    }
    if ($xaml -match 'TextFindPanel|TextSearchButton') {
        Add-Failure "The removed wheel-intercepting text-search flyout controls must not return."
    }
    Require-Pattern $xaml 'x:Name="TextSearchCountText"[\s\S]{0,360}?AutomationProperties\.LiveSetting="Polite"' `
        "Text-search match counts must remain a polite live region."
}

if ($mainWindow.Length -gt 0 -and $keyboardRouter.Length -gt 0 -and $keyboardPolicy.Length -gt 0 -and $search.Length -gt 0) {
    $contentView = Read-RequiredFile "src/QuickLook.Next.App/PreviewContentView.cs"
    $documents = Read-RequiredFile "src/QuickLook.Next.App/PreviewDocumentRenderer.cs"
    Require-Pattern $contentView '_cleanup = new\(\s*images\.Clear, documents\.Clear, panels\.ResetPreviewState, chrome\.Reset\);[\s\S]{0,100}Reset\(\) => _cleanup\.Run\(\)' "Content reset must release both renderer groups."
    Require-Pattern $contentView 'public void ResetUnlessHeld\(\)\s*\{\s*if \(documents\.HoldsVideo\)\s*chrome\.Reset\(\);\s*else\s*Reset\(\);\s*\}' "Only a video that is still held on screen may outlive a content reset."
    Require-Pattern $mainWindow 'IPreviewNavigationTarget\.ResetPreview\(\)\s*\{\s*_contentView\.ClearHeldVideo\(\);\s*ResetPreview\(\);\s*\}' "Closing a preview must release a held video before the reset."
    Require-Pattern $documents '_cleanup = new\(\s*media\.Clear, pdf\.Clear, text\.Clear,[\s\S]{0,140}Clear\(\) => _cleanup\.Run\(\)' "Document reset must clear PDF and text presenters."
    $mainWindowRequirements = @(
        @('RootGrid\.KeyDown \+= _keyboard\.OnRootGridKeyDown;',
            "MainWindow must wire RootGrid key routing through PreviewKeyboardRouter."),
        @('OnTextSearchTextChanged\([^\r\n]*\)\s*=>\s*_search\.OnTextSearchTextChanged\(\)',
            "Text search box changes must forward to PreviewSearchController."),
        @('OnTextSearchBoxKeyDown\([^\r\n]*\)\s*=>\s*_search\.OnTextSearchBoxKeyDown\(e,\s*PreviewKeyboardRouter\.IsVirtualKeyDown\(Windows\.System\.VirtualKey\.Shift\)\)',
            "Text search box keys must forward to PreviewSearchController."),
        @('_reset = new PreviewCleanup\([\s\S]{0,190}_search\.ResetTextSearchUi, _search\.ResetPdfSearchUi, _contentView\.ResetUnlessHeld,[\s\S]*private void ResetPreview\(\)[\s\S]{0,200}_reset\.Run\(\)',
            "Preview reset must hide and clear text/PDF search before releasing presenter state.")
    )
    foreach ($requirement in $mainWindowRequirements) {
        Require-Pattern $mainWindow $requirement[0] $requirement[1]
    }

    $keyboardPolicyRequirements = @(
        @('if\s*\(context\.TextPreviewVisible\)\s*\{\s*if\s*\(context\.ControlDown\s*&&\s*key\s*==\s*PreviewKeyKind\.F\)\s*return\s+PreviewKeyCommand\.OpenTextSearch;',
            "Ctrl+F must open search only for a visible text preview."),
        @('context\.TextSearchOpen[\s\S]{0,180}?PreviewKeyKind\.F3[\s\S]{0,180}?MoveTextSearchPrevious[\s\S]{0,120}?MoveTextSearchNext',
            "F3 and Shift+F3 must navigate only while text search is open."),
        @('context\.TextSearchOpen[\s\S]{0,160}?PreviewKeyKind\.Escape[\s\S]{0,120}?CloseTextSearch',
            "Escape must close text search when another search control has focus.")
    )
    foreach ($requirement in $keyboardPolicyRequirements) {
        Require-Pattern $keyboardPolicy $requirement[0] $requirement[1]
    }

    $keyboardRouterRequirements = @(
        @('PreviewKeyCommand\.OpenTextSearch:\s*search\.OpenTextSearch\(\)',
            "Router must open text search through PreviewSearchController."),
        @('PreviewKeyCommand\.MoveTextSearchNext:\s*search\.MoveTextSearch\(1\)[\s\S]{0,160}?PreviewKeyCommand\.MoveTextSearchPrevious:\s*search\.MoveTextSearch\(-1\)',
            "Router must navigate text matches forward and backward."),
        @('PreviewKeyCommand\.CloseTextSearch:\s*search\.CloseTextSearch\(\)',
            "Router must close text search through PreviewSearchController.")
    )
    foreach ($requirement in $keyboardRouterRequirements) {
        Require-Pattern $keyboardRouter $requirement[0] $requirement[1]
    }

    $searchRequirements = @(
        @('MoveTextSearch\(int delta\)[\s\S]{0,180}?MoveSearch\(delta\)',
            "F3 and search buttons must navigate text matches in both directions."),
        @('OnTextSearchBoxKeyDown\([^\r\n]*\)[\s\S]{0,300}?VirtualKey\.Enter[\s\S]{0,160}?MoveTextSearch\(shiftDown\s*\?\s*-1\s*:\s*1\)',
            "Enter and Shift+Enter must navigate search matches in both directions."),
        @('OnTextSearchBoxKeyDown\([^\r\n]*\)[\s\S]{0,500}?VirtualKey\.Escape[\s\S]{0,120}?CloseTextSearch\(\)',
            "Escape must close text search from the query box."),
        @('OpenTextSearch\(\)[\s\S]{0,500}?textBar\.Open\(\)[\s\S]{0,260}?SetSearchQuery\(textBar\.Query\)',
            "Opening search must reveal the stable row and apply its current query."),
        @('OnTextSearchTextChanged\(\)[\s\S]{0,360}?SetSearchQuery\(textBar\.Query\)',
            "Text changes must update the existing TextPreviewPresenter search index."),
        @('CloseTextSearch\(\)\s*\{\s*textBar\.Close\(\);[\s\S]{0,100}?textPresenter\.ClearSearch\(\)[\s\S]{0,100}?textPresenter\.FocusContent\(\)',
            "Closing search must clear highlights and return focus to preview content.")
    )
    foreach ($requirement in $searchRequirements) {
        Require-Pattern $search $requirement[0] $requirement[1]
    }
}

if ($presenter.Length -gt 0) {
    Require-Pattern $presenter 'void FocusContent\(\)[\s\S]{0,120}?_markdownListView\.Visibility[\s\S]{0,120}?_textListView\.Visibility[\s\S]{0,120}?_textBlock[\s\S]{0,100}?Focus\(FocusState\.Programmatic\)' `
        "Focus restoration must cover Markdown, virtual text rows, and rich text."
    foreach ($api in @("SetSearchQuery", "MoveSearch", "ClearSearch")) {
        Require-Pattern $presenter ('public\s+TextSearchState\s+' + $api + '\s*\(') `
            "TextPreviewPresenter must retain its bounded $api API."
    }
}

$resourceKeys = @(
    "TextSearchPlaceholder",
    "TextSearchAccessibleName",
    "TextSearchPreviousMatch",
    "TextSearchNextMatch",
    "TextSearchClose",
    "TextSearchCountFormat"
)
foreach ($key in $resourceKeys) {
    Require-Pattern $uiStrings ('public\s+static\s+string\s+' + $key + '\s*=>\s*Get\(nameof\(' + $key + '\)\)') `
        "UiStrings is missing text-search resource $key."
}
foreach ($locale in @("en-US", "zh-CN", "zh-TW")) {
    $resourcePath = "src/QuickLook.Next.App/Strings/$locale/Resources.resw"
    $resourceText = Read-RequiredFile $resourcePath
    foreach ($key in $resourceKeys) {
        Require-Pattern $resourceText ('<data\s+name="' + $key + '"') `
            "$locale resources are missing text-search key $key."
    }
}

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "Text-search contract guard failed:" -ForegroundColor Red
    foreach ($failure in $failures) {
        Write-Host " - $failure" -ForegroundColor Red
    }
    exit 1
}

Write-Host "text-search contract guard passed" -ForegroundColor Green
exit 0
