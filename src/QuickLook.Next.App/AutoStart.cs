using Microsoft.Win32;
using System.Runtime.InteropServices;
using QuickLook.Next.Core;
using Windows.ApplicationModel;

namespace QuickLook.Next.App;

/// <summary>
/// Run-at-login management. Uses the <see cref="StartupTask"/> API for MSIX-packaged deployments
/// (the only mechanism that works under MSIX registry/filesystem virtualisation). Falls back to
/// HKCU Run + Startup-folder shortcuts for unpackaged (development) builds.
/// </summary>
internal static class AutoStart
{
    private const string StartupTaskId = "QuickLookNextStartup";

    // ── Unpackaged constants ──
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "QuickLookNext";
    // Keep the legacy path so upgrades can detect and remove existing startup shortcuts.
    private const string ShortcutName = "QuickLook Next.lnk";

    // ── Packaged detection (cached) ──
    private static readonly bool _isPackaged = DetectPackaged();

    // ───────────────────────────────────────────── public API ─────────────────────────────────────────────

    public static async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isPackaged)
                return await IsStartupTaskEnabledAsync();

            return await Task.Run(IsEnabledUnpackaged, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "autostart query FAILED: " + ex);
            return false;
        }
    }

    public static async Task<bool> SetEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isPackaged)
                return await SetStartupTaskEnabledAsync(enabled);

            return await Task.Run(
                () => SetEnabledUnpackaged(enabled),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "autostart update FAILED: " + ex);
            return false;
        }
    }

    public static async Task RepairIfConfiguredAsync(CancellationToken cancellationToken = default)
    {
        // Packaged apps manage their own state via the StartupTask API — no repair needed.
        if (_isPackaged)
            return;

        try
        {
            await Task.Run(RepairIfConfiguredUnpackaged, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "autostart repair failed: " + ex.Message);
        }
    }

    // ──────────────────────────────── MSIX StartupTask implementation ────────────────────────────────

    private static bool DetectPackaged()
    {
        try
        {
            // Accessing Package.Current throws InvalidOperationException when unpackaged.
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> IsStartupTaskEnabledAsync()
    {
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "StartupTask query failed: " + ex.Message);
            return false;
        }
    }

    private static async Task<bool> SetStartupTaskEnabledAsync(bool enabled)
    {
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);

            if (enabled)
            {
                if (task.State is StartupTaskState.DisabledByPolicy or StartupTaskState.EnabledByPolicy)
                {
                    DiagLog.Write("App", $"StartupTask controlled by policy (state={task.State}); cannot change");
                    return false;
                }

                if (task.State is StartupTaskState.Enabled)
                {
                    DiagLog.Write("App", "StartupTask already enabled");
                    return true;
                }

                var result = await task.RequestEnableAsync();
                bool ok = result is StartupTaskState.Enabled;
                DiagLog.Write("App", ok
                    ? "autostart enabled via StartupTask API"
                    : $"StartupTask enable request returned: {result}");
                return ok;
            }
            else
            {
                if (task.State is StartupTaskState.DisabledByPolicy or StartupTaskState.EnabledByPolicy)
                {
                    DiagLog.Write("App", $"StartupTask controlled by policy (state={task.State}); cannot change");
                    return false;
                }

                task.Disable();
                DiagLog.Write("App", "autostart disabled via StartupTask API");
                return true;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "StartupTask update failed: " + ex.Message);
            return false;
        }
    }

    // ─────────────────────────────── Unpackaged implementation (HKCU Run + Shortcut) ───────────────────────────────

    private static bool IsEnabledUnpackaged()
    {
        string exe = CurrentExePath();
        return exe.Length != 0
            && (IsRunValueEnabled(exe) || IsShortcutEnabled(exe));
    }

    private static bool SetEnabledUnpackaged(bool enabled)
    {
        if (enabled)
        {
            string exe = CurrentExePath();
            if (exe.Length == 0 || !File.Exists(exe))
                return false;

            if (TrySetRunValue(exe))
            {
                TryDeleteStartupShortcut();
                DiagLog.Write("App", "autostart enabled via HKCU Run");
                return true;
            }

            if (TryCreateStartupShortcut(exe))
            {
                DiagLog.Write("App", $"autostart enabled via Startup shortcut fallback: {ShortcutPath}");
                return true;
            }

            return false;
        }

        TryDeleteStartupShortcut();
        DeleteRunValue();
        DiagLog.Write("App", "autostart disabled");
        return true;
    }

    private static void RepairIfConfiguredUnpackaged()
    {
        if (!HasAnyEntry() || IsEnabledUnpackaged())
            return;

        DiagLog.Write("App", "autostart entry exists but points elsewhere; repairing");
        SetEnabledUnpackaged(enabled: true);
    }

    private static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        ShortcutName);

    private static string CurrentExePath()
        => Environment.ProcessPath ?? "";

    private static bool IsRunValueEnabled(string exe)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not string value)
                return false;

            return CommandTargetsPath(value, exe);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "HKCU Run autostart read failed: " + ex.Message);
            return false;
        }
    }

    private static bool HasAnyEntry()
    {
        if (File.Exists(ShortcutPath))
            return true;

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsShortcutEnabled(string exe)
    {
        if (!File.Exists(ShortcutPath))
            return false;

        string? target = TryGetStartupShortcutTarget();
        return !string.IsNullOrWhiteSpace(target)
            && string.Equals(Path.GetFullPath(target), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
    }

    private static bool CommandTargetsPath(string command, string exe)
    {
        string normalized = command.Trim();
        if (normalized.StartsWith('"'))
        {
            int endQuote = normalized.IndexOf('"', 1);
            if (endQuote > 1)
                normalized = normalized[1..endQuote];
        }
        else
        {
            int firstSpace = normalized.IndexOf(' ');
            if (firstSpace > 0)
                normalized = normalized[..firstSpace];
        }

        try
        {
            return string.Equals(Path.GetFullPath(normalized), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateStartupShortcut(string exe)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath)!);
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return false;

            object? shell = null;
            object? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                if (shell is null) return false;
                shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shell,
                    [ShortcutPath]);
                if (shortcut is null) return false;

                Type shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, [exe]);
                shortcutType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, [Path.GetDirectoryName(exe) ?? ""]);
                shortcutType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, [$"{exe},0"]);
                shortcutType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, [UiStrings.AppName]);
                shortcutType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, []);
                return File.Exists(ShortcutPath);
            }
            finally
            {
                if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "startup shortcut creation failed: " + ex.Message);
            return false;
        }
    }

    private static void TryDeleteStartupShortcut()
    {
        try
        {
            if (File.Exists(ShortcutPath))
                File.Delete(ShortcutPath);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "startup shortcut delete failed: " + ex.Message);
        }
    }

    private static string? TryGetStartupShortcutTarget()
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return null;

            object? shell = null;
            object? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                if (shell is null) return null;
                shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shell,
                    [ShortcutPath]);
                if (shortcut is null) return null;

                object? target = shortcut.GetType().InvokeMember(
                    "TargetPath",
                    System.Reflection.BindingFlags.GetProperty,
                    null,
                    shortcut,
                    []);
                return target as string;
            }
            finally
            {
                if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "startup shortcut read failed: " + ex.Message);
            return null;
        }
    }

    private static bool TrySetRunValue(string exe)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null) return false;
            key.SetValue(ValueName, $"\"{exe}\"");
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "HKCU Run autostart failed: " + ex.Message);
            return false;
        }
    }

    private static void DeleteRunValue()
    {
        using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKey);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
