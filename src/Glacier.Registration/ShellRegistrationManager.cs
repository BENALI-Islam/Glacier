using System.Text.Json;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;
using Microsoft.Win32;

namespace Glacier.Registration;

public sealed class ShellRegistrationManager : IShellRegistration
{
    private const string ClassesRoot = @"Software\Classes";
    private static readonly RegistrationTarget[] Targets =
    [
        new(@"Directory\shell", string.Empty, "open"),
        new(@"Directory\shell\open\command", string.Empty, null),
        new(@"Directory\shell\opennewwindow\command", string.Empty, null),
        new(@"Drive\shell\open\command", string.Empty, null),
        new(@"Folder\shell\open\command", string.Empty, null),
        new(@"CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command", string.Empty, null)
    ];

    private readonly string _backupPath;
    private readonly string _launcherPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ShellRegistrationManager(string dataDirectory, string launcherPath)
    {
        _backupPath = Path.Combine(dataDirectory, "registry-backup.json");
        _launcherPath = Path.GetFullPath(launcherPath);
    }

    public async Task EnableAsync()
    {
        await _gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_backupPath)!);
            if (!File.Exists(_backupPath))
            {
                var backup = Targets.Select(Capture).ToArray();
                await using var stream = File.Create(_backupPath);
                await JsonSerializer.SerializeAsync(stream, backup, new JsonSerializerOptions { WriteIndented = true });
            }

            var command = $"\"{_launcherPath}\" \"%1\"";
            Write(@"Directory\shell", string.Empty, "open", RegistryValueKind.String);
            Write(@"Directory\shell\open\command", string.Empty, command, RegistryValueKind.String);
            Write(@"Directory\shell\opennewwindow\command", string.Empty, command, RegistryValueKind.String);
            Write(@"Drive\shell\open\command", string.Empty, command, RegistryValueKind.String);
            Write(@"Folder\shell\open\command", string.Empty, command, RegistryValueKind.String);
            Write(
                @"CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command",
                string.Empty,
                $"\"{_launcherPath}\" shell:ThisPCFolder",
                RegistryValueKind.String);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisableAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!File.Exists(_backupPath))
                return;
            await using var stream = File.OpenRead(_backupPath);
            var backups = await JsonSerializer.DeserializeAsync<RegistryBackup[]>(stream) ?? [];
            foreach (var backup in backups)
                Restore(backup);
            File.Delete(_backupPath);
        }
        finally
        {
            _gate.Release();
        }
    }

    public RegistrationStatus GetStatus()
    {
        var command = Read(@"Directory\shell\open\command", string.Empty)?.ToString();
        if (command is null)
            return RegistrationStatus.Disabled;
        var enabled = command.Contains(_launcherPath, StringComparison.OrdinalIgnoreCase);
        if (!enabled)
            return File.Exists(_backupPath) ? RegistrationStatus.NeedsRepair : RegistrationStatus.Disabled;

        var matching = Targets.Skip(1).Count(target =>
        {
            var value = Read(target.KeyPath, target.ValueName)?.ToString();
            return value?.Contains(_launcherPath, StringComparison.OrdinalIgnoreCase) == true;
        });
        return matching == Targets.Length - 1 ? RegistrationStatus.Enabled : RegistrationStatus.Partial;
    }

    private static RegistryBackup Capture(RegistrationTarget target)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\{target.KeyPath}");
        var names = key?.GetValueNames() ?? [];
        var actualName = target.ValueName.Length == 0 ? string.Empty : target.ValueName;
        var exists = names.Contains(actualName, StringComparer.OrdinalIgnoreCase);
        if (!exists)
            return new RegistryBackup(target.KeyPath, target.ValueName, false, null, null);
        var value = key!.GetValue(actualName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var kind = key.GetValueKind(actualName);
        return new RegistryBackup(target.KeyPath, target.ValueName, true, value?.ToString(), kind);
    }

    private static void Restore(RegistryBackup backup)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{backup.KeyPath}", writable: true);
        if (!backup.Existed)
        {
            key.DeleteValue(backup.ValueName, throwOnMissingValue: false);
            return;
        }
        key.SetValue(backup.ValueName, backup.Value ?? string.Empty, backup.Kind ?? RegistryValueKind.String);
    }

    private static object? Read(string keyPath, string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\{keyPath}");
        return key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    private static void Write(string keyPath, string valueName, object value, RegistryValueKind kind)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{keyPath}", writable: true);
        key.SetValue(valueName, value, kind);
    }

    private sealed record RegistrationTarget(string KeyPath, string ValueName, string? EnabledValue);
    private sealed record RegistryBackup(
        string KeyPath,
        string ValueName,
        bool Existed,
        string? Value,
        RegistryValueKind? Kind);
}
