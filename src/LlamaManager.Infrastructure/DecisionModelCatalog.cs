using System.Text.Json;

namespace LlamaManager.Infrastructure;

public static class DecisionModelCatalog
{
    public static string EnsureFile(string directory, string defaultPath)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "decision-models.json");
        if (!File.Exists(path))
        {
            try { File.Copy(defaultPath, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        return path;
    }

    public static Task<IReadOnlySet<string>> LoadOrCreateAsync(string directory, string defaultPath, CancellationToken token = default) =>
        LoadAsync(EnsureFile(directory, defaultPath), token);

    public static async Task<IReadOnlySet<string>> LoadAsync(string path, CancellationToken token = default)
    {
        await using var stream = File.OpenRead(path);
        var names = await JsonSerializer.DeserializeAsync<string[]>(stream, cancellationToken: token)
            ?? throw new InvalidDataException("决策模型清单不能为空。");
        if (names.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("决策模型清单包含空名称。");
        return new HashSet<string>(names.Select(name => name.Trim()), StringComparer.OrdinalIgnoreCase);
    }
}
