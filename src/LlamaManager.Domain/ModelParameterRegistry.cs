using System.Globalization;
using System.Text;

namespace LlamaManager.Domain;

public sealed record IntegerModelParameter(
    string Key, string Label, string CliFlag, string EnvironmentVariable,
    int Minimum, int Maximum, int InheritValue, Func<ModelProfile, int?> GetValue)
{
    public int? ParseInput(double value)
    {
        if (!double.IsFinite(value) || value != Math.Truncate(value) ||
            (value != InheritValue && (value < Minimum || value > Maximum)))
            throw new InvalidDataException($"{Label}必须是 {Minimum} 至 {Maximum} 的整数，或使用 {InheritValue} 继承默认值。");
        return value == InheritValue ? null : (int)value;
    }

    public void Validate(ModelProfile profile)
    {
        if (GetValue(profile) is int value && (value < Minimum || value > Maximum))
            throw new InvalidDataException($"{Label}必须在 {Minimum} 至 {Maximum} 之间。");
    }
}

public static class ModelParameterRegistry
{
    public static readonly IntegerModelParameter Context = new("ctx-size", "上下文长度", "--ctx-size", "LLAMA_ARG_CTX_SIZE", 1, 1048576, 0, p => p.ContextSize);
    public static readonly IntegerModelParameter GpuLayers = new("n-gpu-layers", "GPU 层数", "--n-gpu-layers", "LLAMA_ARG_N_GPU_LAYERS", 0, 999, -1, p => p.GpuLayers);
    public static readonly IntegerModelParameter Parallel = new("parallel", "并行槽位数", "--parallel", "LLAMA_ARG_N_PARALLEL", 1, 1024, 0, p => p.ParallelSlots);
    public static readonly IntegerModelParameter Batch = new("batch-size", "逻辑批次大小", "--batch-size", "LLAMA_ARG_BATCH", 1, 1048576, 0, p => p.BatchSize);
    public static readonly IntegerModelParameter MicroBatch = new("ubatch-size", "物理批次大小", "--ubatch-size", "LLAMA_ARG_UBATCH", 1, 1048576, 0, p => p.MicroBatchSize);
    public static IReadOnlyList<IntegerModelParameter> All { get; } = Array.AsReadOnly(new[] { Context, GpuLayers, Parallel, Batch, MicroBatch });

    public static void Validate(ModelProfile profile)
    {
        foreach (var parameter in All) parameter.Validate(profile);
        if (profile.BatchSize is int batch && profile.MicroBatchSize is int microBatch && microBatch > batch)
            throw new InvalidDataException("物理批次大小不能大于逻辑批次大小。");
    }

    public static void AppendPreset(StringBuilder output, ModelProfile profile)
    {
        Validate(profile);
        foreach (var parameter in All)
            if (parameter.GetValue(profile) is int value)
                output.Append(parameter.Key).Append(" = ").Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }
}
