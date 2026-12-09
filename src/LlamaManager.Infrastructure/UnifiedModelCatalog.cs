using System.Text.Json.Nodes;

namespace LlamaManager.Infrastructure;

public static class UnifiedModelCatalog
{
    public static JsonObject Merge(JsonObject gpuResponse, IEnumerable<FastFlowLmModelMapping> npuModels, IReadOnlySet<string>? loadedNpuTags = null,
        IReadOnlySet<string>? decisionModels = null, IReadOnlyDictionary<string, string>? gpuNativeNames = null)
    {
        if (gpuResponse["data"] is not JsonArray)
            throw new InvalidDataException("GPU 模型列表格式无效。");

        var result = (JsonObject)gpuResponse.DeepClone();
        var entries = (JsonArray)result["data"]!;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries)
        {
            if (item is not JsonObject model || model["id"] is not JsonValue id || !id.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("GPU 模型列表包含无效名称。");
            if (!names.Add(name)) throw new InvalidDataException("GPU 模型名称重复。");
            var nativeName = gpuNativeNames != null && gpuNativeNames.TryGetValue(name, out var native) ? native : name;
            var existingType = model["type"] is JsonValue existing && existing.TryGetValue<string>(out var value) ? value : null;
            model["type"] = GetModelType(nativeName, decisionModels, existingType);
        }

        foreach (var model in npuModels)
        {
            if (string.IsNullOrWhiteSpace(model.Name) || names.Contains(model.Tag) || !names.Add(model.Name))
                throw new InvalidDataException("GPU 和 NPU 模型名称重复，请修改模型名称。");
            var nativeName = Path.GetFileName(Path.TrimEndingDirectorySeparator(model.Path));
            entries.Add(new JsonObject { ["id"] = model.Name, ["object"] = "model", ["type"] = GetModelType(nativeName, decisionModels), ["owned_by"] = "fastflowlm", ["status"] = new JsonObject { ["value"] = loadedNpuTags == null ? "unknown" : loadedNpuTags.Contains(model.Tag) ? "loaded" : "unloaded" } });
        }
        return result;
    }

    private static string GetModelType(string nativeName, IReadOnlySet<string>? decisionModels, string? existingType = null) =>
        decisionModels?.Contains(nativeName) == true ? "decision" :
        string.Equals(existingType, "embed", StringComparison.OrdinalIgnoreCase) ? "embed" : "llm";
}
