namespace LlamaManager.Domain;

public sealed class ModelProfile
{
    public string ModelPath { get; set; } = "";
    public string Name { get; set; } = "";
    public int? ContextSize { get; set; }
    public int? GpuLayers { get; set; }
    public string? Device { get; set; }
    public string? DsparkDraftModelPath { get; set; }
}
