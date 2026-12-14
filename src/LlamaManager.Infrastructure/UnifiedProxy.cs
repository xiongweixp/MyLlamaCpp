using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaManager.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace LlamaManager.Infrastructure;

public sealed class UnifiedProxy : IAsyncDisposable
{
    private const int MaxRequestBytes = 64 * 1024 * 1024;
    private readonly ServerController gpu;
    private readonly IntelOvmsController? intelNpu;
    private readonly FastFlowLmProxy npu;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> getDecisionModels;
    private readonly Uri startLuxBaseUri;
    private readonly IStartLuxContainer? startLuxContainer;
    private readonly SemaphoreSlim switching = new(1, 1);
    private readonly HttpClient client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient embeddingClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object sync = new();
    private readonly HashSet<Task> requests = [];
    private readonly Dictionary<(ModelBackend Backend, string Name), int> loadingModels = new();
    private CancellationTokenSource? stopping;
    private CancellationTokenSource generation = new();
    private HttpListener? listener;
    private WebApplication? networkListener;
    private int forwardingPort;
    private Task? acceptLoop;
    private AppSettings? settings;
    private ModelBackend? activeBackend;

    public UnifiedProxy(ServerController gpu, FastFlowLmProxy npu, Func<CancellationToken, Task<IReadOnlySet<string>>>? getDecisionModels = null, Uri? startLuxBaseUri = null, IStartLuxContainer? startLuxContainer = null, IntelOvmsController? intelNpu = null)
    {
        this.gpu = gpu;
        this.intelNpu = intelNpu;
        this.npu = npu;
        this.startLuxContainer = startLuxContainer;
        this.getDecisionModels = getDecisionModels ?? (token => DecisionModelCatalog.LoadAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "decision-models.json"), token));
        this.startLuxBaseUri = startLuxBaseUri ?? new Uri("http://127.0.0.1:8888/");
        if (!this.startLuxBaseUri.IsAbsoluteUri || this.startLuxBaseUri.Scheme != Uri.UriSchemeHttp || !this.startLuxBaseUri.IsLoopback)
            throw new ArgumentException("StartLux 服务地址必须是本机 HTTP 地址。", nameof(startLuxBaseUri));
    }
    public bool IsRunning => listener?.IsListening == true && networkListener != null;
    public bool LocalOnly => false;
    public event Action<string>? LogLine;

    public bool IsModelLoading(ModelBackend backend, string name)
    {
        lock (sync) return loadingModels.ContainsKey((backend, name.ToUpperInvariant()));
    }

    private IDisposable TrackLoading(ModelBackend backend, string name)
    {
        var key = (backend, name.ToUpperInvariant());
        lock (sync) loadingModels[key] = loadingModels.GetValueOrDefault(key) + 1;
        return new LoadingScope(() => { lock (sync) { if (--loadingModels[key] == 0) loadingModels.Remove(key); } });
    }

    private sealed class LoadingScope(Action finish) : IDisposable
    {
        public void Dispose() => finish();
    }

    public async Task StartAsync(AppSettings configuration)
    {
        if (IsRunning) throw new InvalidOperationException("统一服务已经启动。");
        settings = configuration;
        stopping = new CancellationTokenSource();
        do
        {
            var portProbe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            forwardingPort = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
        } while (forwardingPort == configuration.Port);
        listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{forwardingPort}/");
        try
        {
            listener.Start();
            acceptLoop = AcceptAsync(stopping.Token);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(UnifiedProxy).Assembly.FullName });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => { options.ListenAnyIP(configuration.Port); options.Limits.MaxRequestBodySize = MaxRequestBytes; });
            networkListener = builder.Build();
            networkListener.Run(ForwardNetworkRequestAsync);
            await networkListener.StartAsync(stopping.Token);
        }
        catch
        {
            stopping.Cancel(); listener.Close(); listener = null;
            if (networkListener != null) await networkListener.DisposeAsync();
            networkListener = null; stopping.Dispose(); stopping = null; throw;
        }
    }

    private async Task ForwardNetworkRequestAsync(HttpContext context)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping!.Token);
        try
        {
            var path = context.Request.PathBase.ToUriComponent() + context.Request.Path.ToUriComponent() + context.Request.QueryString.ToUriComponent();
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), $"http://127.0.0.1:{forwardingPort}{path}");
            if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
                request.Content = new StreamContent(context.Request.Body);
            foreach (var header in context.Request.Headers)
            {
                if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            byte[] chunk = new byte[81920];
            int count;
            while ((count = await stream.ReadAsync(chunk, linked.Token)) != 0)
            {
                await context.Response.Body.WriteAsync(chunk.AsMemory(0, count), linked.Token);
                await context.Response.Body.FlushAsync(linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { context.Abort(); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            LogLine?.Invoke("统一服务网络转发失败：" + ex.Message);
            if (context.Response.HasStarted) context.Abort();
            else { context.Response.StatusCode = 502; await context.Response.WriteAsJsonAsync(new { error = new { message = ex.Message } }); }
        }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener!.GetContextAsync().WaitAsync(token); }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException) { break; }
            var task = HandleAsync(context, token);
            lock (sync) requests.Add(task);
            _ = task.ContinueWith(t => { lock (sync) requests.Remove(t); }, TaskScheduler.Default);
        }
    }

    private async Task<JsonObject> GpuCatalogAsync(CancellationToken token)
    {
        if (!gpu.IsRunning) return new JsonObject { ["object"] = "list", ["data"] = new JsonArray() };
        using var response = await client.GetAsync($"http://127.0.0.1:{gpu.BackendPort}/models", token);
        response.EnsureSuccessStatusCode();
        var catalog = (await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token))?.AsObject() ?? throw new InvalidDataException("GPU 模型列表为空。");
        if (catalog["data"] is JsonArray entries)
            foreach (var entry in entries)
                if (entry is JsonObject item && item["id"]?.GetValue<string>() is string name && gpu.ActiveEmbeddingNames.Contains(name)) item["type"] = "embedding";
        return catalog;
    }

    private async Task<JsonObject> IntelCatalogAsync(CancellationToken token)
    {
        await Task.CompletedTask;
        return intelNpu?.GetCatalog() ?? new JsonObject { ["object"] = "list", ["data"] = new JsonArray() };
    }

    private async Task<(JsonObject Gpu, IReadOnlyList<FastFlowLmModelMapping> Npu, JsonObject Intel)> CatalogsAsync(CancellationToken token)
    {
        var gpuModels = await GpuCatalogAsync(token);
        var npuModels = npu.IsRunning ? await npu.GetMappingsAsync(token) : Array.Empty<FastFlowLmModelMapping>();
        var intelModels = await IntelCatalogAsync(token);
        _ = UnifiedModelCatalog.Merge(gpuModels, npuModels, intelResponse: intelModels);
        return (gpuModels, npuModels, intelModels);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetModelStatesAsync(CancellationToken token = default)
    {
        await switching.WaitAsync(token);
        try
        {
            var (gpuCatalog, npuModels, intelModels) = await CatalogsAsync(token);
            var loaded = npu.IsRunning ? await npu.GetLoadedModelTagsAsync(token) : null;
            var catalog = UnifiedModelCatalog.Merge(gpuCatalog, npuModels, loaded, intelResponse: intelModels);
            return catalog["data"]!.AsArray().ToDictionary(
                item => item!["id"]!.GetValue<string>(),
                item => item!["status"]?["failed"]?.GetValue<bool>() == true ? "failed" : item!["status"]?["value"]?.GetValue<string>() ?? "unknown",
                StringComparer.OrdinalIgnoreCase);
        }
        finally { switching.Release(); }
    }

    public async Task<IReadOnlyDictionary<string, (string State, bool IsNpu)>> GetTrayModelStatesAsync(CancellationToken token = default)
    {
        await switching.WaitAsync(token);
        try
        {
            var (gpuCatalog, npuModels, intelModels) = await CatalogsAsync(token);
            var loaded = npu.IsRunning ? await npu.GetLoadedModelTagsAsync(token) : null;
            var npuNames = npuModels.Select(model => model.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var intelNames = intelModels["data"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var catalog = UnifiedModelCatalog.Merge(gpuCatalog, npuModels, loaded, intelResponse: intelModels);
            return catalog["data"]!.AsArray().ToDictionary(
                item => item!["id"]!.GetValue<string>(),
                item => (item!["status"]?["failed"]?.GetValue<bool>() == true ? "failed" : item!["status"]?["value"]?.GetValue<string>() ?? "unknown",
                    npuNames.Contains(item!["id"]!.GetValue<string>()) || intelNames.Contains(item!["id"]!.GetValue<string>())),
                StringComparer.OrdinalIgnoreCase);
        }
        finally { switching.Release(); }
    }

    private async Task SwitchAsync(ModelBackend backend, CancellationToken token)
    {
        if (activeBackend == backend) return;
        generation.Cancel(); generation.Dispose(); generation = new CancellationTokenSource();
        var previousBackend = activeBackend;
        activeBackend = null;
        if (backend != ModelBackend.Npu && npu.IsRunning) await npu.UnloadModelsAsync(token);
        if (backend != ModelBackend.IntelNpu && intelNpu?.IsRunning == true && previousBackend == ModelBackend.IntelNpu)
        {
            await intelNpu.UnloadAsync(token);
        }
        if (backend == ModelBackend.Gpu)
        {
            if (!gpu.IsRunning) throw new InvalidOperationException("GPU 服务未运行。");
        }
        else if (backend == ModelBackend.Npu)
        {
            if (!npu.IsRunning) throw new InvalidOperationException("NPU 服务未运行。");
            if (gpu.IsRunning)
            {
                await gpu.StopAsync(token, force: true);
                await gpu.StartAsync(settings!, token, internalOnly: true);
            }
        }
        else
        {
            if (intelNpu?.IsRunning != true) throw new InvalidOperationException("Intel NPU 服务未运行。");
            if (previousBackend == ModelBackend.Gpu && gpu.IsRunning)
            {
                await gpu.StopAsync(token, force: true);
                await gpu.StartAsync(settings!, token, internalOnly: true);
            }
        }
        activeBackend = backend;
    }

    public async Task ChangeModelAsync(string name, bool load, CancellationToken token = default)
    {
        await switching.WaitAsync(token);
        try
        {
            var (gpuCatalog, npuModels, intelModels) = await CatalogsAsync(token);
            var names = gpuCatalog["data"]!.AsArray().Select(item => item!["id"]!.GetValue<string>());
            var intelNames = intelModels["data"]!.AsArray().Select(item => item!["id"]!.GetValue<string>());
            var backend = UnifiedModelRouting.Resolve(name, load ? "/models/load" : "/models/unload", names, npuModels, intelNames);
            var mapping = backend == ModelBackend.Npu ? npuModels.First(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Tag, name, StringComparison.OrdinalIgnoreCase)) : null;
            using var loading = load ? TrackLoading(backend, mapping?.Path ?? name) : null;
            if (load) await SwitchAsync(backend, token);
            if (backend == ModelBackend.IntelNpu)
            {
                if (load) await PrepareIntelModelAsync(name, token);
                else
                {
                    if (string.Equals(intelNpu!.ActiveModel, intelNpu.GetBackendName(name), StringComparison.OrdinalIgnoreCase))
                    {
                        generation.Cancel(); generation.Dispose(); generation = new CancellationTokenSource();
                    }
                    await intelNpu.SetModelLoadedAsync(name, false, token);
                }
            }
            else if (backend == ModelBackend.Gpu) await gpu.SetModelLoadedAsync(name, load, token);
            else
            {
                var loaded = await npu.GetLoadedModelTagsAsync(token);
                if (load && !loaded.Contains(mapping!.Tag)) await npu.LoadModelAsync(name, token);
                else if (!load && loaded.Contains(mapping!.Tag)) await npu.UnloadModelsAsync(token);
            }
        }
        finally { switching.Release(); }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        IDisposable? loading = null;
        IDisposable? startLuxLease = null;
        string requestId = Guid.NewGuid().ToString("N")[..8];
        try
        {
            string path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? "";
            if (context.Request.HttpMethod == "GET" && (path == "/models" || path == "/v1/models"))
            {
                await switching.WaitAsync(token);
                try
                {
                    var catalogs = await CatalogsAsync(token);
                    var loaded = npu.IsRunning ? await npu.GetLoadedModelTagsAsync(token) : null;
                    var decisionModels = await getDecisionModels(token);
                    await WriteJsonAsync(context, UnifiedModelCatalog.Merge(catalogs.Gpu, catalogs.Npu, loaded, decisionModels, gpu.ActiveNativeNames, catalogs.Intel), token);
                }
                finally { switching.Release(); }
                return;
            }
            if (context.Request.HttpMethod == "GET" && path == "/health")
            {
                await WriteJsonAsync(context, new JsonObject { ["status"] = "ok" }, token);
                return;
            }
            byte[] body = [];
            JsonObject? json = null;
            if (context.Request.HasEntityBody)
            {
                if (context.Request.ContentLength64 > MaxRequestBytes) { context.Response.StatusCode = 413; return; }
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int count;
                while ((count = await context.Request.InputStream.ReadAsync(chunk, token)) != 0)
                {
                    if (buffer.Length + count > MaxRequestBytes) { context.Response.StatusCode = 413; return; }
                    await buffer.WriteAsync(chunk.AsMemory(0, count), token);
                }
                body = buffer.ToArray();
                if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
                    json = JsonNode.Parse(body)?.AsObject();
            }
            string? model = json?["model"]?.GetValue<string>() ?? context.Request.QueryString["model"];
            LogLine?.Invoke($"统一服务 [{requestId}] {context.Request.HttpMethod} {path}，模型：{model ?? "(未指定)"}");
            if (context.Request.HttpMethod == "POST" && (path == "/models/load" || path == "/models/unload"))
            {
                if (string.IsNullOrWhiteSpace(model)) throw new InvalidDataException("请求必须指定模型名称。");
                await ChangeModelAsync(model, path == "/models/load", token);
                await WriteJsonAsync(context, new JsonObject { ["success"] = true }, token);
                return;
            }
            CancellationTokenSource requestToken;
            Uri targetUri;
            bool intelEmbeddingRequest = false;
            var startLuxModel = path.Equals("/v1/systemone", StringComparison.OrdinalIgnoreCase)
                ? UnifiedModelRouting.GetStartLuxModel(model, gpu.ActiveNativeNames) : null;
            if (startLuxModel != null)
            {
                if (settings!.Port == startLuxBaseUri.Port) throw new InvalidOperationException("统一服务端口不能与 StartLux 端口相同。");
                if (startLuxContainer != null) startLuxLease = await startLuxContainer.AcquireAsync(token);
                if (json != null && !string.Equals(model, startLuxModel, StringComparison.Ordinal))
                {
                    json["model"] = startLuxModel;
                    body = JsonSerializer.SerializeToUtf8Bytes(json);
                }
                targetUri = new UriBuilder(startLuxBaseUri) { Path = context.Request.Url!.AbsolutePath, Query = context.Request.Url.Query }.Uri;
                requestToken = CancellationTokenSource.CreateLinkedTokenSource(token);
            }
            else
            {
                await switching.WaitAsync(token);
                try
                {
                    ModelBackend backend;
                    if (context.Request.HttpMethod == "GET" && path == "/props" && string.IsNullOrWhiteSpace(model))
                    {
                        if (gpu.IsRunning) backend = ModelBackend.Gpu;
                        else if (intelNpu?.IsRunning == true && intelNpu.BackendPort != 0) backend = ModelBackend.IntelNpu;
                        else throw new InvalidOperationException("llama-server 未运行。");
                        requestToken = CancellationTokenSource.CreateLinkedTokenSource(token);
                    }
                    else
                    {
                        var (gpuCatalog, npuModels, intelModels) = await CatalogsAsync(token);
                        var names = gpuCatalog["data"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).ToArray();
                        var intelNames = intelModels["data"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).ToArray();
                        bool decisionRequest = context.Request.HttpMethod == "POST" && path.Equals("/v1/systemone", StringComparison.OrdinalIgnoreCase);
                        FastFlowLmModelMapping? decision = null;
                        if (decisionRequest)
                        {
                            var loadedDecisions = string.IsNullOrWhiteSpace(model) && npuModels.Count(item => item.IsDecision) > 1
                                ? await npu.GetLoadedModelTagsAsync(token) : null;
                            decision = UnifiedModelRouting.ResolveDecisionModel(model, npuModels, loadedDecisions);
                        }
                        if (json != null && !string.IsNullOrWhiteSpace(model) &&
                            !decisionRequest &&
                            !names.Contains(model, StringComparer.OrdinalIgnoreCase) &&
                            !intelNames.Contains(model, StringComparer.OrdinalIgnoreCase) &&
                            !npuModels.Any(item => string.Equals(item.Name, model, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Tag, model, StringComparison.OrdinalIgnoreCase)))
                        {
                            var aliases = gpu.ActiveNativeNames.Where(item => string.Equals(item.Value, model, StringComparison.OrdinalIgnoreCase)).Select(item => item.Key).ToArray();
                            if (aliases.Length > 1) throw new InvalidDataException("模型原始名称对应多个 GPU 模型，请使用显示名称。");
                            if (aliases.Length == 1)
                            {
                                model = aliases[0];
                                json["model"] = model;
                                body = JsonSerializer.SerializeToUtf8Bytes(json);
                            }
                        }
                        backend = decisionRequest ? ModelBackend.Npu : UnifiedModelRouting.Resolve(model, path, names, npuModels, intelNames);
                        if (context.Request.HttpMethod == "POST" && (decision != null || !string.IsNullOrWhiteSpace(model)))
                        {
                            if (backend == ModelBackend.Npu)
                            {
                                var match = decision ?? npuModels.FirstOrDefault(item => string.Equals(item.Name, model, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Tag, model, StringComparison.OrdinalIgnoreCase));
                                if (match != null)
                                {
                                    var loaded = await npu.GetLoadedModelTagsAsync(token);
                                    if (!loaded.Contains(match.Tag)) loading = TrackLoading(backend, match.Path);
                                }
                            }
                            else if (backend == ModelBackend.IntelNpu && intelModels["data"]!.AsArray().FirstOrDefault(item => string.Equals(item?["id"]?.GetValue<string>(), model, StringComparison.OrdinalIgnoreCase)) is JsonNode intelEntry && intelEntry["status"]?["value"]?.GetValue<string>() != "loaded")
                                loading = TrackLoading(backend, model!);
                            else if (gpuCatalog["data"]!.AsArray().FirstOrDefault(item => string.Equals(item?["id"]?.GetValue<string>(), model, StringComparison.OrdinalIgnoreCase)) is JsonNode entry && entry["status"]?["value"]?.GetValue<string>() != "loaded")
                                loading = TrackLoading(backend, model!);
                        }
                        await SwitchAsync(backend, token);
                        if (backend == ModelBackend.IntelNpu && model != null)
                        {
                            intelEmbeddingRequest = path.Equals("/v1/embeddings", StringComparison.OrdinalIgnoreCase) || path.Equals("/embeddings", StringComparison.OrdinalIgnoreCase);
                            await PrepareIntelModelAsync(model, token);
                            if (json != null)
                            {
                                json["model"] = intelNpu!.GetBackendName(model);
                                body = JsonSerializer.SerializeToUtf8Bytes(json);
                            }
                        }
                        if (backend == ModelBackend.Npu && decision == null && context.Request.HttpMethod == "POST" && !string.IsNullOrWhiteSpace(model))
                        {
                            var match = npuModels.FirstOrDefault(item => string.Equals(item.Name, model, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Tag, model, StringComparison.OrdinalIgnoreCase));
                            if (match != null && (match.IsEmbedding || npu.HasModelOverrides(match.Path) || npu.HasActiveModelOverrides))
                            {
                                var loaded = await npu.GetLoadedModelTagsAsync(token);
                                if (!loaded.Contains(match.Tag)) await npu.LoadModelAsync(match.Name, token);
                            }
                        }
                        if (decision != null)
                        {
                            var loaded = await npu.GetLoadedModelTagsAsync(token);
                            if (!loaded.Contains(decision.Tag)) await npu.LoadModelAsync(decision.Name, token);
                            if (json != null && !string.IsNullOrWhiteSpace(model))
                            {
                                json["model"] = decision.Tag;
                                body = JsonSerializer.SerializeToUtf8Bytes(json);
                            }
                        }
                        requestToken = CancellationTokenSource.CreateLinkedTokenSource(token, generation.Token);
                    }
                    var rawUrl = context.Request.RawUrl!;
                    if (backend == ModelBackend.IntelNpu && model != null && context.Request.QueryString["model"] != null)
                        rawUrl = RewriteModelQuery(rawUrl, intelNpu!.GetBackendName(model));
                    targetUri = new Uri($"http://127.0.0.1:{(backend == ModelBackend.Gpu ? gpu.BackendPort : backend == ModelBackend.IntelNpu ? intelNpu!.BackendPort : npu.ProxyPort)}{rawUrl}");
                }
                finally { switching.Release(); }
            }
            LogLine?.Invoke($"统一服务 [{requestId}] 转发至 {targetUri.GetLeftPart(UriPartial.Path)}");
            if (intelEmbeddingRequest && json?["input"] is JsonArray inputs && inputs.Count > 1 && inputs.All(item => item is JsonValue value && value.TryGetValue<string>(out _)))
            {
                using (requestToken) await ForwardEmbeddingBatchAsync(context, targetUri, json, inputs, model!, requestToken.Token);
                return;
            }
            using (requestToken)
            using (var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), targetUri))
            {
                if (context.Request.HasEntityBody) request.Content = new ByteArrayContent(body);
                if (request.Content != null && context.Request.ContentType != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType);
                foreach (string? header in context.Request.Headers.AllKeys)
                    if (header != null && !header.Equals("Host", StringComparison.OrdinalIgnoreCase) && !header.Equals("Connection", StringComparison.OrdinalIgnoreCase) && !header.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !header.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && !header.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        request.Headers.TryAddWithoutValidation(header, context.Request.Headers.GetValues(header) ?? []);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken.Token);
                LogLine?.Invoke($"统一服务 [{requestId}] 后端响应 {(int)response.StatusCode}");
                loading?.Dispose(); loading = null;
                context.Response.StatusCode = (int)response.StatusCode;
                foreach (var header in response.Headers.Concat(response.Content.Headers))
                {
                    if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                    try { context.Response.Headers[header.Key] = string.Join(", ", header.Value); }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
                }
                if (response.Content.Headers.ContentType != null) context.Response.ContentType = response.Content.Headers.ContentType.ToString();
                if (response.Content.Headers.ContentLength is long length) context.Response.ContentLength64 = length; else context.Response.SendChunked = true;
                await response.Content.CopyToAsync(context.Response.OutputStream, requestToken.Token);
                if (startLuxLease != null && response.IsSuccessStatusCode) startLuxContainer?.MarkRequestCompleted();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException or OperationCanceledException or HttpListenerException or JsonException or KeyNotFoundException)
        {
            LogLine?.Invoke($"统一服务 [{requestId}] 请求失败：" + ex.Message);
            try
            {
                context.Response.StatusCode = ex is KeyNotFoundException ? 404 : ex is InvalidDataException or JsonException ? 400 : 502;
                await WriteJsonAsync(context, new JsonObject { ["error"] = new JsonObject { ["message"] = ex.Message } }, CancellationToken.None);
            }
            catch (Exception writeError) when (writeError is ObjectDisposedException or IOException or InvalidOperationException or HttpListenerException) { }
        }
        finally { startLuxLease?.Dispose(); loading?.Dispose(); try { context.Response.Close(); } catch (ObjectDisposedException) { } }
    }

    private async Task PrepareIntelModelAsync(string name, CancellationToken token)
    {
        if (intelNpu!.ActiveModel is string active && !string.Equals(active, intelNpu.GetBackendName(name), StringComparison.OrdinalIgnoreCase))
        {
            generation.Cancel();
            generation.Dispose();
            generation = new CancellationTokenSource();
        }
        await intelNpu.SetModelLoadedAsync(name, true, token);
    }

    private static string RewriteModelQuery(string rawUrl, string backendName)
    {
        int split = rawUrl.IndexOf('?');
        if (split < 0) return rawUrl;
        var parameters = rawUrl[(split + 1)..].Split('&');
        for (int i = 0; i < parameters.Length; i++)
        {
            int equals = parameters[i].IndexOf('=');
            string key = equals < 0 ? parameters[i] : parameters[i][..equals];
            if (string.Equals(Uri.UnescapeDataString(key.Replace('+', ' ')), "model", StringComparison.OrdinalIgnoreCase)) parameters[i] = key + "=" + Uri.EscapeDataString(backendName);
        }
        return rawUrl[..(split + 1)] + string.Join("&", parameters);
    }

    private async Task ForwardEmbeddingBatchAsync(HttpListenerContext context, Uri target, JsonObject original, JsonArray inputs, string model, CancellationToken token)
    {
        var vectors = new JsonArray();
        long promptTokens = 0, totalTokens = 0;
        for (int index = 0; index < inputs.Count; index++)
        {
            var body = (JsonObject)original.DeepClone();
            body["input"] = inputs[index]!.GetValue<string>();
            using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = JsonContent.Create(body) };
            foreach (string? header in context.Request.Headers.AllKeys)
                if (header != null && !header.Equals("Host", StringComparison.OrdinalIgnoreCase) && !header.Equals("Connection", StringComparison.OrdinalIgnoreCase) && !header.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !header.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && !header.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !header.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(header, context.Request.Headers.GetValues(header) ?? []);
            using var response = await embeddingClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
                await response.Content.CopyToAsync(context.Response.OutputStream, token);
                return;
            }
            var result = await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            if (result?["data"] is not JsonArray data || data.Count != 1 || data[0] is not JsonObject vector) throw new InvalidDataException("OVMS 嵌入响应格式无效。");
            var entry = (JsonObject)vector.DeepClone(); entry["index"] = index; vectors.Add(entry);
            promptTokens += result["usage"]?["prompt_tokens"]?.GetValue<long>() ?? 0;
            totalTokens += result["usage"]?["total_tokens"]?.GetValue<long>() ?? 0;
        }
        await WriteJsonAsync(context, new JsonObject { ["object"] = "list", ["model"] = model, ["data"] = vectors, ["usage"] = new JsonObject { ["prompt_tokens"] = promptTokens, ["total_tokens"] = totalTokens } }, token);
    }

    private static async Task WriteJsonAsync(HttpListenerContext context, JsonNode json, CancellationToken token)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, token);
    }

    public async Task StopAsync()
    {
        stopping?.Cancel(); generation.Cancel();
        if (networkListener != null) { await networkListener.StopAsync(); await networkListener.DisposeAsync(); networkListener = null; }
        listener?.Close();
        if (acceptLoop != null) await acceptLoop;
        Task[] pending; lock (sync) pending = requests.ToArray();
        await Task.WhenAll(pending);
        listener = null; acceptLoop = null; stopping?.Dispose(); stopping = null;
        generation.Dispose(); generation = new CancellationTokenSource(); activeBackend = null;
    }

    public async ValueTask DisposeAsync() { await StopAsync(); generation.Dispose(); switching.Dispose(); client.Dispose(); embeddingClient.Dispose(); }
}
