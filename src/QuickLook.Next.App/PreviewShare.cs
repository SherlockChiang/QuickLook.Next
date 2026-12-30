using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using QuickLook.Next.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT;

namespace QuickLook.Next.App;

/// <summary>Desktop sharing is bound to the preview HWND. Windows owns the picker and the choice of target.</summary>
internal sealed class PreviewShare(Window window, PreviewFileTransfer transfer, Action<string> status)
{
    [ComImport, Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        nint GetForWindow(nint window, in Guid iid);
        void ShowShareUIForWindow(nint window);
    }

    private DataTransferManager? _manager;
    private FileTransferOffer? _active;
    private IStorageItem[]? _items;
    private CancellationTokenSource? _expiry;

    public bool IsOpen => _active is not null;
    public FileTransferOffer? Capture(bool group) => IsOpen ? null : transfer.Capture(group: group);

    public async Task ShowAsync(FileTransferOffer? offer)
    {
        if (offer is null || !offer.Current || IsOpen)
            return;

        _active = offer;
        try
        {
            var items = await transfer.PrepareAsync(offer);
            if (_active != offer)
                return;
            if (items is null || !offer.Current)
            {
                Reset();
                return;
            }
            _items = items;
            offer.HandOver();
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            _manager = ManagerFor(interop, hwnd);
            _manager.DataRequested += OnDataRequested;
            interop.ShowShareUIForWindow(hwnd);
            if (_active == offer)
            {
                _expiry = CancellationTokenSource.CreateLinkedTokenSource(offer.Token);
                _ = ExpireAsync(offer, _expiry.Token);
            }
        }
        catch (Exception ex)
        {
            if (_active != offer)
                return;
            Reset();
            if (offer.Current)
            {
                DiagLog.Write("App", $"share failed: {ex.HResult:X8}");
                status(UiStrings.Get("ShareFailed"));
            }
        }
    }

    private static DataTransferManager ManagerFor(IDataTransferManagerInterop interop, nint hwnd)
    {
        Guid iid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
        nint abi = interop.GetForWindow(hwnd, iid);
        try { return DataTransferManager.FromAbi(abi); }
        finally { Marshal.Release(abi); }
    }

    private void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        var request = args.Request;
        try
        {
            if (_active is not { Current: true } offer || _items is not { } items)
            {
                request.FailWithDisplayText(UiStrings.Get("ShareFailed"));
                return;
            }
            _items = null;
            var package = request.Data;
            package.Properties.Title = items.Length == 1 ? items[0].Name
                : UiStrings.Format(UiStrings.Get("ShareSelection"), items.Length);
            package.SetStorageItems(items, readOnly: true);
            void Finish() => window.DispatcherQueue.TryEnqueue(() => { if (_active == offer) Reset(); });
            package.ShareCompleted += (_, _) => Finish();
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                package.ShareCanceled += (_, _) => Finish();
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"share payload failed: {ex.HResult:X8}");
            request.FailWithDisplayText(UiStrings.Get("ShareFailed"));
            Reset();
        }
    }

    // Some share targets never report completion. Never leave auto-close disabled for a later focus loss.
    private async Task ExpireAsync(FileTransferOffer offer, CancellationToken token)
    {
        var limit = TimeSpan.FromMinutes(2);
        try { await Task.Delay(limit, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (_active == offer)
            Reset();
    }

    public void OnActivated()
    {
        if (_manager is not null && _items is null)
            Reset();
    }

    public void Reset()
    {
        _active = null;
        _expiry?.Cancel();
        _expiry?.Dispose();
        _expiry = null;
        _items = null;
        if (_manager is null)
            return;
        _manager.DataRequested -= OnDataRequested;
        _manager = null;
    }
}
