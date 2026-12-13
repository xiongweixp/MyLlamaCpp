using System.ComponentModel;

namespace LlamaManager.Infrastructure;

public sealed class FastFlowLmModel(string nativeName, string path, long sizeBytes, bool hasConfig, bool hasTokenizer) : INotifyPropertyChanged
{
    public bool IsDecisionModel { get; set; }
    public bool IsEmbeddingModel { get; set; }
    public bool IsGenerationModel => !IsDecisionModel && !IsEmbeddingModel;
    private string? configuredName;
    private bool editingNameActive;
    private string runtimeState = "服务未运行";
    public string NativeName { get; } = nativeName;
    public string Name => configuredName ?? NativeName;
    public string Path { get; } = path;
    public long SizeBytes { get; } = sizeBytes;
    public bool HasConfig { get; } = hasConfig;
    public bool HasTokenizer { get; } = hasTokenizer;
    public string EditingName { get; set; } = nativeName;
    public bool EditingNameActive
    {
        get => editingNameActive;
        set { if (editingNameActive == value) return; editingNameActive = value; OnChanged(nameof(EditingNameActive)); OnChanged(nameof(EditNameGlyph)); OnChanged(nameof(EditNameLabel)); }
    }
    public string EditNameGlyph => editingNameActive ? "\uE73E" : "\uE70F";
    public string EditNameLabel => editingNameActive ? "保存显示名称" : "修改显示名称";
    public string RuntimeState
    {
        get => runtimeState;
        set
        {
            if (runtimeState == value) return;
            runtimeState = value;
            foreach (var name in new[] { nameof(RuntimeState), nameof(CanToggle), nameof(IsBusy), nameof(ActionLabel), nameof(ActionGlyph) }) OnChanged(name);
        }
    }
    public bool CanToggle => runtimeState is "未加载" or "已加载";
    public bool IsBusy => runtimeState is "加载中" or "卸载中";
    public string ActionLabel => runtimeState == "已加载" ? "卸载模型" : runtimeState == "未加载" ? "加载模型" : runtimeState;
    public string ActionGlyph => runtimeState == "已加载" ? "\u23CF" : "\u25B6";
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    public void SetName(string name) { configuredName = name; EditingName = name; OnChanged(nameof(Name)); OnChanged(nameof(EditingName)); }
    public string SizeDisplay => $"{SizeBytes / 1073741824d:F2} GB";
    public string Details => HasConfig && HasTokenizer ? "已发现配置和 tokenizer" : "缺少配置或 tokenizer";
}

public sealed class FastFlowLmModelLibrary
{
    public Task<IReadOnlyList<FastFlowLmModel>> ScanAsync(string directory, CancellationToken token = default) =>
        Task.Run<IReadOnlyList<FastFlowLmModel>>(() =>
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var candidates = new List<(DirectoryInfo Model, DirectoryInfo Weights)>();
            foreach (var path in Directory.EnumerateFiles(directory, "model.q4nx", options))
            {
                token.ThrowIfCancellationRequested();
                var weights = new FileInfo(path).Directory!;
                var model = weights.Parent != null && weights.Parent.Name.Equals("snapshots", StringComparison.OrdinalIgnoreCase)
                    ? weights.Parent.Parent ?? weights : weights;
                candidates.Add((model, weights));
            }
            var models = new List<FastFlowLmModel>();
            foreach (var group in candidates.GroupBy(c => c.Model.FullName, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var candidate = group.OrderByDescending(c => c.Weights.Name.Equals("master", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(c => c.Weights.FullName, StringComparer.OrdinalIgnoreCase).First();
                var folder = candidate.Weights;
                bool config = File.Exists(System.IO.Path.Combine(folder.FullName, "config.json"));
                bool tokenizer = File.Exists(System.IO.Path.Combine(folder.FullName, "tokenizer.json")) ||
                    File.Exists(System.IO.Path.Combine(folder.FullName, "tokenizer.model"));
                long size = folder.EnumerateFiles("*.q4nx").Sum(file => file.Length);
                models.Add(new FastFlowLmModel(candidate.Model.Name, candidate.Model.FullName, size, config, tokenizer) { IsEmbeddingModel = EmbeddingModelDetector.FromDirectory(folder.FullName, candidate.Model.Name) });
            }
            return models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        }, token);
}
