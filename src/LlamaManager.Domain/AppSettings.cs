namespace LlamaManager.Domain;

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public string ServerExePath { get; set; } = "";
    public string ModelsDirectory { get; set; } = "";
    public string FastFlowLmExePath { get; set; } = "";
    public string FastFlowLmModelsDirectory { get; set; } = "";
    public int FastFlowLmPort { get; set; } = 52625;
    public int FastFlowLmContextSize { get; set; }
    public string FastFlowLmPowerMode { get; set; } = "performance";
    public int FastFlowLmIdleShutdownSeconds { get; set; } = 360;
    public int FastFlowLmQueueLength { get; set; } = 10;
    public int FastFlowLmSocketCount { get; set; } = 10;
    public Dictionary<string, FastFlowLmModelSettings> FastFlowLmModelSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> FastFlowLmModelNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Port { get; set; } = 9931;
    public int MaxLoadedModels { get; set; } = 2;
    public int IdleSleepSeconds { get; set; } = 180;
    public int IdleUnloadSeconds { get; set; } = 360;
    public int ContextSize { get; set; } = 0;
    public int? GpuLayers { get; set; }
    public bool EnableSyclMultiGpu { get; set; }
    public string SyclMultiGpuServerPath { get; set; } = "";
    public bool EnableCudaMultiGpu { get; set; }
    public string CudaMultiGpuServerPath { get; set; } = "";
    public bool MinimizeToTray { get; set; } = true;
    public bool StartServerWithApp { get; set; }
}

public sealed class FastFlowLmModelSettings
{
    public int ContextSize { get; set; }
    public int PrefillChunkLength { get; set; }
}
