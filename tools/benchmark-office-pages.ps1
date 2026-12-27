# Times page requests of a long Word document through the built native DLL: with the document kept
# between requests, as ParserHost does, and with every request on its own. Both must return the same.
param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot),
    [string]$NativeDll = "",
    [ValidateRange(100, 9000)]
    [int]$Pages = 2000,
    [ValidateRange(1, 25)]
    [int]$Iterations = 5
)

$ErrorActionPreference = "Stop"

if (-not $NativeDll) {
    $NativeDll = Join-Path $Root "native\target\x86_64-pc-windows-msvc\release\quicklook_next_native.dll"
}
if (-not (Test-Path -LiteralPath $NativeDll -PathType Leaf)) {
    throw "Build the native DLL first: dotnet msbuild native\QuickLook.Next.Native.proj -target:Build"
}

if (-not ("QuickLookNext.OfficePagesBenchmark.Native" -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickLookNext.OfficePagesBenchmark
{
    public sealed class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong OpenPages();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ClosePages(ulong openPages);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PreviewPages(
            nint source, ulong length, byte[] name, nuint nameLength, ulong openPages, uint firstPage,
            uint pageCount, [In, Out] byte[] output, nuint capacity, out nuint required, nint cancel);

        private readonly OpenPages _open;
        private readonly ClosePages _close;
        private readonly PreviewPages _preview;
        private readonly byte[] _output = new byte[8 * 1024 * 1024];

        public Native(string path)
        {
            nint library = NativeLibrary.Load(Path.GetFullPath(path));
            T Export<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
            _open = Export<OpenPages>("ql_open_office_pages");
            _close = Export<ClosePages>("ql_close_office_pages");
            _preview = Export<PreviewPages>("ql_preview_office_pages_handle");
        }

        public ulong Open() => _open();

        public void Close(ulong openPages) => _close(openPages);

        public double Preview(FileStream source, ulong openPages, int firstPage, out string json)
        {
            byte[] name = Encoding.UTF8.GetBytes("benchmark.docx");
            var watch = Stopwatch.StartNew();
            int status = _preview(
                source.SafeFileHandle.DangerousGetHandle(), (ulong)source.Length, name, (nuint)name.Length,
                openPages, (uint)firstPage, 16, _output, (nuint)_output.Length, out nuint required, 0);
            double milliseconds = watch.Elapsed.TotalMilliseconds;
            if (status != 0)
                throw new InvalidOperationException($"Pages from {firstPage} failed with status {status}.");
            json = Encoding.UTF8.GetString(_output, 0, (int)required);
            return milliseconds;
        }
    }
}
'@
}

function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    return $sorted[[int][Math]::Floor($sorted.Count / 2)]
}

$last = $Pages - 15
$middle = [int]($Pages / 2)
$patterns = [ordered]@{
    "first request" = @(17)
    "onwards"       = @(33, 49, 65, 81, 97, 113)
    "backwards"     = @(97, 81, 65, 49, 33, 17)
    "random jumps"  = @($middle, 3, $last, ($middle + 300), 40, ($middle - 300))
    "to the end"    = @($last, ($last - 16), ($last - 32))
}

$path = Join-Path ([IO.Path]::GetTempPath()) ("quicklook-next-office-pages-" + [Guid]::NewGuid().ToString("N"))
$source = $null
try {
    Add-Type -AssemblyName System.IO.Compression
    $body = [Text.StringBuilder]::new()
    foreach ($page in 1..$Pages) {
        [void]$body.Append("<w:p><w:pPr><w:pageBreakBefore/></w:pPr><w:r><w:t>Page $page</w:t></w:r></w:p>")
        [void]$body.Append("<w:p><w:r><w:t>A paragraph with a few ordinary words in it.</w:t></w:r></w:p>" * 12)
    }
    $archive = [IO.Compression.ZipArchive]::new([IO.File]::Create($path), [IO.Compression.ZipArchiveMode]::Create)
    $writer = [IO.StreamWriter]::new($archive.CreateEntry("word/document.xml").Open())
    $writer.Write("<w:document><w:body>$body</w:body></w:document>")
    $writer.Dispose()
    $archive.Dispose()

    $native = [QuickLookNext.OfficePagesBenchmark.Native]::new($NativeDll)
    $source = [IO.File]::OpenRead($path)
    $kept = @{}
    $alone = @{}
    foreach ($iteration in 1..$Iterations) {
        $openPages = $native.Open()
        if ($openPages -eq 0) { throw "The native library keeps no more documents." }
        foreach ($name in $patterns.Keys) {
            foreach ($first in $patterns[$name]) {
                $keptJson = ""
                $aloneJson = ""
                $kept[$name] = @($kept[$name]) + $native.Preview($source, $openPages, $first, [ref]$keptJson)
                $alone[$name] = @($alone[$name]) + $native.Preview($source, 0, $first, [ref]$aloneJson)
                if ($keptJson -cne $aloneJson) { throw "Pages from $first differ when the document is kept." }
            }
        }
        $native.Close($openPages)
    }
    Write-Host "$Pages pages, 16 per request, median of $Iterations rounds"
    foreach ($name in $patterns.Keys) {
        [pscustomobject]@{
            Pattern   = $name
            "Kept ms"  = [Math]::Round((Get-Median @($kept[$name] | Where-Object { $_ })), 2)
            "Alone ms" = [Math]::Round((Get-Median @($alone[$name] | Where-Object { $_ })), 2)
        }
    }
}
finally {
    if ($source) { $source.Dispose() }
    Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
}
