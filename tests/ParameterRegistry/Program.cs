using LlamaManager.Domain;
using LlamaManager.Infrastructure;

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

var directory = Path.Combine(Path.GetTempPath(), "llama-parameters-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var modelPath = Path.Combine(directory, "test.gguf");
    await File.WriteAllTextAsync(modelPath, "");
    var profile = new ModelProfile { Name = "test", ModelPath = modelPath, GpuLayers = 0, BatchSize = 256, MicroBatchSize = 64 };
    var service = new ModelProfileService(directory);
    var settingsService = new SettingsService(directory);
    var defaults = await settingsService.LoadAsync();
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
