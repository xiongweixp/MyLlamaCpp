using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using LlamaManager.Domain;
using LlamaManager.Interop;

namespace LlamaManager.Infrastructure;

public sealed class IntelOvmsController : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient client = new(new HttpClientHandler { UseProxy = false });
    private readonly string dataDirectory;
    private Process? process;
    private ProcessJob? job;
    private AppSettings? settings;
    private string? activeModel;
    private string? failedModel;
    private string? sessionDirectory;
    private readonly Dictionary<string, string> modelGraphs = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool graphLoaded;
    private volatile bool stopping;
    public IntelOvmsController(string dataDirectory) => this.dataDirectory = dataDirectory;
    public bool IsRunning => settings != null && process is { HasExited: false };
    public string? ActiveModel => activeModel;
    public int BackendPort { get; private set; }
    public int? ProcessId => process is { HasExited: false } running ? running.Id : null;
    public string? CurrentLogPath => null;
    public event Action<string>? LogLine;
    public event Action? UnexpectedExit;

    public async Task UpdateModelNamesAsync(IReadOnlyDictionary<string, string> names, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (settings == null) return;
            var updated = new Dictionary<string, string>(names, StringComparer.OrdinalIgnoreCase);
            _ = ApplyModelNames(ScanModels(settings.IntelNpuModelsDirectory), updated);
            settings.IntelOvmsModelNames = updated;
        }
        finally { gate.Release(); }
    }

    public static IReadOnlyList<ModelEntry> ApplyModelNames(IReadOnlyList<ModelEntry> models, IReadOnlyDictionary<string, string>? names)
    {
        foreach (var model in models)
        {
            var saved = names?.FirstOrDefault(pair => string.Equals(pair.Key, model.Path, StringComparison.OrdinalIgnoreCase)).Value;
            if (!string.IsNullOrWhiteSpace(saved)) model.SetName(saved);
        }
        if (models.GroupBy(model => model.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new InvalidDataException("Intel NPU 模型名称重复，请修改显示名称。");
        return models;
    }

    private IReadOnlyList<ModelEntry> ConfiguredModels() => ApplyModelNames(ScanModels(settings!.IntelNpuModelsDirectory), settings.IntelOvmsModelNames);

    public string GetBackendName(string name) => ConfiguredModels().FirstOrDefault(model => string.Equals(model.Name, name, StringComparison.OrdinalIgnoreCase))?.NativeName
        ?? throw new KeyNotFoundException("未找到 Intel NPU 模型：" + name);

    public async Task UpdateModelSettingsAsync(string modelPath, IntelOvmsModelSettings profile, CancellationToken token = default)
    {
        if (!Path.IsPathFullyQualified(modelPath)) throw new ArgumentException("模型路径必须为绝对路径。", nameof(modelPath));
        profile.Validate();
        await gate.WaitAsync(token);
        try
        {
            if (settings == null) return;
            settings.IntelOvmsModelSettings ??= new(StringComparer.OrdinalIgnoreCase);
            var existing = settings.IntelOvmsModelSettings.Keys.FirstOrDefault(path => string.Equals(path, modelPath, StringComparison.OrdinalIgnoreCase));
            if (existing != null) settings.IntelOvmsModelSettings.Remove(existing);
            settings.IntelOvmsModelSettings[modelPath] = profile;
            modelGraphs.Remove(modelPath);
        }
        finally { gate.Release(); }
    }

    public static IReadOnlyList<ModelEntry> ScanModels(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        var dirs = Directory.EnumerateDirectories(directory).Prepend(directory);
        var result = new List<ModelEntry>();
        foreach (var path in dirs)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            string[] graphs = ["openvino_model.xml", "openvino_language_model.xml"];
            if (!graphs.Any(graph => File.Exists(Path.Combine(path, graph)) && File.Exists(Path.ChangeExtension(Path.Combine(path, graph), ".bin")))) continue;
            if (!File.Exists(Path.Combine(path, "config.json"))) continue;
            long size = Directory.EnumerateFiles(path, "*.bin").Sum(f => new FileInfo(f).Length);
            result.Add(new ModelEntry(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), path, size, true, File.Exists(Path.Combine(path, "openvino_vision_embeddings_model.xml"))) { IsEmbeddingModel = IsEmbeddingModel(path) });
        }
        if (result.GroupBy(m => m.NativeName, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) throw new InvalidDataException("Intel NPU 模型目录名称重复。");
        return result.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool IsEmbeddingModel(string path)
    {
        if (Directory.EnumerateDirectories(path, "*_Pooling").Any(folder => File.Exists(Path.Combine(folder, "config.json")))) return true;
        var modules = Path.Combine(path, "modules.json");
        if (File.Exists(modules))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(modules));
            if (document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.EnumerateArray().Any(item => item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString()!.EndsWith(".Pooling", StringComparison.OrdinalIgnoreCase))) return true;
        }
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).Contains("embedding", StringComparison.OrdinalIgnoreCase);
    }

    private static string? EmbeddingPooling(string path)
    {
        var file = Directory.EnumerateDirectories(path, "*_Pooling").Select(folder => Path.Combine(folder, "config.json")).FirstOrDefault(File.Exists);
        if (file == null) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var root = document.RootElement;
        foreach (var (property, value) in new[] { ("pooling_mode_lasttoken", "LAST"), ("pooling_mode_mean_tokens", "MEAN"), ("pooling_mode_cls_token", "CLS") })
            if (root.TryGetProperty(property, out var enabled) && enabled.ValueKind == JsonValueKind.True) return value;
        throw new InvalidDataException("不支持此嵌入模型的 pooling 配置，请使用 LAST、MEAN 或 CLS。");
    }

    public async Task StartAsync(AppSettings configuration, CancellationToken token = default, bool internalOnly = true, bool intelNpu = true)
    {
        await gate.WaitAsync(token);
        try
        {
            if (IsRunning) return;
            if (!File.Exists(configuration.IntelNpuServerExePath) || !string.Equals(Path.GetFileName(configuration.IntelNpuServerExePath), "ovms.exe", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(configuration.IntelNpuModelsDirectory)) throw new InvalidOperationException("请在 Intel NPU 设置中重新选择 ovms.exe 和 OpenVINO 模型目录。");
            if (configuration.IntelOvmsIdleUnloadSeconds is < 0 or > 86400) throw new InvalidOperationException("Intel NPU 空闲卸载时间无效。");
            Directory.CreateDirectory(dataDirectory);
            sessionDirectory = Path.Combine(dataDirectory, "session-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sessionDirectory);
            settings = configuration;
            await WriteConfigurationAsync(null, token);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(); BackendPort = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
            var info = new ProcessStartInfo(configuration.IntelNpuServerExePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(configuration.IntelNpuServerExePath)! };
            foreach (var arg in new[] { "--rest_port", BackendPort.ToString(), "--rest_bind_address", "127.0.0.1", "--config_path", Path.Combine(sessionDirectory, "config.json"), "--idle_unload_timeout_seconds", configuration.IntelOvmsIdleUnloadSeconds.ToString(), "--metrics_enable", "--cache_dir", Path.Combine(dataDirectory, "cache") }) info.ArgumentList.Add(arg);
            var p = new Process { StartInfo = info, EnableRaisingEvents = true };
            var j = new ProcessJob();
            try
            {
                if (!p.Start()) throw new InvalidOperationException("无法启动 OVMS。");
                try { j.Assign(p); } catch { p.Kill(true); throw; }
                process = p; job = j; stopping = false;
                p.Exited += (_, _) => { if (!stopping && ReferenceEquals(process, p)) { failedModel = activeModel; activeModel = null; UnexpectedExit?.Invoke(); } };
                _ = ReadLinesAsync(p.StandardOutput); _ = ReadLinesAsync(p.StandardError);
                await WaitForCatalogAsync(null, false, token);
            }
            catch { await StopProcessAsync(); j.Dispose(); p.Dispose(); settings = null; throw; }
        }
        catch { if (process == null) { await StopProcessAsync(); settings = null; } throw; }
        finally { gate.Release(); }
    }

    public JsonObject GetCatalog()
    {
        var data = new JsonArray();
        if (settings != null)
            foreach (var model in ConfiguredModels())
                data.Add(new JsonObject { ["id"] = model.Name, ["object"] = "model", ["type"] = model.IsEmbeddingModel ? "embedding" : "llm", ["status"] = new JsonObject { ["value"] = string.Equals(activeModel, model.NativeName, StringComparison.OrdinalIgnoreCase) && process is { HasExited: false } ? (settings.IntelOvmsIdleUnloadSeconds > 0 && !graphLoaded ? "sleeping" : "loaded") : string.Equals(failedModel, model.NativeName, StringComparison.OrdinalIgnoreCase) ? "failed" : "unloaded" } });
        return new JsonObject { ["object"] = "list", ["data"] = data };
    }

    public async Task CheckHealthAsync(CancellationToken token = default)
    {
        if (settings == null) throw new InvalidOperationException("Intel NPU 未配置。");
        if (process == null || process.HasExited) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await client.GetAsync($"http://127.0.0.1:{BackendPort}/v1/models", timeout.Token);
        response.EnsureSuccessStatusCode();
        var observedModel = activeModel;
        if (observedModel != null)
        {
            var metrics = await client.GetStringAsync($"http://127.0.0.1:{BackendPort}/metrics", timeout.Token);
            var nameLabel = "name=\"" + observedModel.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
            foreach (var line in metrics.Split('\n'))
                if (line.StartsWith("ovms_graph_loaded{", StringComparison.Ordinal) && line.Contains(nameLabel, StringComparison.Ordinal) && line.TrimEnd().EndsWith(" 0", StringComparison.Ordinal)) { if (activeModel == observedModel) graphLoaded = false; break; }
                else if (line.StartsWith("ovms_graph_loaded{", StringComparison.Ordinal) && line.Contains(nameLabel, StringComparison.Ordinal) && line.TrimEnd().EndsWith(" 1", StringComparison.Ordinal)) { if (activeModel == observedModel) graphLoaded = true; break; }
        }
    }

    public async Task SetModelLoadedAsync(string name, bool load, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (!IsRunning) throw new InvalidOperationException("Intel NPU 服务未运行。");
            var model = ConfiguredModels().FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException("未找到 Intel NPU 模型：" + name);
            if (!load) { if (string.Equals(activeModel, model.NativeName, StringComparison.OrdinalIgnoreCase)) await RemoveActiveModelAsync(token); return; }
            if (string.Equals(activeModel, model.NativeName, StringComparison.OrdinalIgnoreCase)) return;
            if (activeModel != null) await RemoveActiveModelAsync(token);
            failedModel = null;
            try
            {
                var graphDirectory = await CreateModelGraphAsync(model, settings!, token);
                var backendName = model.NativeName;
                await WriteConfigurationAsync((backendName, graphDirectory, model.IsEmbeddingModel), token);
                await WaitForCatalogAsync(backendName, true, token);
                activeModel = model.NativeName;
                graphLoaded = model.IsEmbeddingModel || settings!.IntelOvmsIdleUnloadSeconds == 0;
            }
            catch { failedModel = model.NativeName; await WriteConfigurationAsync(null, CancellationToken.None); throw; }
        }
        finally { gate.Release(); }
    }

    private async Task RemoveActiveModelAsync(CancellationToken token)
    {
        var previous = activeModel;
        await WriteConfigurationAsync(null, token);
        if (previous != null) await WaitForCatalogAsync(previous, false, token);
        activeModel = null;
        graphLoaded = false;
    }

    private async Task WaitForCatalogAsync(string? name, bool present, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (process == null || process.HasExited) throw new InvalidOperationException("OVMS 服务意外退出。");
            try
            {
                using var response = await client.GetAsync($"http://127.0.0.1:{BackendPort}/v1/models", timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadFromJsonAsync<JsonObject>(timeout.Token);
                    if (json?["data"] is JsonArray data && (name == null || data.Any(item => string.Equals(item?["id"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)) == present)) return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(500, timeout.Token);
        }
    }

    private async Task ReadLinesAsync(StreamReader reader)
    {
        try { while (await reader.ReadLineAsync() is { } line) LogLine?.Invoke(line); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private async Task<string> CreateModelGraphAsync(ModelEntry model, AppSettings configuration, CancellationToken token)
    {
        if (modelGraphs.TryGetValue(model.Path, out var existing)) return existing;
        var profile = configuration.IntelOvmsModelSettings?.FirstOrDefault(pair => string.Equals(pair.Key, model.Path, StringComparison.OrdinalIgnoreCase)).Value;
        profile?.Validate();
        int inputLength = profile?.InputLength ?? configuration.IntelNpuContextSize;
        var graphDirectory = Path.Combine(sessionDirectory!, "graph-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(graphDirectory);
        var info = new ProcessStartInfo(configuration.IntelNpuServerExePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(configuration.IntelNpuServerExePath)! };
        foreach (var arg in new[] { "--configure", "--model_path", graphDirectory, "--task", model.IsEmbeddingModel ? "embeddings" : "text_generation", "--target_device", "NPU" }) info.ArgumentList.Add(arg);
        if (model.IsEmbeddingModel)
        {
            var pooling = profile?.Pooling ?? EmbeddingPooling(model.Path);
            if (pooling != null) { info.ArgumentList.Add("--pooling"); info.ArgumentList.Add(pooling); }
            info.ArgumentList.Add("--max_length"); info.ArgumentList.Add((inputLength > 0 ? inputLength : 512).ToString());
            if (profile?.Truncate is bool truncate) { info.ArgumentList.Add("--truncate"); info.ArgumentList.Add(truncate ? "true" : "false"); }
            info.ArgumentList.Add("--max_batch_size"); info.ArgumentList.Add("1");
        }
        else
        {
            foreach (var arg in new[] { "--pipeline_type", model.HasProjector ? "VLM" : "LM", "--enable_prefix_caching", "false" }) info.ArgumentList.Add(arg);
            if (inputLength > 0) { info.ArgumentList.Add("--max_prompt_len"); info.ArgumentList.Add(inputLength.ToString()); }
        }
        using var configure = new Process { StartInfo = info };
        bool started = false;
        try
        {
            if (!configure.Start()) throw new InvalidOperationException("无法生成 OVMS 模型配置。");
            started = true;
            var stdout = configure.StandardOutput.ReadToEndAsync(token);
            var stderr = configure.StandardError.ReadToEndAsync(token);
            await configure.WaitForExitAsync(token);
            var output = (await stdout) + (await stderr);
            if (configure.ExitCode != 0) throw new InvalidOperationException("生成 OVMS 模型配置失败：" + output);
        }
        finally { if (started && !configure.HasExited) { try { configure.Kill(true); } catch (InvalidOperationException) { } } }
        var graphFile = Path.Combine(graphDirectory, "graph.pbtxt");
        var graph = await File.ReadAllTextAsync(graphFile, token);
        const string localPath = "models_path: \".\"";
        if (!graph.Contains(localPath, StringComparison.Ordinal)) throw new InvalidDataException("OVMS 生成的图配置格式不受支持。");
        graph = graph.Replace(localPath, "models_path: " + JsonSerializer.Serialize(model.Path.Replace('\\', '/')), StringComparison.Ordinal);
        await File.WriteAllTextAsync(graphFile, graph, token);
        modelGraphs[model.Path] = graphDirectory;
        return graphDirectory;
    }

    private async Task WriteConfigurationAsync((string Name, string Directory, bool IsEmbedding)? model, CancellationToken token)
    {
        var entries = new JsonArray();
        if (model is { } entry) entries.Add(new JsonObject { ["name"] = entry.Name, ["base_path"] = entry.Directory, ["group_name"] = entry.IsEmbedding ? "permanent" : "intel-npu" });
        var config = new JsonObject { ["model_config_list"] = new JsonArray(), ["mediapipe_config_list"] = entries };
        var path = Path.Combine(sessionDirectory!, "config.json");
        var temporary = Path.Combine(sessionDirectory!, "config-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, config.ToJsonString(), token);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task StopProcessAsync()
    {
        stopping = true;
        var p = process; process = null; activeModel = null;
        job?.Dispose(); job = null;
        if (p != null) { if (!p.HasExited) await p.WaitForExitAsync(); p.Dispose(); }
        BackendPort = 0;
        graphLoaded = false;
        modelGraphs.Clear();
        if (sessionDirectory != null)
        {
            try { Directory.Delete(sessionDirectory, recursive: true); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            sessionDirectory = null;
        }
    }

    public async Task UnloadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try { if (IsRunning && activeModel != null) await RemoveActiveModelAsync(token); }
        finally { gate.Release(); }
    }

    public async Task StopAsync(CancellationToken token = default, bool force = false)
    {
        await gate.WaitAsync(token);
        try { await StopProcessAsync(); settings = null; }
        finally { gate.Release(); }
    }
    public void Dispose() { stopping = true; job?.Dispose(); process?.Dispose(); client.Dispose(); }
}
