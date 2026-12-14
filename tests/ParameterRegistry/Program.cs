using LlamaManager.Domain;
using LlamaManager.Infrastructure;
using System.Net.Http.Json;

{
    var mockPort = FreeLoopbackPort();
    var ingressPort = FreeLoopbackPort();
    while (ingressPort == mockPort) ingressPort = FreeLoopbackPort();
    using var mock = new System.Net.HttpListener();
    using var ingress = new System.Net.HttpListener();
    mock.Prefixes.Add($"http://127.0.0.1:{mockPort}/");
    ingress.Prefixes.Add($"http://127.0.0.1:{ingressPort}/");
    mock.Start(); ingress.Start();
    using var gpu = new ServerController();
    await using var amd = new FastFlowLmProxy();
    await using var proxy = new UnifiedProxy(gpu, amd);
    var backend = Task.Run(async () =>
    {
        for (int i = 0; i < 2; i++)
        {
            var context = await mock.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
            byte[] payload = System.Text.Encoding.UTF8.GetBytes("{\"data\":[{\"embedding\":[1,2],\"index\":0}],\"usage\":{\"prompt_tokens\":2,\"total_tokens\":2}}");
            using var buffer = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) await gzip.WriteAsync(payload);
            context.Response.Headers["Content-Encoding"] = "gzip";
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = buffer.Length;
            await context.Response.OutputStream.WriteAsync(buffer.ToArray());
            context.Response.Close();
        }
    });
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
    client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
    var incoming = client.PostAsJsonAsync($"http://127.0.0.1:{ingressPort}/v1/embeddings", new { model = "test", input = new[] { "a", "b" } });
    var received = await ingress.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
    var body = System.Text.Json.Nodes.JsonNode.Parse("{\"model\":\"test\",\"input\":[\"a\",\"b\"]}")!.AsObject();
    var method = typeof(UnifiedProxy).GetMethod("ForwardEmbeddingBatchAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    await (Task)method.Invoke(proxy, [received, new Uri($"http://127.0.0.1:{mockPort}/v1/embeddings"), body, body["input"]!.AsArray(), "test", CancellationToken.None])!;
    received.Response.Close();
    using var result = await incoming;
    var json = System.Text.Json.Nodes.JsonNode.Parse(await result.Content.ReadAsStringAsync())!;
    Check(result.IsSuccessStatusCode && json["data"]!.AsArray().Count == 2 && json["usage"]!["total_tokens"]!.GetValue<int>() == 4, "Compressed embedding responses must be decompressed and combined.");
    await backend;
}

{
    var dir = Path.Combine(Path.GetTempPath(), "llamapanel-intel-settings-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var store = new SettingsService(dir);
        var settings = new AppSettings { IntelNpuContextSize = 1024 };
        settings.IntelOvmsModelSettings[Path.Combine(dir, "model-a")] = new IntelOvmsModelSettings { InputLength = 2048 };
        settings.IntelOvmsModelSettings[Path.Combine(dir, "model-b")] = new IntelOvmsModelSettings { InputLength = 128, Pooling = "LAST", Truncate = true };
        settings.IntelOvmsModelNames[Path.Combine(dir, "model-a")] = "local-alias";
        await store.SaveAsync(settings);
        var loaded = await store.LoadAsync();
        Check(loaded.IntelOvmsModelSettings.Count == 2 && loaded.IntelOvmsModelSettings[Path.Combine(dir, "model-a")].InputLength == 2048 && loaded.IntelOvmsModelSettings[Path.Combine(dir, "model-b")].Pooling == "LAST" && loaded.IntelOvmsModelSettings[Path.Combine(dir, "model-b")].Truncate == true, "Per-model Intel settings must persist independently.");
        Check(loaded.IntelOvmsModelNames[Path.Combine(dir, "model-a")] == "local-alias", "Intel model display names must persist independently of model settings.");
        try { new IntelOvmsModelSettings { InputLength = 0 }.Validate(); throw new Exception("Zero must use inheritance, not a model override."); } catch (InvalidDataException) { }
        try { new IntelOvmsModelSettings { Pooling = "RANK" }.Validate(); throw new Exception("Unsupported pooling must be rejected."); } catch (InvalidDataException) { }
    }
    finally { Directory.Delete(dir, true); }
}

{
    var library = Path.Combine(Path.GetTempPath(), "llamapanel-ovms-scan-" + Guid.NewGuid().ToString("N"));
    var model = Path.Combine(library, "mini");
    Directory.CreateDirectory(model);
    try
    {
        await File.WriteAllTextAsync(Path.Combine(model, "config.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(model, "openvino_model.xml"), "");
        Check(IntelOvmsController.ScanModels(library).Count == 0, "Incomplete IR models must not be listed.");
        await File.WriteAllBytesAsync(Path.Combine(model, "openvino_model.bin"), [1, 2]);
        var models = IntelOvmsController.ScanModels(library);
        Check(models.Count == 1 && models[0].Name == "mini" && models[0].SizeBytes == 2, "OpenVINO model folders must be discovered.");
        Check(!models[0].IsEmbeddingModel && models[0].IsGenerationModel, "Generation models must retain their type.");
        Directory.CreateDirectory(Path.Combine(model, "1_Pooling"));
        await File.WriteAllTextAsync(Path.Combine(model, "1_Pooling", "config.json"), "{\"pooling_mode_lasttoken\":true}");
        Check(IntelOvmsController.ScanModels(library).Single().IsEmbeddingModel, "Pooling metadata must identify embedding models.");
        Check(IntelOvmsController.ScanModels(model).Single().Name == "mini", "A model directory can be selected directly.");
        var renamed = IntelOvmsController.ApplyModelNames(IntelOvmsController.ScanModels(library), new Dictionary<string, string> { [model] = "local-mini" }).Single();
        Check(renamed.Name == "local-mini" && renamed.NativeName == "mini" && renamed.IsEmbeddingModel, "Intel aliases must preserve the model identity and type.");
        var other = Path.Combine(library, "other");
        Directory.CreateDirectory(other);
        await File.WriteAllTextAsync(Path.Combine(other, "config.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(other, "openvino_model.xml"), "");
        await File.WriteAllTextAsync(Path.Combine(other, "openvino_model.bin"), "");
        try { IntelOvmsController.ApplyModelNames(IntelOvmsController.ScanModels(library), new Dictionary<string, string> { [model] = "other" }); throw new Exception("Duplicate Intel aliases must be rejected."); } catch (InvalidDataException) { }
    }
    finally { Directory.Delete(library, true); }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_INTEL_EMBEDDINGS") == "1")
{
    var modelDirectory = Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_MODELS")!;
    var dataDirectory = Path.Combine(Path.GetTempPath(), "llamapanel-embedding-test-" + Guid.NewGuid().ToString("N"));
    var config = new AppSettings { IntelNpuServerExePath = Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_SERVER")!, IntelNpuModelsDirectory = modelDirectory, IntelNpuContextSize = 128, IntelOvmsIdleUnloadSeconds = 5, Port = FreeLoopbackPort() };
    config.IntelOvmsModelSettings[modelDirectory] = new IntelOvmsModelSettings { InputLength = 64, Pooling = "LAST", Truncate = true };
    using var gpu = new ServerController(Path.Combine(dataDirectory, "gpu"));
    using var intel = new IntelOvmsController(Path.Combine(dataDirectory, "intel"));
    intel.LogLine += Console.WriteLine;
    await using var npu = new FastFlowLmProxy();
    await using var front = new UnifiedProxy(gpu, npu, intelNpu: intel);
    try
    {
        await intel.StartAsync(config);
        int? processId = intel.ProcessId;
        await front.StartAsync(config);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
        string modelName = Path.GetFileName(Path.TrimEndingDirectorySeparator(modelDirectory));
        var list = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync($"http://127.0.0.1:{config.Port}/v1/models"))!;
        var item = list["data"]!.AsArray().Single(entry => entry!["id"]!.GetValue<string>() == modelName)!;
        if (item["type"]!.GetValue<string>() != "embedding") throw new Exception("Embedding type must be exposed in the unified catalog.");
        async Task<double[]> Embed(string text)
        {
            using var response = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/v1/embeddings", new { model = modelName, input = text });
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new Exception($"Embedding failed: {response.StatusCode} {body}");
            return System.Text.Json.Nodes.JsonNode.Parse(body)!["data"]![0]!["embedding"]!.AsArray().Select(value => value!.GetValue<double>()).ToArray();
        }
        var first = await Embed("The capital of China is Beijing.");
        await intel.UpdateModelNamesAsync(new Dictionary<string, string> { [modelDirectory] = "local-embedding" });
        modelName = "local-embedding";
        var renamedList = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync($"http://127.0.0.1:{config.Port}/v1/models"))!;
        if (renamedList["data"]!.AsArray().Single()!["id"]!.GetValue<string>() != modelName || intel.ProcessId != processId) throw new Exception("Renaming a loaded embedding model must update the public catalog without restarting OVMS.");
        var similar = await Embed("Beijing is the capital city of China.");
        var unrelated = await Embed("A cat sleeps on the sofa.");
        using var longInput = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/v1/embeddings", new { model = modelName, input = string.Join(" ", Enumerable.Repeat("hello", 100)) });
        var longBody = await longInput.Content.ReadAsStringAsync();
        if (!longInput.IsSuccessStatusCode && !(longInput.StatusCode == System.Net.HttpStatusCode.BadRequest && longBody.Contains("longer than allowed"))) throw new Exception("Unexpected long-input response: " + longBody);
        var embeddingGraphs = Directory.GetFiles(Path.Combine(dataDirectory, "intel"), "graph.pbtxt", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
        if (!embeddingGraphs.Any(graph => graph.Contains("max_length: 64") && graph.Contains("pooling: LAST") && graph.Contains("truncate: true"))) throw new Exception("Embedding graph did not use per-model settings.");
        using (var batchResponse = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/v1/embeddings", new { model = modelName, input = new[] { "hello", "world" } }))
        {
            var batchBody = await batchResponse.Content.ReadAsStringAsync();
            var batch = System.Text.Json.Nodes.JsonNode.Parse(batchBody);
            if (!batchResponse.IsSuccessStatusCode || batch?["data"]?.AsArray().Count != 2 || batch["data"]![1]!["index"]!.GetValue<int>() != 1 || batch["model"]!.GetValue<string>() != modelName)
                throw new Exception("Embedding batch forwarding failed: " + batchBody);
        }
        static double Cosine(double[] left, double[] right) => left.Zip(right, (x, y) => x * y).Sum() / Math.Sqrt(left.Sum(x => x * x) * right.Sum(x => x * x));
        if (first.Length != 1024 || first.Any(value => !double.IsFinite(value)) || Cosine(first, similar) <= Cosine(first, unrelated)) throw new Exception("Embedding vectors or similarity order are invalid.");
        if (intel.ProcessId != processId) throw new Exception("Embedding request must keep OVMS resident.");
        await Task.Delay(TimeSpan.FromSeconds(8));
        await intel.CheckHealthAsync();
        if ((await front.GetModelStatesAsync())[modelName] != "loaded") throw new Exception("Embedding model must remain resident when idle unloading is unsafe.");
        var resumed = await Embed("The capital of China is Beijing.");
        if (Cosine(first, resumed) < 0.999 || intel.ProcessId != processId) throw new Exception("Embedding model did not remain usable in the same OVMS process.");
        await front.ChangeModelAsync(modelName, false);
        if (intel.ProcessId != processId) throw new Exception("Embedding unload must keep OVMS resident.");
        Console.WriteLine($"Embedding route passed: dimensions={first.Length}, similar={Cosine(first, similar):F4}, unrelated={Cosine(first, unrelated):F4}.");
    }
    finally { await front.StopAsync(); await intel.StopAsync(); }
}

{
    var refreshDirectory = Path.Combine(Path.GetTempPath(), "llamapanel-profile-refresh-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(refreshDirectory);
    try
    {
        var service = new ModelProfileService(refreshDirectory);
        var model = new ModelEntry("model-a", Path.Combine(refreshDirectory, "a.gguf"), 0, true, false);
        var other = new ModelEntry("model-b", Path.Combine(refreshDirectory, "b.gguf"), 0, true, false);
        await File.WriteAllTextAsync(Path.Combine(refreshDirectory, "model-profiles.json"), "");
        var created = await service.RefreshAsync([model]);
        Check(created.Count == 1 && (await service.LoadAsync()).Count == 1, "Refresh must rebuild an empty profile file.");
        await service.SaveAsync(new ModelProfile { Name = "model-a", ModelPath = model.Path, ContextSize = 16384 });
        var refreshed = await service.RefreshAsync([model, other]);
        Check(refreshed.Count == 2 && refreshed.Single(p => p.ModelPath == model.Path).ContextSize == 16384, "Refresh must preserve saved parameters and add new models.");
        var duplicate = new ModelEntry("model-a", Path.Combine(refreshDirectory, "c.gguf"), 0, true, false);
        Check((await service.RefreshAsync([duplicate])).Count == 2, "Refresh must not create conflicting model names.");
    }
    finally { Directory.Delete(refreshDirectory, true); }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_INTEL_NPU") == "1")
{
    var serverPath = Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_SERVER")!;
    var modelDirectory = Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_MODELS")!;
    var dataDirectory = Path.Combine(Path.GetTempPath(), "llamapanel-intel-test-" + Guid.NewGuid().ToString("N"));
    var config = new AppSettings { IntelNpuServerExePath = serverPath, IntelNpuModelsDirectory = modelDirectory, IntelNpuContextSize = 1024, IntelNpuLayers = 999, IntelOvmsIdleUnloadSeconds = int.TryParse(Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_INTEL_IDLE"), out var idleSeconds) ? idleSeconds : 0, Port = FreeLoopbackPort() };
    config.IntelOvmsModelSettings[modelDirectory] = new IntelOvmsModelSettings { InputLength = 512 };
    using var gpu = new ServerController(Path.Combine(dataDirectory, "gpu"));
    using var intel = new IntelOvmsController(Path.Combine(dataDirectory, "intel"));
    intel.LogLine += Console.WriteLine;
    await using var npu = new FastFlowLmProxy();
    await using var front = new UnifiedProxy(gpu, npu, intelNpu: intel);
    try
    {
        await intel.StartAsync(config);
        var residentProcess = intel.ProcessId ?? throw new Exception("OVMS must start before a model is requested.");
        await front.StartAsync(config);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
        System.Text.Json.Nodes.JsonArray models = new();
        for (int attempt = 0; attempt < 30 && models.Count == 0; attempt++)
        {
            var list = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync($"http://127.0.0.1:{config.Port}/v1/models"))!;
            models = list["data"]!.AsArray();
            if (models.Count == 0) await Task.Delay(500);
        }
        if (models.Count == 0 || models.Any(model => model!["owned_by"]?.GetValue<string>() != "intel-npu"))
            throw new Exception("Intel NPU models were not exposed by the unified proxy: " + models.ToJsonString());
        using var missing = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/models/load", new { model = "missing" });
        if (missing.StatusCode != System.Net.HttpStatusCode.NotFound) throw new Exception("Unknown Intel NPU model must be rejected.");
        if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_INTEL_INFERENCE") == "1")
        {
            var requestedName = Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_INTEL_MODEL");
            var modelName = requestedName ?? models[0]!["id"]!.GetValue<string>();
            using var inferenceTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            using var response = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/v1/chat/completions", new { model = modelName, messages = new[] { new { role = "user", content = "What is 2 + 3? Answer with just the number." } }, max_tokens = 128, temperature = 0 }, inferenceTimeout.Token);
            var content = await response.Content.ReadAsStringAsync(inferenceTimeout.Token);
            var reply = System.Text.Json.Nodes.JsonNode.Parse(content)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (!response.IsSuccessStatusCode || reply?.Trim() != "5") throw new Exception($"Intel NPU inference failed: {response.StatusCode} {content}");
            var generatedGraphs = Directory.GetFiles(Path.Combine(dataDirectory, "intel"), "graph.pbtxt", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
            if (!generatedGraphs.Any(graph => graph.Contains("MAX_PROMPT_LEN") && graph.Contains("512"))) throw new Exception("Generation graph did not use per-model input length.");
            Console.WriteLine("Intel NPU inference passed: " + content);
            await intel.CheckHealthAsync();
            var loaded = await front.GetModelStatesAsync();
            if (loaded[modelName] != "loaded") throw new Exception("Intel NPU model must be marked loaded after inference.");
            if (intel.ProcessId != residentProcess) throw new Exception("Model load must not restart OVMS.");
            await intel.UpdateModelNamesAsync(new Dictionary<string, string> { [modelDirectory] = "local-minicpm" });
            modelName = "local-minicpm";
            if (!(await front.GetModelStatesAsync()).ContainsKey(modelName) || intel.ProcessId != residentProcess) throw new Exception("Renaming a loaded model must update its public identity without restarting OVMS.");
            if (config.IntelOvmsIdleUnloadSeconds > 0)
            {
                var deadline = DateTime.UtcNow.AddSeconds(45);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(1000);
                    await intel.CheckHealthAsync();
                    if ((await front.GetModelStatesAsync())[modelName] == "sleeping") break;
                }
                if ((await front.GetModelStatesAsync())[modelName] != "sleeping") throw new Exception("Intel NPU model did not idle-unload.");
                using var resumed = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/v1/chat/completions", new { model = modelName, messages = new[] { new { role = "user", content = "What is 2 + 3? Answer with just the number." } }, max_tokens = 128, temperature = 0 }, inferenceTimeout.Token);
                var resumedBody = await resumed.Content.ReadAsStringAsync(inferenceTimeout.Token);
                var resumedReply = System.Text.Json.Nodes.JsonNode.Parse(resumedBody)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
                if (!resumed.IsSuccessStatusCode || resumedReply?.Trim() != "5") throw new Exception("Intel NPU model did not resume: " + resumedBody);
                if (intel.ProcessId != residentProcess) throw new Exception("Idle unload and reload must not restart OVMS.");
            }
            using var unload = await client.PostAsJsonAsync($"http://127.0.0.1:{config.Port}/models/unload", new { model = modelName });
            unload.EnsureSuccessStatusCode();
            var unloaded = await front.GetModelStatesAsync();
            if (unloaded[modelName] != "unloaded") throw new Exception("Intel NPU model must be marked unloaded after unload.");
            if (intel.ProcessId != residentProcess) throw new Exception("Manual unload must not stop OVMS.");
            await intel.UpdateModelSettingsAsync(modelDirectory, new IntelOvmsModelSettings { InputLength = 768 });
            await front.ChangeModelAsync(modelName, true);
            var refreshedGraphs = Directory.GetFiles(Path.Combine(dataDirectory, "intel"), "graph.pbtxt", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
            if (!refreshedGraphs.Any(graph => graph.Contains("MAX_PROMPT_LEN") && graph.Contains("768"))) throw new Exception("Updated model settings must generate a fresh graph after reload.");
            await front.ChangeModelAsync(modelName, false);
            var secondName = Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_INTEL_SWITCH");
            if (!string.IsNullOrWhiteSpace(secondName))
            {
                await front.ChangeModelAsync(modelName, true);
                await front.ChangeModelAsync(secondName, true);
                if (intel.ProcessId != residentProcess || intel.ActiveModel != secondName)
                    throw new Exception("Switching Intel models must keep the OVMS process running.");
                await front.ChangeModelAsync(secondName, false);
            }
        }
        Console.WriteLine($"Intel NPU server and unified catalog passed: {models.Count} models.");
    }
    finally { await front.StopAsync(); await intel.StopAsync(); }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_EMBEDDING") == "1")
{
    using var gpu = new ServerController();
    await using var npu = new FastFlowLmProxy();
    await using var front = new UnifiedProxy(gpu, npu);
    var config = new AppSettings { FastFlowLmExePath = @"D:\fastflowLM\flm.exe", FastFlowLmModelsDirectory = @"D:\Documents\flm_models", FastFlowLmPort = 52637, Port = 52638, FastFlowLmIdleShutdownSeconds = 0 };
    try
    {
        await npu.StartAsync(config);
        await front.StartAsync(config);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(4) };
        for (int i = 0; i < 2; i++)
        {
            using var response = await client.PostAsJsonAsync("http://127.0.0.1:52638/v1/embeddings", new { model = "Embedding-Gemma-300M-NPU2", input = "The quick brown fox jumps over the lazy dog." });
            var content = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new Exception($"Embedding request failed: {response.StatusCode} {content}");
            var result = System.Text.Json.Nodes.JsonNode.Parse(content)!;
            if (result["data"]![0]!["embedding"]!.AsArray().Count != 768) throw new Exception("Expected a 768-dimensional embedding.");
            if (!(await npu.GetLoadedModelTagsAsync()).Contains("embed-gemma:300m")) throw new Exception("Embedding model was not reported as loaded.");
        }
        Console.WriteLine("NPU embedding inference and loaded status passed twice.");
    }
    finally { await front.StopAsync(); await npu.StopAsync(); }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_D3") == "1")
{
    using var gpu = new ServerController();
    await using var npu = new FastFlowLmProxy();
    await using var front = new UnifiedProxy(gpu, npu);
    var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
    npu.LogLine += logs.Enqueue;
    var config = new AppSettings { FastFlowLmExePath = @"D:\fastflowLM\flm.exe", FastFlowLmModelsDirectory = @"D:\Documents\flm_models", FastFlowLmPort = 52635, Port = 52636, FastFlowLmIdleShutdownSeconds = 0, FastFlowLmModelNames = new() { [@"D:\Documents\flm_models\D3-Flash-NPU2"] = "D3-local" } };
    try
    {
        await npu.StartAsync(config);
        await front.StartAsync(config);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };
        const string body = "{\"model\":\"D3-local\",\"state\":\"The order arrived damaged.\",\"questions\":{\"route\":{\"type\":\"choice\",\"criteria\":{\"returns\":\"Refunds and replacements\",\"billing\":\"Payments\",\"general\":null}}}}";
        using var response = await client.PostAsync("http://127.0.0.1:52636/v1/systemone", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        var result = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new Exception($"D3 request failed: {response.StatusCode} {result}\n{string.Join("\n", logs)}");
        Console.WriteLine("D3 result: " + result);
        var loaded = await npu.GetLoadedModelTagsAsync();
        if (!loaded.Contains("d3:flash")) throw new Exception("Loaded D3 was not reported by the status API.");
        var models = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52636/models"))!;
        if (models["data"]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == "D3-local")!["status"]!["value"]!.GetValue<string>() != "loaded") throw new Exception("Unified model list did not report D3 as loaded.");
        using (var unload = await client.PostAsJsonAsync("http://127.0.0.1:52636/models/unload", new { model = "D3-local" })) unload.EnsureSuccessStatusCode();
        if ((await npu.GetLoadedModelTagsAsync()).Contains("d3:flash")) throw new Exception("D3 remained loaded after unload.");
        using (var load = await client.PostAsJsonAsync("http://127.0.0.1:52636/models/load", new { model = "D3-local" })) load.EnsureSuccessStatusCode();
        if (!(await npu.GetLoadedModelTagsAsync()).Contains("d3:flash")) throw new Exception("Explicit D3 load was not reported.");
        using (var unload = await client.PostAsJsonAsync("http://127.0.0.1:52636/models/unload", new { model = "D3-local" })) unload.EnsureSuccessStatusCode();
        Console.WriteLine("D3 System One load, inference, status, and unload passed.");
    }
    finally { await front.StopAsync(); await npu.StopAsync(); }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_UNIFIED") == "1")
{
    var testDirectory = Path.Combine(Path.GetTempPath(), "llamapanel-unified-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(testDirectory);
    var config = new AppSettings { ServerExePath = @"D:\llamacpp\llama-server.exe", ModelsDirectory = @"D:\Documents\llama_models", GpuLayers = 0, ContextSize = 2048, MaxLoadedModels = 1, FastFlowLmExePath = @"D:\fastflowLM\flm.exe", FastFlowLmModelsDirectory = @"D:\Documents\flm_models", FastFlowLmPort = 52629, Port = 52630, FastFlowLmIdleShutdownSeconds = 0, FastFlowLmModelNames = new() { [@"D:\Documents\flm_models\Gemma4-E2B-IT-NPU2"] = "local-gemma" } };
    using var gpu = new ServerController(testDirectory);
    await using var npu = new FastFlowLmProxy();
    int startLuxPort;
    do { startLuxPort = FreeLoopbackPort(); } while (startLuxPort is 52629 or 52630);
    using var startLuxMock = new System.Net.HttpListener();
    startLuxMock.Prefixes.Add($"http://127.0.0.1:{startLuxPort}/");
    startLuxMock.Start();
    await using var front = new UnifiedProxy(gpu, npu, startLuxBaseUri: new Uri($"http://127.0.0.1:{startLuxPort}/"));
    front.LogLine += Console.WriteLine;
    try
    {
        var sourceModels = await new ModelLibraryService().ScanAsync(config.ModelsDirectory);
        var startLuxSource = sourceModels.Single(model => model.NativeName == "StartLux-Decision-v1.1-4B-Instant-GGUF");
        await new ModelProfileService(testDirectory).SaveAsync(new ModelProfile { Name = "startlux-local-alias", ModelPath = startLuxSource.Path });
        await npu.StartAsync(config);
        await gpu.StartAsync(config, internalOnly: true);
        await front.StartAsync(config);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };
        using (var directProps = await client.GetAsync($"http://127.0.0.1:{gpu.BackendPort}/props"))
        using (var routedProps = await client.GetAsync("http://127.0.0.1:52630/props"))
        {
            directProps.EnsureSuccessStatusCode();
            routedProps.EnsureSuccessStatusCode();
            if (routedProps.Content.Headers.ContentType?.MediaType != "application/json" ||
                !System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(await directProps.Content.ReadAsStringAsync()), System.Text.Json.Nodes.JsonNode.Parse(await routedProps.Content.ReadAsStringAsync())))
                throw new Exception("Model-less /props must preserve llama-server's JSON response and content type.");
        }
        var hostAddress = System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())
            .First(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(address));
        using (var hostRequest = new HttpRequestMessage(HttpMethod.Get, $"http://{hostAddress}:52630/props"))
        {
            hostRequest.Headers.Host = "host.wslc.internal:52630";
            using var hostResponse = await client.SendAsync(hostRequest);
            hostResponse.EnsureSuccessStatusCode();
            if (hostResponse.Content.Headers.ContentType?.MediaType != "application/json") throw new Exception("Container host /props did not return JSON.");
        }
        var list = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52630/models"))!;
        _ = await client.GetStringAsync("http://localhost:52630/health");
        var ids = list["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToArray();
        var gpuName = ids.Single(name => name == "startlux-local-alias");
        var npuName = ids.Single(name => name == "local-gemma");
        if (list["data"]!.AsArray().Single(model => model!["id"]!.GetValue<string>() == gpuName)!["type"]!.GetValue<string>() != "decision" ||
            list["data"]!.AsArray().Single(model => model!["id"]!.GetValue<string>() == npuName)!["type"]!.GetValue<string>() != "llm")
            throw new Exception("Unified /models did not report decision and generation model types.");
        var d3 = list["data"]!.AsArray().FirstOrDefault(model => model!["id"]!.GetValue<string>() == "D3-Flash-NPU2");
        if (d3 != null && d3["type"]!.GetValue<string>() != "decision") throw new Exception("D3 must be marked as a decision model.");
        var v1List = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52630/v1/models"))!;
        if (v1List["data"]!.AsArray().Single(model => model!["id"]!.GetValue<string>() == gpuName)!["type"]!.GetValue<string>() != "decision")
            throw new Exception("Unified /v1/models did not report the model type.");
        using (var unknown = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/load", new { model = "missing-model" }))
            if (unknown.StatusCode != System.Net.HttpStatusCode.NotFound) throw new Exception("Unknown model must be rejected.");
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/load", new { model = npuName })) response.EnsureSuccessStatusCode();
        var afterNpuLoad = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52630/models"))!;
        if (afterNpuLoad["data"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == npuName)!["status"]!["value"]!.GetValue<string>() != "loaded") throw new Exception("NPU loaded state was not reported.");
        using (var npuInference = await client.PostAsJsonAsync("http://127.0.0.1:52630/v1/chat/completions", new { model = npuName, messages = new[] { new { role = "user", content = "Say hello." } }, max_tokens = 16 }))
        {
            npuInference.EnsureSuccessStatusCode();
            if (!(await npuInference.Content.ReadAsStringAsync()).Contains("choices")) throw new Exception("NPU inference did not return choices.");
        }
        using (var invalidDecision = await client.PostAsJsonAsync("http://127.0.0.1:52630/v1/systemone", new { model = "missing-decision" }))
            if (invalidDecision.StatusCode != System.Net.HttpStatusCode.NotFound) throw new Exception("Unknown decision models must be rejected.");
        using var nestedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var mockResponse = Task.Run(async () =>
        {
            var request = await startLuxMock.GetContextAsync().WaitAsync(nestedTimeout.Token);
            try
            {
                using var requestReader = new StreamReader(request.Request.InputStream);
                var startLuxBody = System.Text.Json.Nodes.JsonNode.Parse(await requestReader.ReadToEndAsync())!;
                if (startLuxBody["model"]!.GetValue<string>() != "StartLux-Decision-v1.1-4B-Instant-GGUF") throw new Exception("StartLux alias was not mapped to the container model name.");
                using var nested = await client.PostAsJsonAsync("http://127.0.0.1:52630/completion", new { model = "StartLux-Decision-v1.1-4B-Instant-GGUF", prompt = "Hello", n_predict = 1 }, nestedTimeout.Token);
                nested.EnsureSuccessStatusCode();
                byte[] reply = System.Text.Encoding.UTF8.GetBytes("{\"result\":\"ok\"}");
                request.Response.ContentType = "application/json";
                request.Response.ContentLength64 = reply.Length;
                await request.Response.OutputStream.WriteAsync(reply, nestedTimeout.Token);
            }
            catch { request.Response.StatusCode = 500; throw; }
            finally { request.Response.Close(); }
        });
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/v1/systemone", new { model = gpuName }, nestedTimeout.Token))
        {
            response.EnsureSuccessStatusCode();
            if (!(await response.Content.ReadAsStringAsync()).Contains("ok")) throw new Exception("StartLux nested call failed.");
        }
        await mockResponse;
        var statesAfterStartLux = await gpu.GetModelStatesAsync();
        if (!statesAfterStartLux.TryGetValue(gpuName, out var startLuxState) || startLuxState is not ("loaded" or "loading"))
        {
            using var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/load", new { model = gpuName });
            response.EnsureSuccessStatusCode();
        }
        var afterGpuLoad = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52630/models"))!;
        if (afterGpuLoad["data"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == npuName)!["status"]!["value"]!.GetValue<string>() != "unloaded") throw new Exception("NPU model remained loaded after switching to GPU.");
        using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        while (!(await gpu.GetModelStatesAsync(wait.Token)).TryGetValue(gpuName, out var state) || state != "loaded") await Task.Delay(500, wait.Token);
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/unload", new { model = gpuName })) response.EnsureSuccessStatusCode();
        while (!(await gpu.GetModelStatesAsync(wait.Token)).TryGetValue(gpuName, out var unloadedState) || unloadedState != "unloaded") await Task.Delay(500, wait.Token);
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/load", new { model = gpuName })) response.EnsureSuccessStatusCode();
        while (!(await gpu.GetModelStatesAsync(wait.Token)).TryGetValue(gpuName, out var reloadedState) || reloadedState != "loaded") await Task.Delay(500, wait.Token);
        using (var directCompletion = await client.PostAsJsonAsync($"http://127.0.0.1:{gpu.BackendPort}/v1/completion", new { model = gpuName, prompt = "Hello", max_tokens = 1 }))
        using (var routedCompletion = await client.PostAsJsonAsync("http://127.0.0.1:52630/v1/completion", new { model = gpuName, prompt = "Hello", max_tokens = 1 }))
        {
            if (directCompletion.StatusCode != routedCompletion.StatusCode) throw new Exception("Singular completion was not routed to llama-server.");
        }
        using (var directLegacy = await client.PostAsJsonAsync($"http://127.0.0.1:{gpu.BackendPort}/completion", new { model = gpuName, prompt = "Hello", n_predict = 1 }))
        using (var routedLegacy = await client.PostAsJsonAsync("http://127.0.0.1:52630/completion", new { model = gpuName, prompt = "Hello", n_predict = 1 }))
        {
            Console.WriteLine("llama-server /completion status: " + (int)directLegacy.StatusCode);
            directLegacy.EnsureSuccessStatusCode();
            if (directLegacy.StatusCode != routedLegacy.StatusCode) throw new Exception("Legacy completion was not routed to llama-server unchanged.");
        }
        using (var tokenResponse = await client.PostAsJsonAsync("http://127.0.0.1:52630/tokenize", new { model = gpuName, content = "Hello", add_special = false, parse_special = true }))
        {
            tokenResponse.EnsureSuccessStatusCode();
            var tokens = System.Text.Json.Nodes.JsonNode.Parse(await tokenResponse.Content.ReadAsStringAsync())!["tokens"]!.AsArray().Select(token => token!.GetValue<int>()).ToArray();
            using var probabilityResponse = await client.PostAsJsonAsync("http://127.0.0.1:52630/completion", new { model = gpuName, prompt = tokens, n_predict = 1, n_probs = 5, post_sampling_probs = true, top_k = 5, cache_prompt = false });
            probabilityResponse.EnsureSuccessStatusCode();
            var probabilities = System.Text.Json.Nodes.JsonNode.Parse(await probabilityResponse.Content.ReadAsStringAsync())!;
            if ((probabilities["completion_probabilities"] ?? probabilities["probs"]) is not System.Text.Json.Nodes.JsonArray rows || rows.Count == 0)
                throw new Exception("StartLux-style /completion returned no token probabilities.");
        }
        using var streamingRequest = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:52630/v1/chat/completions") { Content = JsonContent.Create(new { model = gpuName, messages = new[] { new { role = "user", content = "Count slowly from one to one thousand." } }, max_tokens = 512, stream = true }) };
        using var streamingReply = await client.SendAsync(streamingRequest, HttpCompletionOption.ResponseHeadersRead, wait.Token);
        streamingReply.EnsureSuccessStatusCode();
        await using var stream = await streamingReply.Content.ReadAsStreamAsync(wait.Token);
        var chunk = new byte[256];
        if (await stream.ReadAsync(chunk, wait.Token) == 0) throw new Exception("GPU streaming response ended before switching.");
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/load", new { model = npuName })) response.EnsureSuccessStatusCode();
        if ((await gpu.GetModelStatesAsync()).Values.Any(state => state is "loaded" or "loading" or "sleeping")) throw new Exception("GPU model remained resident after switching to NPU.");
        try { while (await stream.ReadAsync(chunk, wait.Token) > 0) { } }
        catch (HttpRequestException) { }
        catch (IOException) { }
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/unload", new { model = npuName })) response.EnsureSuccessStatusCode();
        await front.StopAsync();
        await gpu.StopAsync();
        await front.StartAsync(config);
        var npuOnly = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52630/models"))!;
        if (!npuOnly["data"]!.AsArray().Any(model => model!["id"]!.GetValue<string>() == npuName) || npuOnly["data"]!.AsArray().Any(model => model!["id"]!.GetValue<string>() == gpuName)) throw new Exception("NPU-only catalog is incorrect.");
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/load", new { model = npuName })) response.EnsureSuccessStatusCode();
        using (var response = await client.PostAsJsonAsync("http://127.0.0.1:52630/models/unload", new { model = npuName })) response.EnsureSuccessStatusCode();
        await front.StopAsync();
        await npu.StopAsync();
        await gpu.StartAsync(config, internalOnly: true);
        await front.StartAsync(config);
        var gpuOnly = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("http://127.0.0.1:52630/models"))!;
        if (!gpuOnly["data"]!.AsArray().Any(model => model!["id"]!.GetValue<string>() == gpuName) || gpuOnly["data"]!.AsArray().Any(model => model!["id"]!.GetValue<string>() == npuName)) throw new Exception("GPU-only catalog is incorrect.");
        Console.WriteLine("Unified catalog and bidirectional model switching passed.");
    }
    finally
    {
        await front.StopAsync();
        await npu.StopAsync();
        await gpu.StopAsync();
        Directory.Delete(testDirectory, true);
    }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_FLM") == "1")
{
    await using var proxy = new FastFlowLmProxy();
    var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
    proxy.LogLine += events.Enqueue;
    await proxy.StartAsync(new AppSettings { FastFlowLmExePath = @"D:\fastflowLM\flm.exe", FastFlowLmModelsDirectory = @"D:\Documents\flm_models", FastFlowLmPort = 52627, FastFlowLmIdleShutdownSeconds = 3, FastFlowLmModelNames = new() { [@"D:\Documents\flm_models\Gemma4-E2B-IT-NPU2"] = "local-gemma" } });
    await proxy.LoadModelAsync("local-gemma");
    await proxy.UnloadModelsAsync();
    using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    string modelList = await client.GetStringAsync("http://127.0.0.1:52627/v1/models");
    if (!modelList.Contains("local-gemma") || modelList.Contains("gemma4-it:e2b")) throw new Exception("Proxy model list does not expose the local alias: " + modelList);
    using var content = new StringContent("{\"model\":\"local-gemma\",\"messages\":[{\"role\":\"user\",\"content\":\"Say hello.\"}],\"max_tokens\":16}", System.Text.Encoding.UTF8, "application/json");
    using var reply = await client.PostAsync("http://127.0.0.1:52627/v1/chat/completions", content);
    string body = await reply.Content.ReadAsStringAsync();
    if (!reply.IsSuccessStatusCode || !body.Contains("choices")) throw new Exception($"FLM inference failed: {reply.StatusCode} {body}\n{string.Join("\n", events)}");
    await Task.Delay(8000);
    if (!events.Any(e => e.Contains("空闲超时"))) throw new Exception("FLM did not restart after idle timeout: " + string.Join("\n", events));
    using var secondContent = new StringContent("{\"model\":\"local-gemma\",\"messages\":[{\"role\":\"user\",\"content\":\"Say hello.\"}],\"max_tokens\":16,\"stream\":true}", System.Text.Encoding.UTF8, "application/json");
    using var secondReply = await client.PostAsync("http://127.0.0.1:52627/v1/chat/completions", secondContent);
    string stream = await secondReply.Content.ReadAsStringAsync();
    if (!secondReply.IsSuccessStatusCode || !stream.Contains("[DONE]")) throw new Exception("FLM streaming after restart failed: " + stream);
    await proxy.StopAsync();
    Console.WriteLine("FLM proxy inference and idle restart passed.");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Reject(Action action)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new Exception("Invalid input was accepted.");
}

var gpuAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["my-startlux"] = "StartLux-Decision-v1.1-4B-Instant-GGUF" };
Check(UnifiedModelRouting.GetStartLuxModel("my-startlux", gpuAliases) == "StartLux-Decision-v1.1-4B-Instant-GGUF", "StartLux aliases must resolve to their original model name.");
Check(UnifiedModelRouting.GetStartLuxModel("StartLux-Decision-v1.1-9B-Instant-GGUF", gpuAliases) != null, "Both StartLux models must be recognized.");
Check(UnifiedModelRouting.GetStartLuxModel("D3-Flash-NPU2", gpuAliases) == null, "Other decision models must not route to StartLux.");
Check(StartLuxContainer.AreModelsResident(new Dictionary<string, string> { ["my-startlux"] = "loaded" }, gpuAliases) == true, "A loaded StartLux alias must be recognized.");
Check(StartLuxContainer.AreModelsResident(new Dictionary<string, string> { ["my-startlux"] = "unloaded" }, gpuAliases) == false, "An unloaded StartLux model must be recognized.");
Check(StartLuxContainer.AreModelsResident(new Dictionary<string, string> { ["my-startlux"] = "unloaded", ["StartLux-Decision-v1.1-9B-Instant-GGUF"] = "loading" }, gpuAliases) == true, "A loading StartLux model must keep the container running.");
Check(StartLuxContainer.AreModelsResident(new Dictionary<string, string> { ["my-startlux"] = "unknown" }, gpuAliases) == null, "An unknown model state must not be treated as eviction.");
Check(StartLuxContainer.AreModelsResident(new Dictionary<string, string>(), gpuAliases) == null, "A missing model catalog must not be treated as eviction.");
var decisionRoutes = new[] { new FastFlowLmModelMapping("D3 local", "d3:flash", "D3", true), new FastFlowLmModelMapping("D3 mini", "d3:mini", "mini", true), new FastFlowLmModelMapping("chat", "chat:1", "chat") };
Check(UnifiedModelRouting.ResolveDecisionModel("D3 local", decisionRoutes).Tag == "d3:flash", "Decision model aliases must select the correct tag.");
Check(UnifiedModelRouting.ResolveDecisionModel(null, decisionRoutes, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "d3:mini" }).Tag == "d3:mini", "A loaded decision model must be selected when no model is specified.");
Check(UnifiedModelRouting.ResolveDecisionModel(null, decisionRoutes.Take(1)).Tag == "d3:flash", "A single local decision model must be selected automatically.");
try { UnifiedModelRouting.ResolveDecisionModel(null, decisionRoutes); throw new Exception("Ambiguous decision models must be rejected."); }
catch (InvalidDataException) { }
try { UnifiedModelRouting.ResolveDecisionModel("chat", decisionRoutes); throw new Exception("A chat model must not be used as a decision model."); }
catch (KeyNotFoundException) { }

static int FreeLoopbackPort()
{
    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    probe.Start();
    try { return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; }
    finally { probe.Stop(); }
}

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_STARTLUX") == "1")
{
    var mockPort = FreeLoopbackPort();
    int frontPort;
    do { frontPort = FreeLoopbackPort(); } while (frontPort == mockPort);
    using var mock = new System.Net.HttpListener();
    using var fakeGpu = new ServerController();
    await using var fakeNpu = new FastFlowLmProxy();
    var container = new FakeStartLuxContainer();
    await using var testFront = new UnifiedProxy(fakeGpu, fakeNpu, startLuxBaseUri: new Uri($"http://127.0.0.1:{mockPort}/"), startLuxContainer: container);
    mock.Prefixes.Add($"http://127.0.0.1:{mockPort}/");
    mock.Start();
    using (var readinessClient = new HttpClient(new HttpClientHandler { UseProxy = false }))
    {
        var readyTask = StartLuxContainer.WaitUntilReadyAsync(readinessClient, new Uri($"http://127.0.0.1:{mockPort}/v1/systemone"), CancellationToken.None);
        var firstProbe = await mock.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        firstProbe.Response.StatusCode = 503;
        firstProbe.Response.Close();
        var secondProbe = await mock.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(!readyTask.IsCompleted, "StartLux must keep waiting after a non-ready HTTP response.");
        secondProbe.Response.StatusCode = 405;
        secondProbe.Response.Close();
        await readyTask.WaitAsync(TimeSpan.FromSeconds(10));
    }
    await testFront.StartAsync(new AppSettings { Port = frontPort });
    using var mockClient = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
    foreach (var modelName in new[] { "StartLux-Decision-v1.1-4B-Instant-GGUF", "StartLux-Decision-v1.1-9B-Instant-GGUF" })
    {
        var responseTask = mockClient.PostAsJsonAsync($"http://127.0.0.1:{frontPort}/v1/systemone?source=test", new { model = modelName, payload = "keep-this" });
        var received = await mock.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(container.Active == 1, "StartLux must hold its container lease while forwarding.");
        using var reader = new StreamReader(received.Request.InputStream);
        var requestBody = System.Text.Json.Nodes.JsonNode.Parse(await reader.ReadToEndAsync())!;
        Check(received.Request.RawUrl == "/v1/systemone?source=test" && requestBody["model"]!.GetValue<string>() == modelName && requestBody["payload"]!.GetValue<string>() == "keep-this", "StartLux must receive the original path, model, and payload.");
        byte[] reply = System.Text.Encoding.UTF8.GetBytes("{\"result\":\"ok\"}");
        received.Response.StatusCode = 201;
        received.Response.ContentType = "application/json";
        received.Response.Headers["X-StartLux-Test"] = "forwarded";
        received.Response.ContentLength64 = reply.Length;
        await received.Response.OutputStream.WriteAsync(reply);
        received.Response.Close();
        using var forwarded = await responseTask;
        Check((int)forwarded.StatusCode == 201 && forwarded.Headers.GetValues("X-StartLux-Test").Single() == "forwarded" && (await forwarded.Content.ReadAsStringAsync()).Contains("ok"), "StartLux response must pass through unchanged.");
        Check(container.Active == 0, "StartLux must release its container lease after the response.");
    }
    using var other = await mockClient.PostAsJsonAsync($"http://127.0.0.1:{frontPort}/v1/systemone", new { model = "D3-Flash-NPU2" });
    Check(other.StatusCode == System.Net.HttpStatusCode.NotFound, "Unavailable decision models must not route to StartLux.");
}

Check(ModelParameterRegistry.GpuLayers.ParseInput(0) == 0, "Zero GPU layers must remain explicit.");
Check(ModelParameterRegistry.GpuLayers.ParseInput(-1) == null, "GPU inheritance was not preserved.");
Check(ModelParameterRegistry.Batch.ParseInput(0) == null, "Batch inheritance was not preserved.");
Reject(() => ModelParameterRegistry.Batch.ParseInput(1.5));
Reject(() => ModelParameterRegistry.Parallel.ParseInput(1025));
Reject(() => ModelParameterRegistry.Validate(new ModelProfile { BatchSize = 32, MicroBatchSize = 64 }));

var syclDevices = ServerDeviceProbe.ParseDevices("Available devices:\n  SYCL0: Intel Arc B580 (12118 MiB, 12078 MiB free)\n  SYCL1: Intel Graphics (27699 MiB, 25552 MiB free)\n");
var openVinoDevices = ServerDeviceProbe.ParseDevices("OPENVINO0: GGML_OPENVINO_DEVICE=CPU\nOPENVINO1: GGML_OPENVINO_DEVICE=NPU\nOPENVINO2: GGML_OPENVINO_DEVICE=GPU.0\n");
Check(ServerDeviceProbe.SelectIntelNpu(openVinoDevices)?.Name == "OPENVINO1", "Intel NPU selection must use the OpenVINO device mapping.");
Check(ServerDeviceProbe.SelectIntelNpu(syclDevices) == null, "A non-OpenVINO backend must not be treated as an Intel NPU.");
Check(ServerDeviceProbe.OpenVinoDevice(openVinoDevices[2]) == "GPU.0", "OpenVINO GPU mapping must remain supported.");
Check(ServerDeviceProbe.SelectDevices(syclDevices, true).Select(d => d.Name).SequenceEqual(["SYCL0", "SYCL1"]), "Both SYCL devices must be selected when enabled.");
Check(ServerDeviceProbe.SelectDevices(syclDevices).Single().Name == "SYCL0", "Multi-GPU must be disabled by default.");
Check(ServerDeviceProbe.SelectDevices(syclDevices.Take(1).ToArray()).Single().Name == "SYCL0", "A single SYCL device must remain usable.");
var otherDevices = ServerDeviceProbe.ParseDevices("CUDA0: GPU (8000 MiB, 7000 MiB free)\nCUDA1: GPU (12000 MiB, 11000 MiB free)");
Check(ServerDeviceProbe.SelectDevices(otherDevices).Single().Name == "CUDA1", "Non-SYCL selection must retain its existing behavior.");
Check(ServerDeviceProbe.SelectDevices(otherDevices, enableCudaMultiGpu: true).Select(d => d.Name).SequenceEqual(["CUDA0", "CUDA1"]), "Both CUDA devices must be selected when enabled.");
Check(ServerDeviceProbe.SelectDevices(otherDevices.Take(1).ToArray(), enableCudaMultiGpu: true).Single().Name == "CUDA0", "A single CUDA device must remain usable.");

var directory = Path.Combine(Path.GetTempPath(), "llama-parameters-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var decisionDirectory = Path.Combine(directory, "decision-catalog");
    var defaultDecisionPath = Path.Combine(AppContext.BaseDirectory, "Assets", "decision-models.json");
    var decisions = await DecisionModelCatalog.LoadOrCreateAsync(decisionDirectory, defaultDecisionPath);
    Check(decisions.Count == 3 && decisions.Contains("startlux-decision-v1.1-4b-instant-gguf") && decisions.Contains("StartLux-Decision-v1.1-9B-Instant-GGUF") && decisions.Contains("D3-Flash-NPU2"), "The default decision catalog must contain the three known models.");
    Check(!decisions.Contains("ordinary-model"), "Models outside the catalog must be generation models.");
    var renamedModel = new ModelEntry("StartLux-Decision-v1.1-4B-Instant-GGUF", Path.Combine(directory, "model.gguf"), 0, true, false) { IsDecisionModel = decisions.Contains("StartLux-Decision-v1.1-4B-Instant-GGUF") };
    renamedModel.SetName("custom-name");
    Check(renamedModel.IsDecisionModel, "Changing the display name must not change the model type.");
    await File.WriteAllTextAsync(Path.Combine(decisionDirectory, "decision-models.json"), "[\"custom-model\"]");
    var customDecisions = await DecisionModelCatalog.LoadOrCreateAsync(decisionDirectory, defaultDecisionPath);
    Check(customDecisions.SetEquals(["custom-model"]), "Existing user catalog must not be overwritten.");
    var npuFolder = Path.Combine(directory, "models", "npu-model", "snapshots", "master");
    Directory.CreateDirectory(npuFolder);
    await File.WriteAllTextAsync(Path.Combine(npuFolder, "model.q4nx"), "weights");
    await File.WriteAllTextAsync(Path.Combine(npuFolder, "audio_weight.q4nx"), "audio");
    await File.WriteAllTextAsync(Path.Combine(npuFolder, "vision_weight.q4nx"), "vision");
    await File.WriteAllTextAsync(Path.Combine(npuFolder, "config.json"), "{}");
    var npuLibrary = new FastFlowLmModelLibrary();
    var incompleteNpu = (await npuLibrary.ScanAsync(Path.Combine(directory, "models"))).Single();
    Check(incompleteNpu.Name == "npu-model" && incompleteNpu.HasConfig && !incompleteNpu.HasTokenizer, "NPU scan must identify missing tokenizer files.");
    await File.WriteAllTextAsync(Path.Combine(npuFolder, "tokenizer.json"), "{}");
    var completeNpu = (await npuLibrary.ScanAsync(Path.Combine(directory, "models"))).Single();
    Check(completeNpu.HasTokenizer && completeNpu.SizeBytes == 18 && completeNpu.Path == Path.Combine(directory, "models", "npu-model"), "NPU scan must group snapshot weights under the model directory.");
    var embeddingFolder = Path.Combine(directory, "models", "vector-model");
    Directory.CreateDirectory(embeddingFolder);
    await File.WriteAllTextAsync(Path.Combine(embeddingFolder, "model.q4nx"), "weights");
    await File.WriteAllTextAsync(Path.Combine(embeddingFolder, "config.json"), "{\"pipeline_tag\":\"feature-extraction\"}");
    Check((await npuLibrary.ScanAsync(Path.Combine(directory, "models"))).Single(model => model.NativeName == "vector-model").IsEmbeddingModel, "FastFlowLM local metadata must identify embedding models.");
    await File.WriteAllTextAsync(Path.Combine(directory, "model_list.json"), "{\"models\":{\"family\":{\"normal\":{\"name\":\"npu-model\"},\"quick\":{\"name\":\"npu-model\",\"label\":[\"single-turn\"]}},\"d3\":{\"flash\":{\"name\":\"D3-Flash-NPU2\",\"label\":[\"decision\"]}}}}");
    var mappings = await FastFlowLmModelMappings.LoadAsync(new AppSettings { FastFlowLmExePath = Path.Combine(directory, "flm.exe"), FastFlowLmModelsDirectory = Path.Combine(directory, "models"), FastFlowLmModelNames = new() { [completeNpu.Path] = "alias" } });
    Check(mappings.Single().Name == "alias" && mappings.Single().Tag == "family:normal", "NPU mappings must prefer the normal model and expose its alias.");
    await File.WriteAllTextAsync(Path.Combine(embeddingFolder, "config.json"), "{}");
    await File.WriteAllTextAsync(Path.Combine(directory, "model_list.json"), "{\"models\":{\"vector-family\":{\"300m\":{\"name\":\"vector-model\",\"label\":[\"embedding\"]}},\"family\":{\"normal\":{\"name\":\"npu-model\"}}}}");
    var embeddingMappings = await FastFlowLmModelMappings.LoadAsync(new AppSettings { FastFlowLmExePath = Path.Combine(directory, "flm.exe"), FastFlowLmModelsDirectory = Path.Combine(directory, "models"), FastFlowLmModelNames = new() { [embeddingFolder] = "vector-alias" } });
    var embeddingMapping = embeddingMappings.Single(item => item.Name == "vector-alias");
    Check(embeddingMapping.IsEmbedding && embeddingMapping.Tag == "vector-family:300m", "FLM embedding aliases must retain their backend tag and type from the catalog label.");
    var embeddingCatalog = UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[]}")!.AsObject(), [embeddingMapping]);
    Check(embeddingCatalog["data"]![0]!["type"]!.GetValue<string>() == "embedding", "Unified catalog must identify FLM embedding models.");
    await File.WriteAllTextAsync(Path.Combine(directory, "model_list.json"), "{\"models\":{\"family\":{\"normal\":{\"name\":\"npu-model\"},\"quick\":{\"name\":\"npu-model\",\"label\":[\"single-turn\"]}},\"d3\":{\"flash\":{\"name\":\"D3-Flash-NPU2\",\"label\":[\"decision\"]}}}}");
    var decisionFolder = Path.Combine(directory, "models", "D3-Flash-NPU2");
    Directory.CreateDirectory(decisionFolder);
    await File.WriteAllTextAsync(Path.Combine(decisionFolder, "model.q4nx"), "weights");
    var decisionMappings = await FastFlowLmModelMappings.LoadAsync(new AppSettings { FastFlowLmExePath = Path.Combine(directory, "flm.exe"), FastFlowLmModelsDirectory = Path.Combine(directory, "models") });
    Check(decisionMappings.Single(item => item.Tag == "d3:flash").IsDecision, "Decision capability must come from the FLM catalog.");
    Check(UnifiedModelRouting.Resolve("gpu-model", "/v1/completion", ["gpu-model"], mappings) == ModelBackend.Gpu, "Singular completion must route by model.");
    Check(UnifiedModelRouting.Resolve("intel-model", "/v1/completion", ["gpu-model"], mappings, ["intel-model"]) == ModelBackend.IntelNpu, "Intel NPU models must route by their model name.");
    try { UnifiedModelRouting.Resolve("gpu-model", "/v1/completion", ["gpu-model"], mappings, ["gpu-model"]); throw new Exception("GPU and Intel model names must not be ambiguous."); } catch (InvalidDataException) { }
    try { UnifiedModelRouting.Resolve("alias", "/v1/embeddings", [], mappings, ["alias"]); throw new Exception("AMD and Intel model names must not be ambiguous."); } catch (InvalidDataException) { }
    var intelCatalog = System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[{\"id\":\"intel-model\",\"status\":{\"value\":\"loaded\"}}]}")!.AsObject();
    var withIntel = UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[{\"id\":\"gpu-model\"}]}")!.AsObject(), mappings, intelResponse: intelCatalog);
    Check(withIntel["data"]!.AsArray().Any(entry => entry!["id"]!.GetValue<string>() == "intel-model" && entry["status"]!["value"]!.GetValue<string>() == "loaded"), "Intel NPU catalog must expose unprefixed models and preserve status.");
    try { UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[{\"id\":\"intel-model\"}]}")!.AsObject(), mappings, intelResponse: intelCatalog); throw new Exception("Duplicate GPU and Intel model names must be rejected."); } catch (InvalidDataException) { }
    Check(UnifiedModelRouting.Resolve("alias", "/v1/chat/completions", ["gpu-model"], mappings) == ModelBackend.Npu, "NPU aliases must route to NPU.");
    Check(UnifiedModelRouting.Resolve(null, "/v1/systemone", [], mappings) == ModelBackend.Npu, "System One must route to NPU without a model name.");
    var combined = UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"object\":\"list\",\"data\":[{\"id\":\"gpu-model\",\"status\":{\"value\":\"loaded\"}}]}")!.AsObject(), mappings);
    Check(combined["data"]!.AsArray().Count == 2 && combined["data"]![0]!["status"]!["value"]!.GetValue<string>() == "loaded" && combined["data"]![0]!["type"]!.GetValue<string>() == "llm" && combined["data"]![1]!["type"]!.GetValue<string>() == "llm" && combined["data"]![1]!["id"]!.GetValue<string>() == "alias", "Unified catalog must retain GPU metadata and identify generation models.");
    var typed = UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[{\"id\":\"gpu-alias\"},{\"id\":\"embedding-model\",\"type\":\"embed\"}]}")!.AsObject(),
        [new FastFlowLmModelMapping("npu-alias", "d3:flash", Path.Combine(directory, "D3-Flash-NPU2"))], decisionModels: decisions,
        gpuNativeNames: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["gpu-alias"] = "StartLux-Decision-v1.1-4B-Instant-GGUF" });
    Check(typed["data"]![0]!["type"]!.GetValue<string>() == "decision" && typed["data"]![1]!["type"]!.GetValue<string>() == "embedding" && typed["data"]![2]!["type"]!.GetValue<string>() == "decision", "Types must follow native model names, normalize legacy embedding types, and support aliases.");
    var canonicalEmbedding = UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[{\"id\":\"vector\",\"type\":\"embedding\"}]}")!.AsObject(), []);
    Check(canonicalEmbedding["data"]![0]!["type"]!.GetValue<string>() == "embedding", "Unified catalog must preserve the canonical embedding type.");
    try { UnifiedModelCatalog.Merge(System.Text.Json.Nodes.JsonNode.Parse("{\"data\":[{\"id\":\"alias\"}]}")!.AsObject(), mappings); throw new Exception("Duplicate names must be rejected."); }
    catch (InvalidDataException) { }
    try { UnifiedModelRouting.Resolve("alias", "/models/load", ["alias"], mappings); throw new Exception("Ambiguous models must be rejected."); }
    catch (InvalidDataException) { }
    try { UnifiedModelRouting.Resolve("missing", "/models/unload", [], mappings); throw new Exception("Unknown models must be rejected."); }
    catch (KeyNotFoundException) { }
    var modelPath = Path.Combine(directory, "test.gguf");
    await File.WriteAllTextAsync(modelPath, "");
    var profile = new ModelProfile { Name = "test", ModelPath = modelPath, GpuLayers = 0, BatchSize = 256, MicroBatchSize = 64 };
    var metadataPath = Path.Combine(directory, "vectors.gguf");
    using (var writer = new BinaryWriter(File.Create(metadataPath)))
    {
        static void GgufString(BinaryWriter output, string text) { var bytes = System.Text.Encoding.UTF8.GetBytes(text); output.Write((ulong)bytes.Length); output.Write(bytes); }
        writer.Write(0x46554747u); writer.Write(3u); writer.Write(0ul); writer.Write(1ul);
        GgufString(writer, "general.name"); writer.Write(8u); GgufString(writer, "Qwen3 Embedding 0.6B");
    }
    var gpuEmbedding = (await new ModelLibraryService().ScanAsync(directory)).Single(model => model.Path == metadataPath);
    Check(gpuEmbedding.IsEmbeddingModel && !gpuEmbedding.IsGenerationModel, "GGUF metadata must identify embedding models regardless of filename.");
    var embeddingPreset = ModelProfileService.RenderPreset([new ModelProfile { Name = "vector-alias", ModelPath = metadataPath }], new AppSettings(), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { metadataPath });
    Check(embeddingPreset.Contains("embedding = true"), "GPU embedding profiles must enable llama-server embedding mode.");
    var service = new ModelProfileService(directory);
    var settingsService = new SettingsService(directory);
    var defaults = await settingsService.LoadAsync();
    Check(defaults.FastFlowLmPort == 52625, "FastFlowLM must use its default port for existing settings.");
    Check(defaults.FastFlowLmContextSize == 0 && defaults.FastFlowLmPowerMode == "performance", "FastFlowLM defaults must match its CLI defaults.");
    Check(defaults.FastFlowLmIdleShutdownSeconds == 360, "FastFlowLM idle shutdown default must be 360 seconds.");
    defaults.FastFlowLmModelNames[completeNpu.Path] = "My NPU Model";
    await settingsService.SaveAsync(defaults);
    Check((await settingsService.LoadAsync()).FastFlowLmModelNames[completeNpu.Path] == "My NPU Model", "NPU model display names must persist.");
    Check(defaults.IdleSleepSeconds == 180 && defaults.IdleUnloadSeconds == 360, "Idle defaults are incorrect.");
    await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"), "{\"SchemaVersion\":1,\"IdleUnloadSeconds\":30}");
    var legacy = await settingsService.LoadAsync();
    Check(legacy.IdleSleepSeconds == 30 && legacy.IdleUnloadSeconds == 30, "Legacy unload timeout was not preserved.");
    await service.SaveAsync(profile);
    var saved = (await service.LoadAsync()).Single();
    Check(saved.BatchSize == 256 && saved.MicroBatchSize == 64 && saved.GpuLayers == 0, "Profile values did not survive saving.");
    var preset = ModelProfileService.RenderPreset([saved], new AppSettings());
    Check(preset.Contains("batch-size = 256\n") && preset.Contains("ubatch-size = 64\n") && preset.Contains("n-gpu-layers = 0\n"), "Explicit parameters are missing from the preset.");
    Check(!preset.Contains("parallel = "), "Inherited parameters must be omitted from the preset.");
    Console.WriteLine("Parameter registry checks passed.");
}
finally { Directory.Delete(directory, recursive: true); }

sealed class FakeStartLuxContainer : IStartLuxContainer
{
    private int active;
    public int Active => Volatile.Read(ref active);
    public Task<IDisposable> AcquireAsync(CancellationToken token)
    {
        Interlocked.Increment(ref active);
        return Task.FromResult<IDisposable>(new Lease(this));
    }
    private sealed class Lease(FakeStartLuxContainer owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner.active);
    }
}
