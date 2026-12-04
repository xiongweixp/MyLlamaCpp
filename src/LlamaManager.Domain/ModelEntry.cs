using System.ComponentModel;

namespace LlamaManager.Domain;

public sealed record ModelEntry(string Name, string Path, long SizeBytes, bool IsComplete, bool HasProjector,
    string? DsparkDraftModelPath = null, bool DsparkAmbiguous = false) : INotifyPropertyChanged
{
    private string runtimeState = "服务未运行";
    private bool isUnloading;
    public int UnloadAttempt { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string RuntimeState
    {
        get => runtimeState;
        set
        {
            if (runtimeState == value) return;
            runtimeState = value;
            foreach (var name in new[] { nameof(RuntimeState), nameof(ActionGlyph), nameof(ActionLabel), nameof(CanToggle), nameof(IsLoading), nameof(IsBusy), nameof(ProgressState) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
    public bool IsLoading => runtimeState == "加载中";
    public bool IsUnloading
    {
        get => isUnloading;
        set
        {
            if (isUnloading == value) return;
            isUnloading = value;
            foreach (var name in new[] { nameof(IsUnloading), nameof(IsBusy), nameof(ProgressState), nameof(CanToggle) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
    public bool IsBusy => IsLoading || IsUnloading;
    public string ProgressState => IsUnloading ? "卸载中" : "加载中";
    public string ActionGlyph => runtimeState is "已加载" or "休眠中" ? "\u23CF" : "\u25B6";
    public string ActionLabel => runtimeState switch { "已加载" or "休眠中" => "卸载模型", "未加载" or "加载失败" => "加载模型", _ => runtimeState };
    public bool CanToggle => !IsUnloading && IsComplete && (runtimeState is "未加载" or "加载失败" or "已加载" or "休眠中");
    public string SizeDisplay => $"{SizeBytes / 1073741824d:F2} GB";
    public string Description => $"{SizeBytes / 1073741824d:F2} GB · {(IsComplete ? "完整" : "分片不完整")}{(HasProjector ? " · 含投影文件" : "")}";
}
