using System.Text.Json;
using Glacier.Core.Interfaces;
using Glacier.Core.Models;

namespace Glacier.Indexing;

public sealed class FileTagService
{
    public static ITagService Create(string dataDirectory) => new Store(dataDirectory);

    private sealed class Store : ITagService
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly string _storePath;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Dictionary<string, List<Tag>>? _cache;

        public Store(string dataDirectory) =>
            _storePath = Path.Combine(dataDirectory, "tags.json");

        public async Task<IReadOnlyList<Tag>> GetTagsAsync(FsPath path)
        {
            var key = Normalize(path.Value);
            await _gate.WaitAsync();
            try
            {
                await EnsureLoadedAsync();
                return _cache!.TryGetValue(key, out var tags) ? tags.ToArray() : [];
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task SetTagsAsync(FsPath path, IEnumerable<Tag> tags)
        {
            var key = Normalize(path.Value);
            var value = tags.DistinctBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase).ToList();
            await _gate.WaitAsync();
            try
            {
                await EnsureLoadedAsync();
                if (value.Count == 0)
                    _cache!.Remove(key);
                else
                    _cache![key] = value;
                await SaveAsync();
                await TryWriteAlternateStreamAsync(key, value);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task EnsureLoadedAsync()
        {
            if (_cache is not null)
                return;
            if (!File.Exists(_storePath))
            {
                _cache = new Dictionary<string, List<Tag>>(StringComparer.OrdinalIgnoreCase);
                return;
            }

            try
            {
                await using var stream = File.OpenRead(_storePath);
                _cache = await JsonSerializer.DeserializeAsync<Dictionary<string, List<Tag>>>(stream, JsonOptions)
                         ?? new Dictionary<string, List<Tag>>(StringComparer.OrdinalIgnoreCase);
                _cache = new Dictionary<string, List<Tag>>(_cache, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                _cache = new Dictionary<string, List<Tag>>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private async Task SaveAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            var temporary = _storePath + ".tmp";
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, _cache, JsonOptions);
            File.Move(temporary, _storePath, overwrite: true);
        }

        private static async Task TryWriteAlternateStreamAsync(string path, IReadOnlyList<Tag> tags)
        {
            if (!OperatingSystem.IsWindows() || (!File.Exists(path) && !Directory.Exists(path)))
                return;
            try
            {
                var json = JsonSerializer.Serialize(tags, JsonOptions);
                await File.WriteAllTextAsync(path + ":glacier.tags", json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // The JSON mirror remains authoritative on filesystems without ADS support.
            }
        }

        private static string Normalize(string path) => Path.GetFullPath(path);
    }
}
