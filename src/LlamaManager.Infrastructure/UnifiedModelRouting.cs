namespace LlamaManager.Infrastructure;

public enum ModelBackend { Gpu, Npu, IntelNpu }

public static class UnifiedModelRouting
{
    private static readonly string[] StartLuxModels =
    [
        "StartLux-Decision-v1.1-4B-Instant-GGUF",
        "StartLux-Decision-v1.1-9B-Instant-GGUF"
    ];

    public static string? GetStartLuxModel(string? model, IReadOnlyDictionary<string, string> gpuNativeNames)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var nativeName = gpuNativeNames.TryGetValue(model, out var native) ? native : model;
        return StartLuxModels.FirstOrDefault(name => string.Equals(name, nativeName, StringComparison.OrdinalIgnoreCase));
    }

    public static FastFlowLmModelMapping ResolveDecisionModel(string? model, IEnumerable<FastFlowLmModelMapping> models, IReadOnlySet<string>? loadedTags = null)
    {
        var decisions = models.Where(item => item.IsDecision).ToArray();
        if (!string.IsNullOrWhiteSpace(model))
            return decisions.FirstOrDefault(item => string.Equals(item.Name, model, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Tag, model, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("未找到指定的 FLM 决策模型。");
        if (decisions.Length == 1) return decisions[0];
        if (decisions.Length > 1)
        {
            var loaded = decisions.Where(item => loadedTags?.Contains(item.Tag) == true).ToArray();
            if (loaded.Length == 1) return loaded[0];
            throw new InvalidDataException("存在多个决策模型，请在请求中指定 model。");
        }
        throw new KeyNotFoundException("未找到指定的 FLM 决策模型。");
    }

    public static ModelBackend Resolve(string? model, string path, IEnumerable<string> gpuModels, IEnumerable<FastFlowLmModelMapping> npuModels, IEnumerable<string>? intelModels = null)
    {
        if (string.Equals(path.TrimEnd('/'), "/v1/systemone", StringComparison.OrdinalIgnoreCase))
            return ModelBackend.Npu;
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidDataException("请求必须指定模型名称。");

        bool gpu = gpuModels.Any(name => string.Equals(name, model, StringComparison.OrdinalIgnoreCase));
        bool npu = npuModels.Any(entry => string.Equals(entry.Name, model, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry.Tag, model, StringComparison.OrdinalIgnoreCase));
        bool intel = intelModels?.Any(name => string.Equals(name, model, StringComparison.OrdinalIgnoreCase)) == true;
        if ((gpu ? 1 : 0) + (npu ? 1 : 0) + (intel ? 1 : 0) > 1) throw new InvalidDataException("不同引擎的模型名称冲突，请修改模型名称。");
        if (!gpu && !npu && !intel) throw new KeyNotFoundException("未找到指定的模型。");
        return gpu ? ModelBackend.Gpu : npu ? ModelBackend.Npu : ModelBackend.IntelNpu;
    }
}
