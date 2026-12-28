using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickLook.Next.App;

/// <summary>Hands files over to other programs, the way Explorer would.</summary>
internal static class ShellFileLauncher
{
    private const int ErrorNoAssociation = 1155;
    private const int ErrorCancelled = 1223;

    /// <summary>The program that opens this kind of file, or null for programs, scripts and unknown types.</summary>
    public static string? FindDefaultApp(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension.Length is < 2 or > 64)
            return null;
        var name = new StringBuilder(256);
        uint length = (uint)name.Capacity;
        return AssocQueryString(AssocIgnoreUnknown, AssocFriendlyAppName, extension, null, name, ref length) == 0
            && !string.IsNullOrWhiteSpace(name.ToString())
                ? name.ToString().Trim()
                : null;
    }

    /// <summary>False when someone declined, for example the question for administrator rights.</summary>
    public static Task<bool> OpenAsync(string path, nint owner) => RunAsync(() =>
    {
        if (!Path.Exists(path))
            throw new FileNotFoundException("The previewed file is gone.");
        // The preview has the foreground and passes it on, or the new window would only blink in the taskbar.
        AllowSetForegroundWindow(AnyProcess);
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorNoAssociation)
        {
            return Choose(path, owner);
        }
    });

    /// <summary>Lets Windows ask for the program. False when nobody chose one.</summary>
    public static Task<bool> ChooseAppAsync(string path, nint owner) => RunAsync(() => Choose(path, owner));

    public static Task<bool> RevealAsync(string path) => RunAsync(() =>
    {
        bool file = File.Exists(path);
        if (!file && !Directory.Exists(path))
            throw new FileNotFoundException("The previewed file is gone.");
        AllowSetForegroundWindow(AnyProcess);
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = file ? "explorer.exe" : path,
            Arguments = file ? "/select,\"" + path + "\"" : "",
            UseShellExecute = true,
        });
        return true;
    });

    private static bool Choose(string path, nint owner)
    {
        AllowSetForegroundWindow(AnyProcess);
        var request = new OpenAsInfo { File = path, Flags = OpenAsAllowRegistration | OpenAsRegister | OpenAsExecute };
        int result = SHOpenWithDialog(owner, ref request);
        if (result == unchecked((int)0x80070000) + ErrorCancelled)
            return false;
        Marshal.ThrowExceptionForHR(result);
        return true;
    }

    // The Shell expects an apartment thread and may wait for a program or a person.
    private static Task<bool> RunAsync(Func<bool> run)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(run()); }
            catch (Exception ex) { completion.SetException(ex); }
        })
        { IsBackground = true, Name = "Shell file launcher" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private const uint AssocIgnoreUnknown = 0x400;
    private const int AssocFriendlyAppName = 4;
    private const uint AnyProcess = uint.MaxValue;
    private const int OpenAsAllowRegistration = 1;
    private const int OpenAsRegister = 2;
    private const int OpenAsExecute = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public int Flags;
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryString(
        uint flags, int kind, string association, string? extra, StringBuilder text, ref uint length);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHOpenWithDialog(nint owner, ref OpenAsInfo request);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
