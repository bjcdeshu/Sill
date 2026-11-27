#nullable enable
using System;
using Microsoft.Win32;

namespace Sill.App.Platform;

public interface IStartupRegistrationService
{
    bool IsRegistered();
    bool ApplyLaunchAtLogin(bool enabled);
}

public sealed class RegistryStartupRegistrationService : IStartupRegistrationService
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Sill";
    private readonly string? _executablePathOverride;

    public RegistryStartupRegistrationService(string? executablePathOverride = null)
    {
        _executablePathOverride = executablePathOverride;
    }

    public bool IsRegistered()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            return key?.GetValue(ValueName) is string existing && !string.IsNullOrWhiteSpace(existing);
        }
        catch
        {
            return false;
        }
    }

    public bool ApplyLaunchAtLogin(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true)
                                     ?? Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true);
            if (key is null)
            {
                return false;
            }

            if (!enabled)
            {
                if (key.GetValue(ValueName) is not null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
                return true;
            }

            string? exePath = _executablePathOverride ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            key.SetValue(ValueName, $"\"{exePath}\"", RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public sealed class NoOpStartupRegistrationService : IStartupRegistrationService
{
    public bool EnabledState { get; private set; }
    public int ApplyCallCount { get; private set; }

    public bool IsRegistered() => EnabledState;

    public bool ApplyLaunchAtLogin(bool enabled)
    {
        EnabledState = enabled;
        ApplyCallCount++;
        return true;
    }
}
