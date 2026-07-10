using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ShowApp.Services;

/// <summary>
/// "Presentation mode" kept on while the audience output window is open:
///
///   - Keeps the display and system AWAKE (no screen blank, idle lock, or
///     sleep) via <c>SetThreadExecutionState</c>. This is a runtime REQUEST, not
///     a settings change — Windows clears it automatically when the process
///     exits, so a crash can never leave the machine permanently un-sleepable.
///
///   - Suppresses notification toasts ("Do Not Disturb") by flipping the
///     per-user <c>ToastEnabled</c> flag, remembering the prior value so
///     <see cref="Disable"/> restores it exactly.
///
/// Idempotent: repeated Enable()/Disable() calls are no-ops after the first.
/// </summary>
public static class PresentationGuard
{
    [Flags]
    private enum ExecutionState : uint
    {
        Continuous = 0x80000000,
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002,
    }

    [DllImport("kernel32.dll")]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    // Well-known per-user flag: 0 suppresses all notification toasts.
    private const string ToastKeyPath = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
    private const string ToastValueName = "ToastEnabled";

    private static bool _active;
    private static int? _savedToastEnabled;   // null => the value was absent before we set it

    /// <summary>Enter presentation mode: keep awake + silence notifications.</summary>
    public static void Enable()
    {
        if (_active) return;
        _active = true;

        // Keep the display + system awake for as long as the output is up.
        SetThreadExecutionState(ExecutionState.Continuous
                                | ExecutionState.DisplayRequired
                                | ExecutionState.SystemRequired);

        // Turn off notification toasts, saving the prior value to restore later.
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ToastKeyPath);
            _savedToastEnabled = key?.GetValue(ToastValueName) as int?;
            key?.SetValue(ToastValueName, 0, RegistryValueKind.DWord);
        }
        catch { /* if we can't write, notifications simply stay as they are */ }
    }

    /// <summary>Leave presentation mode: release the wake request + restore
    /// the notification setting to exactly what it was.</summary>
    public static void Disable()
    {
        if (!_active) return;
        _active = false;

        // Release the wake request — normal power/idle behavior resumes.
        SetThreadExecutionState(ExecutionState.Continuous);

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ToastKeyPath);
            if (key is not null)
            {
                if (_savedToastEnabled is int prev)
                    key.SetValue(ToastValueName, prev, RegistryValueKind.DWord);
                else
                    key.DeleteValue(ToastValueName, throwOnMissingValue: false);
            }
        }
        catch { /* best-effort restore */ }
        _savedToastEnabled = null;
    }
}
