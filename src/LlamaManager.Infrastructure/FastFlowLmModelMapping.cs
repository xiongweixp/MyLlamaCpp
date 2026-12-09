using System.Text.Json;
using LlamaManager.Domain;

namespace LlamaManager.Infrastructure;

public sealed record FastFlowLmModelMapping(string Name, string Tag, string Path, bool IsDecision = false);

public static class FastFlowLmModelMappings
{
    public static async Task<IReadOnlyList<FastFlowLmModelMapping>> LoadAsync(AppSettings settings, CancellationToken token = default)
    {
        var catalogPath = Path.Combine(Path.GetDirectoryName(settings.FastFlowLmExePath)!, "model_list.json");
        await using var stream = File.OpenRead(catalogPath);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        var catalog = new Dictionary<string, List<(string Tag, bool SingleTurn, bool IsDecision)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in document.RootElement.GetProperty("models").EnumerateObject())
        foreach (var variant in family.Value.EnumerateObject())
        {
            if (!variant.Value.TryGetProperty("name", out var value) || value.GetString() is not string directory) continue;
            if (!catalog.TryGetValue(directory, out var tags)) catalog[directory] = tags = new();
            bool singleTurn = variant.Value.TryGetProperty("label", out var labels) && labels.ValueKind == JsonValueKind.Array && labels.EnumerateArray().Any(label => label.ValueKind == JsonValueKind.String && label.GetString() == "single-turn");
            bool isDecision = labels.ValueKind == JsonValueKind.Array && labels.EnumerateArray().Any(label => label.ValueKind == JsonValueKind.String && label.GetString() == "decision");
            tags.Add((family.Name + ":" + variant.Name, singleTurn, isDecision));
        }
        var models = await new FastFlowLmModelLibrary().ScanAsync(settings.FastFlowLmModelsDirectory, token);
        var mappings = new List<FastFlowLmModelMapping>();
        foreach (var model in models)
        {
            if (!catalog.TryGetValue(model.NativeName, out var tags)) continue;
            var normalTags = tags.Where(t => !t.SingleTurn).Select(t => t.Tag).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var allTags = tags.Select(t => t.Tag).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var candidates = normalTags.Length > 0 ? normalTags : allTags;
            if (candidates.Length != 1) continue;
            string? saved = settings.FastFlowLmModelNames?.FirstOrDefault(pair => string.Equals(pair.Key, model.Path, StringComparison.OrdinalIgnoreCase)).Value;
            mappings.Add(new(string.IsNullOrWhiteSpace(saved) ? model.NativeName : saved, candidates[0], model.Path,
                tags.First(tag => string.Equals(tag.Tag, candidates[0], StringComparison.OrdinalIgnoreCase)).IsDecision));
        }
        if (mappings.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) ||
            mappings.Any(m => mappings.Any(other => other.Path != m.Path && string.Equals(other.Tag, m.Name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("NPU 模型名称存在冲突，请修改显示名称。");
        return mappings;
    }
}
