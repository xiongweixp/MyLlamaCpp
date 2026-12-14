using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Collections.Concurrent;
using LlamaManager.Domain;
using LlamaManager.Interop;

namespace LlamaManager.Infrastructure;

// The listener remains available while its owned FLM process is restarted.
public sealed class FastFlowLmProxy : IAsyncDisposable
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object sync = new();
    private readonly HashSet<Task> requests = [];
    private readonly ConcurrentQueue<string> recentOutput = new();
    private HttpListener? listener;
    private CancellationTokenSource? stopping;
    private Task? acceptLoop, idleLoop;
    private Process? process;
    private ProcessJob? job;
    private AppSettings? settings;
    private int internalPort, activeRequests;
    private string? modelRoot;
    private long lastActivity;
    private bool hadRequest;
    private bool activeModelOverrides;
    private string? activeEmbeddingTag;
    public bool IsRunning => listener?.IsListening == true;
    public int ProxyPort => settings?.FastFlowLmPort ?? 0;
    public event Action<string>? LogLine;
    public bool HasActiveModelOverrides { get { lock (sync) return activeModelOverrides; } }

    public void UpdateModelSettings(string path, FastFlowLmModelSettings profile)
    {
        lock (sync)
        {
            if (settings == null) return;
            settings.FastFlowLmModelSettings ??= new(StringComparer.OrdinalIgnoreCase);
            settings.FastFlowLmModelSettings[path] = profile;
        }
    }

    public bool HasModelOverrides(string path)
    {
        lock (sync)
            return settings?.FastFlowLmModelSettings?.Any(pair => string.Equals(pair.Key, path, StringComparison.OrdinalIgnoreCase) && (pair.Value.ContextSize > 0 || pair.Value.PrefillChunkLength > 0)) == true;
    }

    public void UpdateModelNames(IReadOnlyDictionary<string, string> names)
    {
        lock (sync) if (settings != null) settings.FastFlowLmModelNames = new Dictionary<string, string>(names, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<FastFlowLmModelMapping>> GetMappingsAsync(CancellationToken token = default)
    {
        AppSettings snapshot;
        lock (sync) snapshot = new AppSettings { FastFlowLmExePath = settings!.FastFlowLmExePath, FastFlowLmModelsDirectory = settings.FastFlowLmModelsDirectory, FastFlowLmModelNames = new(settings.FastFlowLmModelNames ?? new(), StringComparer.OrdinalIgnoreCase) };
        return await FastFlowLmModelMappings.LoadAsync(snapshot, token);
    }

    public async Task<IReadOnlySet<string>> GetLoadedModelTagsAsync(CancellationToken token = default)
    {
        int port;
        string? embeddingTag;
        await lifecycle.WaitAsync(token);
        try
        {
            if (process == null || process.HasExited) throw new InvalidOperationException("FLM 服务未运行。");
            port = internalPort;
            embeddingTag = activeEmbeddingTag;
        }
        finally { lifecycle.Release(); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync($"http://127.0.0.1:{port}/api/ps", timeout.Token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        var loaded = json.RootElement.GetProperty("models").EnumerateArray()
            .Select(model => model.GetProperty("model").GetString())
            .Where(name => !string.IsNullOrEmpty(name)).Select(name => name!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // FLM reports embedding models as model-faker in /api/ps.
        if (embeddingTag != null && loaded.Remove("model-faker")) loaded.Add(embeddingTag);
        using var decisionResponse = await http.GetAsync($"http://127.0.0.1:{port}/v1/systemone/models", timeout.Token);
        if (decisionResponse.StatusCode != HttpStatusCode.NotFound)
        {
            decisionResponse.EnsureSuccessStatusCode();
            using var decisions = JsonDocument.Parse(await decisionResponse.Content.ReadAsStringAsync(timeout.Token));
            foreach (var model in decisions.RootElement.GetProperty("data").EnumerateArray())
            {
                var tag = model.GetProperty("id").GetString();
                if (!string.IsNullOrWhiteSpace(tag)) loaded.Add(tag);
            }
        }
        return loaded;
    }

    public async Task StartAsync(AppSettings configuration)
    {
        if (!File.Exists(configuration.FastFlowLmExePath)) throw new InvalidOperationException("请先设置有效的 FLM 程序。");
        if (!Directory.Exists(configuration.FastFlowLmModelsDirectory)) throw new InvalidOperationException("请先设置有效的 NPU 模型目录。");
        if (configuration.FastFlowLmPort is < 1 or > 65535 || configuration.FastFlowLmIdleShutdownSeconds is < 0 or > 86400 || configuration.FastFlowLmContextSize is < 0 or > 1048576 || configuration.FastFlowLmPowerMode is not ("performance" or "balanced" or "powersaver" or "turbo")) throw new InvalidOperationException("FLM 设置无效。");
        await lifecycle.WaitAsync();
        try
        {
            if (IsRunning) return;
            settings = configuration;
            modelRoot = Path.Combine(Path.GetTempPath(), "llamapanel-flm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(modelRoot);
            try { await CreateModelLinkAsync(modelRoot, configuration.FastFlowLmModelsDirectory); }
            catch { Directory.Delete(modelRoot); modelRoot = null; throw; }
            stopping = new CancellationTokenSource();
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{configuration.FastFlowLmPort}/");
            try
            {
                listener.Start();
                await StartBackendAsync(stopping.Token);
                lastActivity = Stopwatch.GetTimestamp();
                acceptLoop = AcceptAsync(stopping.Token);
                idleLoop = MonitorIdleAsync(stopping.Token);
            }
            catch
            {
                listener.Close(); listener = null;
                StopBackend(); stopping.Dispose(); stopping = null; DeleteModelRoot();
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    private async Task StartBackendAsync(CancellationToken token, string? modelTag = null, bool isDecision = false, string? modelPath = null, bool isEmbedding = false)
    {
        do
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            internalPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        } while (internalPort == settings!.Port);
        var info = new ProcessStartInfo(settings!.FastFlowLmExePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(settings.FastFlowLmExePath)! };
        info.ArgumentList.Add("serve");
        if (modelTag != null)
        {
            if (isDecision) info.ArgumentList.Add("--decision");
            info.ArgumentList.Add(modelTag);
        }
        foreach (string arg in new[] { "--host", "127.0.0.1", "--port", internalPort.ToString(), "--pmode", settings.FastFlowLmPowerMode }) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--q-len"); info.ArgumentList.Add(settings.FastFlowLmQueueLength.ToString());
        info.ArgumentList.Add("--socket"); info.ArgumentList.Add(settings.FastFlowLmSocketCount.ToString());
        FastFlowLmModelSettings? profile;
        lock (sync) profile = modelPath == null ? null : settings.FastFlowLmModelSettings?.FirstOrDefault(pair => string.Equals(pair.Key, modelPath, StringComparison.OrdinalIgnoreCase)).Value;
        int contextSize = profile?.ContextSize > 0 ? profile.ContextSize : settings.FastFlowLmContextSize;
        if (contextSize > 0) { info.ArgumentList.Add("--ctx-len"); info.ArgumentList.Add(contextSize.ToString()); }
        if (profile?.PrefillChunkLength > 0) { info.ArgumentList.Add("--prefill-chunk-len"); info.ArgumentList.Add(profile.PrefillChunkLength.ToString()); }
        info.Environment["FLM_MODEL_PATH"] = modelRoot!;
        info.Environment["FLM_DISABLE_UPDATE_CHECK"] = "1";
        var child = new Process { StartInfo = info, EnableRaisingEvents = true };
        var childJob = new ProcessJob();
        recentOutput.Clear();
        try
        {
            if (!child.Start()) throw new InvalidOperationException("FLM 启动失败。");
            try { childJob.Assign(child); } catch { child.Kill(true); throw; }
            process = child; job = childJob;
            _ = ReadOutputAsync(child.StandardOutput); _ = ReadOutputAsync(child.StandardError);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(modelTag == null ? 60 : 240));
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (child.HasExited) throw BackendExited(child);
                try
                {
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, internalPort, timeout.Token);
                    break;
                }
                catch (SocketException) { await Task.Delay(200, timeout.Token); }
            }
            if (modelTag != null) await WaitForModelAsync(child, internalPort, modelTag, isDecision, isEmbedding, timeout.Token);
            lock (sync) activeModelOverrides = profile?.ContextSize > 0 || profile?.PrefillChunkLength > 0;
            activeEmbeddingTag = isEmbedding ? modelTag : null;
            LogLine?.Invoke($"FLM 已启动，内部端口 {internalPort}。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            var details = string.Join("\n", recentOutput.TakeLast(8));
            StopBackend();
            throw new TimeoutException((modelTag == null ? "FLM 启动超时。" : $"FLM 模型 {modelTag} 加载超时。") + (details.Length == 0 ? "" : "\n" + details));
        }
        catch { StopBackend(); if (process != child) { childJob.Dispose(); child.Dispose(); } throw; }
    }

    private InvalidOperationException BackendExited(Process child)
    {
        var details = string.Join("\n", recentOutput.TakeLast(8));
        return new InvalidOperationException($"FLM 已退出，退出码 {child.ExitCode}。" + (details.Length == 0 ? "" : "\n" + details));
    }

    private async Task WaitForModelAsync(Process child, int port, string modelTag, bool isDecision, bool isEmbedding, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (child.HasExited) throw BackendExited(child);
            try
            {
                using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                string path = isDecision ? "/v1/systemone/models" : "/api/ps";
                using var response = await http.GetAsync($"http://127.0.0.1:{port}{path}", probeTimeout.Token);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(probeTimeout.Token));
                var models = json.RootElement.GetProperty(isDecision ? "data" : "models");
                if (models.EnumerateArray().Any(model => model.TryGetProperty(isDecision ? "id" : "model", out var tag) &&
                    (string.Equals(tag.GetString(), modelTag, StringComparison.OrdinalIgnoreCase) ||
                     (isEmbedding && string.Equals(tag.GetString(), "model-faker", StringComparison.OrdinalIgnoreCase))))) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException || ex is OperationCanceledException && !token.IsCancellationRequested) { }
            await Task.Delay(250, token);
        }
    }

    public async Task LoadModelAsync(string name, CancellationToken token = default)
    {
        if (!IsRunning) throw new InvalidOperationException("NPU 服务未运行。");
        var mappings = await GetMappingsAsync(token);
        var match = mappings.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Tag, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("未找到 NPU 模型。");
        await lifecycle.WaitAsync(token);
        try
        {
            if (!IsRunning) throw new InvalidOperationException("NPU 服务未运行。");
            StopBackend();
            await StartBackendAsync(token, match.Tag, match.IsDecision, match.Path, match.IsEmbedding);
            lock (sync) { hadRequest = true; lastActivity = Stopwatch.GetTimestamp(); }
        }
        finally { lifecycle.Release(); }
    }

    public async Task UnloadModelsAsync(CancellationToken token = default)
    {
        await lifecycle.WaitAsync(token);
        try
        {
            if (!IsRunning) return;
            StopBackend();
            await StartBackendAsync(token);
            lock (sync) { hadRequest = false; lastActivity = Stopwatch.GetTimestamp(); }
        }
        finally { lifecycle.Release(); }
    }

    private static async Task CreateModelLinkAsync(string root, string target)
    {
        // FLM expects a base directory containing a "models" directory.
        var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Arguments = "/d /v:off /s /c \"mklink /J \"%LLAMAPANEL_LINK%\" \"%LLAMAPANEL_TARGET%\"\"";
        info.Environment["LLAMAPANEL_LINK"] = Path.Combine(root, "models");
        info.Environment["LLAMAPANEL_TARGET"] = Path.GetFullPath(target);
        using var command = Process.Start(info) ?? throw new InvalidOperationException("无法准备 FLM 模型目录。");
        var error = command.StandardError.ReadToEndAsync();
        var output = command.StandardOutput.ReadToEndAsync();
        await command.WaitForExitAsync();
        if (command.ExitCode != 0) throw new InvalidOperationException("无法连接 FLM 模型目录：" + await error + await output);
    }

    private void DeleteModelRoot()
    {
        if (modelRoot == null) return;
        var link = Path.Combine(modelRoot, "models");
        if (Directory.Exists(link)) Directory.Delete(link);
        if (Directory.Exists(modelRoot)) Directory.Delete(modelRoot, true);
        modelRoot = null;
    }

    private async Task ReadOutputAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                recentOutput.Enqueue(line);
                while (recentOutput.Count > 50) recentOutput.TryDequeue(out _);
                LogLine?.Invoke("FLM: " + line);
            }
        }
        catch (IOException) { } catch (ObjectDisposedException) { }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener!.GetContextAsync().WaitAsync(token); }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException) { break; }
            lock (sync) { activeRequests++; }
            var task = ForwardAsync(context, token);
            lock (sync) requests.Add(task);
            _ = task.ContinueWith(t => { lock (sync) requests.Remove(t); }, TaskScheduler.Default);
        }
    }

    private async Task ForwardAsync(HttpListenerContext context, CancellationToken token)
    {
        try
        {
            if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath.TrimEnd('/') == "/v1/models")
            {
                var mappings = await GetMappingsAsync(token);
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { @object = "list", data = mappings.Select(m => new { id = m.Name, @object = "model", created = 0, owned_by = "fastflowlm" }) });
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.ContentLength64 = json.Length;
                await context.Response.OutputStream.WriteAsync(json, token);
                return;
            }
            await lifecycle.WaitAsync(token);
            int port;
            try
            {
                if (process == null || process.HasExited) { StopBackend(); await StartBackendAsync(token); }
                port = internalPort;
            }
            finally { lifecycle.Release(); }
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), $"http://127.0.0.1:{port}{context.Request.RawUrl}");
            if (context.Request.HasEntityBody && context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var buffer = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(buffer, token);
                var body = JsonNode.Parse(buffer.ToArray());
                bool decisionRequest = context.Request.Url?.AbsolutePath is "/v1/systemone" or "/v1/decisions";
                if (!decisionRequest && body is JsonObject obj && obj["model"] is JsonValue value && value.TryGetValue<string>(out var requested))
                {
                    var mappings = await GetMappingsAsync(token);
                    var match = mappings.FirstOrDefault(m => string.Equals(m.Name, requested, StringComparison.OrdinalIgnoreCase)) ?? mappings.FirstOrDefault(m => string.Equals(m.Tag, requested, StringComparison.OrdinalIgnoreCase));
                    if (match == null)
                    {
                        context.Response.StatusCode = 404;
                        var error = JsonSerializer.SerializeToUtf8Bytes(new { error = new { message = "模型不在本地模型列表中或无法唯一匹配 FLM 标签。", type = "invalid_request_error" } });
                        context.Response.ContentType = "application/json; charset=utf-8";
                        context.Response.ContentLength64 = error.Length;
                        await context.Response.OutputStream.WriteAsync(error, token);
                        return;
                    }
                    obj["model"] = match.Tag;
                    request.Content = new StringContent(obj.ToJsonString(), Encoding.UTF8, "application/json");
                }
                else request.Content = new ByteArrayContent(buffer.ToArray());
            }
            else if (context.Request.HasEntityBody) request.Content = new StreamContent(context.Request.InputStream);
            foreach (string? key in context.Request.Headers.AllKeys)
            {
                if (key == null) continue;
                if (key.Equals("Host", StringComparison.OrdinalIgnoreCase) || key.Equals("Connection", StringComparison.OrdinalIgnoreCase) || key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) || key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                string[] values = context.Request.Headers.GetValues(key) ?? [];
                if (!request.Headers.TryAddWithoutValidation(key, values)) request.Content?.Headers.TryAddWithoutValidation(key, values);
            }
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                try { context.Response.Headers[header.Key] = string.Join(", ", header.Value); } catch (ArgumentException) { }
            }
            if (response.Content.Headers.ContentLength is long length) context.Response.ContentLength64 = length;
            else context.Response.SendChunked = true;
            await response.Content.CopyToAsync(context.Response.OutputStream, token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or HttpListenerException or JsonException)
        {
            LogLine?.Invoke("FLM 代理请求失败：" + ex.Message);
            try { context.Response.StatusCode = 502; } catch (ObjectDisposedException) { }
        }
        finally
        {
            try { context.Response.Close(); } catch (ObjectDisposedException) { }
            lock (sync) { activeRequests--; lastActivity = Stopwatch.GetTimestamp(); hadRequest = true; }
        }
    }

    private async Task MonitorIdleAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                if (settings!.FastFlowLmIdleShutdownSeconds == 0) continue;
                await lifecycle.WaitAsync(token);
                try
                {
                    lock (sync)
                    {
                        if (activeRequests != 0 || !hadRequest || Stopwatch.GetElapsedTime(lastActivity).TotalSeconds < settings.FastFlowLmIdleShutdownSeconds) continue;
                        hadRequest = false;
                    }
                    StopBackend();
                    await StartBackendAsync(token);
                    LogLine?.Invoke("FLM 空闲超时，已卸载模型并重启服务。");
                }
                finally { lifecycle.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { LogLine?.Invoke("FLM 自动重启失败：" + ex.Message); }
        }
    }

    private void StopBackend()
    {
        activeEmbeddingTag = null;
        lock (sync) activeModelOverrides = false;
        job?.Dispose(); job = null;
        if (process != null)
        {
            if (!process.HasExited && !process.WaitForExit(5000)) throw new InvalidOperationException("FLM 进程未能停止。");
            process.Dispose(); process = null;
        }
    }

    public async Task StopAsync()
    {
        stopping?.Cancel(); listener?.Close();
        if (acceptLoop != null) await acceptLoop;
        if (idleLoop != null) await idleLoop;
        Task[] pending; lock (sync) pending = requests.ToArray();
        await Task.WhenAll(pending);
        await lifecycle.WaitAsync();
        try { StopBackend(); DeleteModelRoot(); listener = null; stopping?.Dispose(); stopping = null; acceptLoop = idleLoop = null; lock (sync) { hadRequest = false; activeRequests = 0; } }
        finally { lifecycle.Release(); }
    }

    public async ValueTask DisposeAsync() { await StopAsync(); http.Dispose(); lifecycle.Dispose(); }
}
