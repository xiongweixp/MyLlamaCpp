using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using LlamaManager.Domain;
using LlamaManager.Interop;

namespace LlamaManager.Infrastructure;

public sealed class ServerController : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient client = new(new HttpClientHandler { UseProxy = false });
    private readonly string dataDirectory;
    private string? sessionPreset;
    private string? sessionModelsDirectory;
    private IReadOnlyDictionary<string, string> activeModelNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string> activeNativeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<string> activeEmbeddingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public string GetActiveModelName(string path, string fallback) => activeModelNames.TryGetValue(path, out var name) ? name : fallback;
    public IReadOnlyDictionary<string, string> ActiveNativeNames => activeNativeNames;
    public IReadOnlySet<string> ActiveEmbeddingNames => activeEmbeddingNames;
    private Process? process;
    private ProcessJob? job;
    private ServerLogWriter? logWriter;
    private Task? stdoutReader;
    private Task? stderrReader;
    private CancellationTokenSource? idleMonitorCancellation;
    private Task? idleMonitor;
    private int port;
    public int BackendPort => port;
    private bool stopping;
    private readonly ConcurrentQueue<string> recentOutput = new();
    public event Action<string>? LogLine;
    public event Action? UnexpectedExit;
    public string? CurrentLogPath => logWriter?.CurrentPath;
    public bool IsRunning => process is { HasExited: false };

    public async Task CheckHealthAsync(CancellationToken token = default)
    {
        if (!IsRunning) throw new InvalidOperationException("服务未运行。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/health", timeout.Token);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyDictionary<string, string>> GetModelStatesAsync(CancellationToken token = default)
    {
        if (!IsRunning) throw new InvalidOperationException("服务未运行。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/models", timeout.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in json.RootElement.GetProperty("data").EnumerateArray())
        {
            var id = model.GetProperty("id").GetString();
            if (id == null) continue;
            var status = model.GetProperty("status");
            states[id] = status.TryGetProperty("failed", out var failed) && failed.ValueKind == JsonValueKind.True
                ? "failed" : status.GetProperty("value").GetString() ?? "unknown";
        }
        return states;
    }

    public async Task SetModelLoadedAsync(string name, bool load, CancellationToken token = default)
    {
        if (!IsRunning) throw new InvalidOperationException("服务未运行。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.PostAsJsonAsync($"http://127.0.0.1:{port}/models/{(load ? "load" : "unload")}", new { model = name }, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"服务返回 HTTP {(int)response.StatusCode}：{await response.Content.ReadAsStringAsync(timeout.Token)}");
    }

    public async Task<(int? Context, int? Slots)> GetModelPropertiesAsync(string name, CancellationToken token = default)
    {
        if (!IsRunning) throw new InvalidOperationException("服务未运行。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/props?model={Uri.EscapeDataString(name)}", timeout.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        var root = json.RootElement;
        int? context = root.TryGetProperty("default_generation_settings", out var generation) &&
            generation.ValueKind == JsonValueKind.Object && generation.TryGetProperty("n_ctx", out var ctx) && ctx.TryGetInt32(out var c) ? c : null;
        int? slots = root.TryGetProperty("total_slots", out var total) && total.TryGetInt32(out var n) ? n : null;
        return (context, slots);
    }

    public ServerController(string? dataDirectory = null)
    {
        this.dataDirectory = dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaManager");
    }

    public async Task StartAsync(AppSettings settings, CancellationToken token = default, bool internalOnly = false, bool intelNpu = false)
    {
        await gate.WaitAsync(token);
        try
        {
            if (IsRunning) return;
            recentOutput.Clear();
            job?.Dispose();
            job = null;
            if (process != null)
            {
                process.Exited -= OnExited;
                await FinishLogAsync();
                process.Dispose();
                process = null;
            }
            if (!File.Exists(settings.ServerExePath) || !Directory.Exists(settings.ModelsDirectory)) throw new InvalidOperationException("请先保存有效的服务程序和模型目录。");
            IReadOnlyList<ServerDeviceProbe.Device> gpus = Array.Empty<ServerDeviceProbe.Device>();
            try
            {
                bool multiGpu = settings.EnableSyclMultiGpu && string.Equals(settings.ServerExePath, settings.SyclMultiGpuServerPath, StringComparison.OrdinalIgnoreCase);
                bool cudaMultiGpu = settings.EnableCudaMultiGpu && string.Equals(settings.ServerExePath, settings.CudaMultiGpuServerPath, StringComparison.OrdinalIgnoreCase);
                var devices = await ServerDeviceProbe.ListAsync(settings.ServerExePath, token);
                if (intelNpu)
                {
                    var device = ServerDeviceProbe.SelectIntelNpu(devices) ?? throw new InvalidOperationException("未检测到 OpenVINO NPU 设备，请检查服务程序和 NPU 驱动。");
                    gpus = [device];
                }
                else gpus = ServerDeviceProbe.SelectDevices(devices, multiGpu, cudaMultiGpu);
                LogLine?.Invoke(gpus.Count == 0 ? "未检测到受支持的 GPU，使用服务程序默认设备。" : $"自动选择{(intelNpu ? " Intel NPU" : " GPU")}：{string.Join("；", gpus.Select(g => $"{g.Name} {g.Description}"))}。" + (gpus.Count > 1 ? " 已启用多 GPU 分层。" : ""));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !intelNpu) { LogLine?.Invoke("GPU 检测超时，使用服务程序默认设备。"); }
            catch (Exception ex) when (!intelNpu && ex is (InvalidOperationException or IOException or System.ComponentModel.Win32Exception))
            { LogLine?.Invoke("GPU 检测失败，使用服务程序默认设备：" + ex.Message); }
            int selectedPort = 0;
            do
            {
                var probe = new TcpListener(internalOnly ? IPAddress.Loopback : IPAddress.Any, internalOnly ? 0 : settings.Port) { ExclusiveAddressUse = true };
                try { probe.Start(); selectedPort = ((IPEndPoint)probe.LocalEndpoint).Port; }
                catch (SocketException) { throw new InvalidOperationException("端口已被占用，请选择其他端口。"); }
                finally { probe.Stop(); }
            } while (internalOnly && selectedPort == settings.Port);
            var directory = dataDirectory;
            Directory.CreateDirectory(directory);
            var preset = Path.Combine(directory, "presets.ini");
            if (!File.Exists(preset)) await File.WriteAllTextAsync(preset, "[*]\n", new UTF8Encoding(false), token);
            var profiles = await new ModelProfileService(directory).LoadAsync(token);
            var scanned = await new ModelLibraryService().ScanAsync(settings.ModelsDirectory, token);
            var profileByPath = profiles.ToDictionary(p => p.ModelPath, StringComparer.OrdinalIgnoreCase);
            var routes = scanned.Select(m => profileByPath.TryGetValue(m.Path, out var profile) ? profile : new ModelProfile { ModelPath = m.Path, Name = m.NativeName }).ToArray();
            // Keep saved configurations for other directories, but do not add them to this server's preset.
            profiles = scanned.Where(m => profileByPath.ContainsKey(m.Path)).Select(m => profileByPath[m.Path]).ToArray();
            var embeddingPaths = scanned.Where(m => m.IsEmbeddingModel).Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (embeddingPaths.Count > 0)
                profiles = profiles.Concat(routes.Where(p => embeddingPaths.Contains(p.ModelPath) && !profileByPath.ContainsKey(p.ModelPath))).ToArray();
            if (routes.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                throw new InvalidOperationException("模型名称重复，请在模型列表中修改冲突名称。");
            bool renamed = scanned.Any(m => profileByPath.TryGetValue(m.Path, out var p) && !string.Equals(p.Name, m.NativeName, StringComparison.Ordinal));
            var modelsDirectory = settings.ModelsDirectory;
            if (renamed)
            {
                if (scanned.Any(m => !m.IsComplete)) throw new InvalidOperationException("模型分片不完整，请补齐分片后启动服务。");
                profiles = routes;
                sessionModelsDirectory = Path.Combine(directory, "session-models-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(sessionModelsDirectory);
                modelsDirectory = sessionModelsDirectory;
            }
            if (profiles.Count > 0)
            {
                var existingPreset = (await File.ReadAllTextAsync(preset, token)).Trim().TrimStart('\uFEFF');
                if (existingPreset != "[*]" && existingPreset.Length != 0)
                    throw new InvalidOperationException("现有预设包含自定义内容，无法与模型配置安全合并。请先备份并处理该预设文件。");
                var generated = ModelProfileService.RenderPreset(profiles, settings, embeddingPaths);
                preset = Path.Combine(directory, "session-preset-" + Guid.NewGuid().ToString("N") + ".ini");
                await File.WriteAllTextAsync(preset, generated, new UTF8Encoding(false), token);
                sessionPreset = preset;
            }
            var info = new ProcessStartInfo(settings.ServerExePath)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var argument in new[] { "--host", internalOnly ? "127.0.0.1" : "0.0.0.0", "--port", selectedPort.ToString(), "--models-dir", modelsDirectory, "--models-preset", preset, "--models-max", settings.MaxLoadedModels.ToString() }) info.ArgumentList.Add(argument);
            if (gpus.Count > 0)
            {
                info.ArgumentList.Add("--device");
                info.ArgumentList.Add(string.Join(",", gpus.Select(g => g.Name)));
                if (gpus.Count > 1)
                {
                    info.ArgumentList.Add("--split-mode");
                    info.ArgumentList.Add("layer");
                }
                var openVinoDevice = ServerDeviceProbe.OpenVinoDevice(gpus[0]);
                if (openVinoDevice != null) info.Environment["GGML_OPENVINO_DEVICE"] = openVinoDevice;
            }
            if (profiles.Count == 0 && settings.ContextSize > 0)
            {
                info.ArgumentList.Add("--ctx-size");
                info.ArgumentList.Add(settings.ContextSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (profiles.Count == 0 && settings.GpuLayers is int layers)
            {
                info.ArgumentList.Add("--gpu-layers");
                info.ArgumentList.Add(layers.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (settings.IdleSleepSeconds < 0 || settings.IdleSleepSeconds > 86400 || settings.IdleUnloadSeconds < 0 || settings.IdleUnloadSeconds > 86400 ||
                (settings.IdleSleepSeconds > 0 && settings.IdleUnloadSeconds > 0 && settings.IdleUnloadSeconds < settings.IdleSleepSeconds))
                throw new InvalidOperationException("空闲时间无效：卸载时间不能小于启用的睡眠时间。");
            int sleepSeconds = settings.IdleSleepSeconds > 0 ? settings.IdleSleepSeconds : settings.IdleUnloadSeconds;
            if (sleepSeconds > 0)
            {
                info.ArgumentList.Add("--sleep-idle-seconds");
                info.ArgumentList.Add(sleepSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            var newJob = new ProcessJob();
            var newProcess = new Process { StartInfo = info, EnableRaisingEvents = true };
            bool started = false;
            try
            {
                if (!newProcess.Start()) throw new InvalidOperationException("无法启动服务程序。");
                started = true;
                try { newJob.Assign(newProcess); }
                catch { newProcess.Kill(true); await newProcess.WaitForExitAsync(CancellationToken.None); throw; }
                process = newProcess;
                job = newJob;
                port = selectedPort;
                stopping = false;
                newProcess.Exited += OnExited;
                var sink = new ServerLogWriter(Path.Combine(directory, "logs"));
                sink.WriteFailed += message => LogLine?.Invoke("日志写入失败，请检查磁盘空间和权限：" + message);
                logWriter = sink;
                var stdout = stdoutReader = ReadLinesAsync(newProcess.StandardOutput, sink, "stdout");
                var stderr = stderrReader = ReadLinesAsync(newProcess.StandardError, sink, "stderr");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (newProcess.HasExited)
                    {
                        await Task.WhenAll(stdout, stderr);
                        var details = string.Join("\n", recentOutput.TakeLast(8));
                        throw new InvalidOperationException($"服务退出（代码 {newProcess.ExitCode}）。{(details.Length == 0 ? "未收到进程输出。" : "\n" + details)}");
                    }
                    try
                    {
                        using var health = await client.GetAsync($"http://127.0.0.1:{port}/health", timeout.Token);
                        using var models = await client.GetAsync($"http://127.0.0.1:{port}/models", timeout.Token);
                        if (health.IsSuccessStatusCode && models.IsSuccessStatusCode) break;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(500, timeout.Token);
                }
                activeModelNames = routes.ToDictionary(p => p.ModelPath, p => p.Name, StringComparer.OrdinalIgnoreCase);
                activeNativeNames = scanned.Zip(routes, (model, route) => (route.Name, model.NativeName))
                    .ToDictionary(item => item.Name, item => item.NativeName, StringComparer.OrdinalIgnoreCase);
                activeEmbeddingNames = scanned.Zip(routes, (model, route) => (model.IsEmbeddingModel, route.Name))
                    .Where(item => item.IsEmbeddingModel).Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (settings.IdleUnloadSeconds > 0)
                {
                    idleMonitorCancellation = new CancellationTokenSource();
                    idleMonitor = MonitorIdleModelsAsync(TimeSpan.FromSeconds(settings.IdleUnloadSeconds - sleepSeconds), idleMonitorCancellation.Token);
                }
            }
            catch
            {
                stopping = true;
                newJob.Dispose();
                if (started && !newProcess.HasExited) await newProcess.WaitForExitAsync(CancellationToken.None);
                await FinishLogAsync();
                newProcess.Dispose();
                process = null; job = null;
                DeleteSessionPreset();
                throw;
            }
        }
        catch { if (process == null) DeleteSessionPreset(); throw; }
        finally { gate.Release(); }
    }

    public async Task StopAsync(CancellationToken token = default, bool force = false)
    {
        await gate.WaitAsync(token);
        try
        {
            if (process == null) return;
            stopping = true;
            idleMonitorCancellation?.Cancel();
            if (idleMonitor != null) await idleMonitor;
            idleMonitorCancellation?.Dispose();
            idleMonitorCancellation = null;
            idleMonitor = null;
            try
            {
                if (!force)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    using var models = await client.GetAsync($"http://127.0.0.1:{port}/models", timeout.Token);
                    using var json = JsonDocument.Parse(await models.Content.ReadAsStringAsync(timeout.Token));
                    foreach (var model in json.RootElement.GetProperty("data").EnumerateArray())
                    {
                        var state = model.GetProperty("status").GetProperty("value").GetString();
                        if (state is "loaded" or "loading" or "sleeping")
                            await client.PostAsJsonAsync($"http://127.0.0.1:{port}/models/unload", new { model = model.GetProperty("id").GetString() }, timeout.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException) { LogLine?.Invoke("停止时无法卸载模型：" + ex.Message); }
            finally
            {
                job?.Dispose(); job = null;
                if (!process.HasExited) await process.WaitForExitAsync(CancellationToken.None);
                await FinishLogAsync();
                process.Exited -= OnExited;
                process.Dispose(); process = null;
                DeleteSessionPreset();
            }
        }
        finally { gate.Release(); }
    }

    private async Task MonitorIdleModelsAsync(TimeSpan sleepDuration, CancellationToken token)
    {
        var pending = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var sleepingSince = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        while (!token.IsCancellationRequested && IsRunning)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                var states = await GetModelStatesAsync(token);
                foreach (var name in sleepingSince.Keys.ToArray())
                    if (!states.TryGetValue(name, out var state) || state != "sleeping") sleepingSince.Remove(name);
                foreach (var name in pending.Keys.ToArray())
                    if (!states.TryGetValue(name, out var state) || state != "sleeping") pending.Remove(name);
                foreach (var (name, state) in states)
                {
                    if (state != "sleeping") continue;
                    if (!sleepingSince.TryGetValue(name, out var since)) sleepingSince[name] = since = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(since) < sleepDuration || (pending.TryGetValue(name, out var lastAttempt) && DateTimeOffset.UtcNow - lastAttempt < TimeSpan.FromSeconds(30))) continue;
                    await SetModelLoadedAsync(name, false, token);
                    pending[name] = DateTimeOffset.UtcNow;
                    LogLine?.Invoke($"模型空闲超时，已请求卸载：{name}");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                sleepingSince.Clear();
                LogLine?.Invoke("自动卸载检查失败，将稍后重试：" + ex.Message);
            }
        }
    }


    private async Task ReadLinesAsync(StreamReader reader, ServerLogWriter sink, string stream)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                recentOutput.Enqueue(line);
                while (recentOutput.Count > 100) recentOutput.TryDequeue(out _);
                sink.Append($"{DateTimeOffset.Now:O} [{stream}] {line}");
                LogLine?.Invoke(line);
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }
    private async Task FinishLogAsync()
    {
        if (stdoutReader != null && stderrReader != null) await Task.WhenAll(stdoutReader, stderrReader);
        stdoutReader = null;
        stderrReader = null;
        if (logWriter != null) await logWriter.CompleteAsync();
    }
    private void OnExited(object? sender, EventArgs e) { if (!stopping) UnexpectedExit?.Invoke(); }
    private void DeleteSessionPreset()
    {
        if (sessionPreset != null)
            try { File.Delete(sessionPreset); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        sessionPreset = null;
        if (sessionModelsDirectory != null)
            try { Directory.Delete(sessionModelsDirectory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        sessionModelsDirectory = null;
        activeModelNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        activeNativeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        activeEmbeddingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }
    public void Dispose() { stopping = true; idleMonitorCancellation?.Cancel(); job?.Dispose(); _ = FinishLogAsync(); process?.Dispose(); DeleteSessionPreset(); }
}
