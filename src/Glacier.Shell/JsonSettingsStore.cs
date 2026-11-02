using System.Text.Json;
using Glacier.Core.Interfaces;
using Glacier.Core.Settings;

namespace Glacier.Shell;

public sealed class JsonSettingsStore(string dataDirectory) : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _path = Path.Combine(dataDirectory, "settings.json");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<GlacierSettings> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(_path))
                return new GlacierSettings();
            await using var stream = File.OpenRead(_path);
            return await JsonSerializer.DeserializeAsync<GlacierSettings>(stream, JsonOptions, ct)
                   ?? new GlacierSettings();
        }
        catch (JsonException)
        {
            return new GlacierSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(GlacierSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, ct);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}
