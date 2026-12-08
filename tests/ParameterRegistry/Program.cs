using LlamaManager.Domain;
using LlamaManager.Infrastructure;

if (Environment.GetEnvironmentVariable("LLAMAPANEL_TEST_FLM") == "1")
{
    await using var proxy = new FastFlowLmProxy();
    var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
    proxy.LogLine += events.Enqueue;
    await proxy.StartAsync(new AppSettings { FastFlowLmExePath = @"D:\fastflowLM\flm.exe", FastFlowLmModelsDirectory = @"D:\Documents\flm_models", FastFlowLmPort = 52627, FastFlowLmIdleShutdownSeconds = 3, FastFlowLmModelNames = new() { [@"D:\Documents\flm_models\Gemma4-E2B-IT-NPU2"] = "local-gemma" } });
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

Check(ModelParameterRegistry.GpuLayers.ParseInput(0) == 0, "Zero GPU layers must remain explicit.");
Check(ModelParameterRegistry.GpuLayers.ParseInput(-1) == null, "GPU inheritance was not preserved.");
Check(ModelParameterRegistry.Batch.ParseInput(0) == null, "Batch inheritance was not preserved.");
Reject(() => ModelParameterRegistry.Batch.ParseInput(1.5));
Reject(() => ModelParameterRegistry.Parallel.ParseInput(1025));
Reject(() => ModelParameterRegistry.Validate(new ModelProfile { BatchSize = 32, MicroBatchSize = 64 }));

var syclDevices = ServerDeviceProbe.ParseDevices("Available devices:\n  SYCL0: Intel Arc B580 (12118 MiB, 12078 MiB free)\n  SYCL1: Intel Graphics (27699 MiB, 25552 MiB free)\n");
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
    await File.WriteAllTextAsync(Path.Combine(directory, "model_list.json"), "{\"models\":{\"family\":{\"normal\":{\"name\":\"npu-model\"},\"quick\":{\"name\":\"npu-model\",\"label\":[\"single-turn\"]}}}}");
    var mappings = await FastFlowLmModelMappings.LoadAsync(new AppSettings { FastFlowLmExePath = Path.Combine(directory, "flm.exe"), FastFlowLmModelsDirectory = Path.Combine(directory, "models"), FastFlowLmModelNames = new() { [completeNpu.Path] = "alias" } });
    Check(mappings.Single().Name == "alias" && mappings.Single().Tag == "family:normal", "NPU mappings must prefer the normal model and expose its alias.");
    var modelPath = Path.Combine(directory, "test.gguf");
    await File.WriteAllTextAsync(modelPath, "");
    var profile = new ModelProfile { Name = "test", ModelPath = modelPath, GpuLayers = 0, BatchSize = 256, MicroBatchSize = 64 };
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
