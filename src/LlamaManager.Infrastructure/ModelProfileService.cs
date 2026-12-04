using System.Text;
using System.Text.Json;
using LlamaManager.Domain;

namespace LlamaManager.Infrastructure;

public sealed class ModelProfileService(string directory)
{
    private readonly string path = Path.Combine(directory, "model-profiles.json");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public async Task<IReadOnlyList<ModelProfile>> LoadAsync(CancellationToken token = default)
    {
        await Gate.WaitAsync(token);
        try { return await LoadCoreAsync(token); }
        finally { Gate.Release(); }
    }

    public async Task<string> EnsureFileAsync(CancellationToken token = default)
    {
        await Gate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(path))
            {
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, true);
                await JsonSerializer.SerializeAsync(stream, Array.Empty<ModelProfile>(), Options, token);
            }
            return path;
        }
        finally { Gate.Release(); }
    }

    private async Task<List<ModelProfile>> LoadCoreAsync(CancellationToken token)
    {
        if (!File.Exists(path)) return [];
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<List<ModelProfile>>(stream, Options, token)
            ?? throw new InvalidDataException("模型配置文件为空。");
    }

    public async Task SaveAsync(ModelProfile profile, CancellationToken token = default)
    {
        Validate(profile);
        await Gate.WaitAsync(token);
        string? temp = null;
        try
        {
            var profiles = await LoadCoreAsync(token);
            if (profiles.Any(p => !string.Equals(p.ModelPath, profile.ModelPath, StringComparison.OrdinalIgnoreCase) && string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("模型名称与其他配置重复。");
            profile.Device = profiles.FirstOrDefault(p => string.Equals(p.ModelPath, profile.ModelPath, StringComparison.OrdinalIgnoreCase))?.Device;
            profiles.RemoveAll(p => string.Equals(p.ModelPath, profile.ModelPath, StringComparison.OrdinalIgnoreCase));
            if (profile.ContextSize.HasValue || profile.GpuLayers.HasValue || !string.IsNullOrWhiteSpace(profile.Device) || !string.IsNullOrWhiteSpace(profile.DsparkDraftModelPath)) profiles.Add(profile);
            Directory.CreateDirectory(directory);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(stream, profiles, Options, token);
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            temp = null;
        }
        finally { if (temp != null && File.Exists(temp)) File.Delete(temp); Gate.Release(); }
    }

    public static string RenderPreset(IEnumerable<ModelProfile> profiles, AppSettings settings)
    {
        var list = profiles.ToArray();
        if (list.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new InvalidDataException("模型配置包含重复名称。");
        var result = new StringBuilder("[*]\n");
        if (settings.ContextSize > 0) result.Append("ctx-size = ").Append(settings.ContextSize).Append('\n');
        if (settings.GpuLayers is int defaultLayers) result.Append("n-gpu-layers = ").Append(defaultLayers).Append('\n');
        foreach (var profile in list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            Validate(profile);
            if (!File.Exists(profile.ModelPath)) throw new FileNotFoundException("模型配置中的文件不存在，请重新选择模型。", profile.ModelPath);
            result.Append('\n').Append('[').Append(profile.Name).Append("]\nmodel = ").Append(profile.ModelPath).Append('\n');
            if (profile.ContextSize is int context) result.Append("ctx-size = ").Append(context).Append('\n');
            if (profile.GpuLayers is int layers) result.Append("n-gpu-layers = ").Append(layers).Append('\n');
            if (!string.IsNullOrWhiteSpace(profile.DsparkDraftModelPath))
            {
                if (!File.Exists(profile.DsparkDraftModelPath)) throw new FileNotFoundException("Dspark 草稿模型不存在，请重新选择。", profile.DsparkDraftModelPath);
                result.Append("spec-type = draft-dspark\nspec-draft-model = ").Append(profile.DsparkDraftModelPath).Append('\n');
            }
            var projectors = Directory.GetFiles(Path.GetDirectoryName(profile.ModelPath)!, "mmproj*.gguf");
            if (projectors.Length == 1)
            {
                if (projectors[0].Any(c => c is '\r' or '\n' or '\0')) throw new InvalidDataException("投影文件路径无效。");
                result.Append("mmproj = ").Append(projectors[0]).Append('\n');
            }
        }
        return result.ToString();
    }

    private static void Validate(ModelProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '#', ';', '=', '[', ']']) >= 0 || profile.Name.Any(char.IsControl))
            throw new InvalidDataException("模型名称无效，无法生成预设。");
        if (!Path.IsPathFullyQualified(profile.ModelPath) || profile.ModelPath.Any(c => c is '\r' or '\n' or '\0')) throw new InvalidDataException("模型路径无效。");
        if (profile.ContextSize is < 1 or > 1048576 || profile.GpuLayers is < 0 or > 999) throw new InvalidDataException("模型参数超出范围。");
        if (!string.IsNullOrWhiteSpace(profile.DsparkDraftModelPath) &&
            (!Path.IsPathFullyQualified(profile.DsparkDraftModelPath) ||
             !string.Equals(Path.GetExtension(profile.DsparkDraftModelPath), ".gguf", StringComparison.OrdinalIgnoreCase) ||
             profile.DsparkDraftModelPath.Any(c => c is '\r' or '\n' or '\0') ||
             string.Equals(Path.GetFullPath(profile.DsparkDraftModelPath), Path.GetFullPath(profile.ModelPath), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("请选择与主模型不同的 GGUF 草稿模型。");
    }
}
