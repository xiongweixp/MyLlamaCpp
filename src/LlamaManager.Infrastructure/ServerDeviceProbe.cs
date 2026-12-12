using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace LlamaManager.Infrastructure;

public static class ServerDeviceProbe
{
    public sealed record Device(string Name, string Description);

    public static async Task<Device?> FindGpuAsync(string path, CancellationToken cancellationToken = default)
    {
        var devices = await ListAsync(path, cancellationToken);
        var name = SelectGpu(devices);
        return devices.FirstOrDefault(device => device.Name == name);
    }

    public static string? OpenVinoDevice(Device device)
    {
        if (!device.Name.StartsWith("OPENVINO", StringComparison.OrdinalIgnoreCase)) return null;
        var match = Regex.Match(device.Description, @"\bGGML_OPENVINO_DEVICE=(GPU(?:\.\d+)?|NPU)(?:\s|$)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static Device? SelectIntelNpu(IReadOnlyList<Device> available) =>
        available.FirstOrDefault(device => string.Equals(OpenVinoDevice(device), "NPU", StringComparison.OrdinalIgnoreCase));

    public static async Task<IReadOnlyList<Device>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("--list-devices");
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("无法启动设备检测。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = (await stdout) + "\n" + (await stderr);
            if (process.ExitCode != 0) throw new InvalidOperationException("设备检测失败。");
            return ParseDevices(output);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }

    public static IReadOnlyList<Device> ParseDevices(string output)
    {
        var devices = new List<Device>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line, @"^\s*((?:CUDA|ROCm|HIP|OPENVINO|SYCL)\d+):\s*(.*)$", RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            devices.Add(new Device(match.Groups[1].Value, match.Groups[2].Value));
        }
        return devices;
    }

    public static IReadOnlyList<Device> SelectDevices(IReadOnlyList<Device> available, bool enableSyclMultiGpu = false, bool enableCudaMultiGpu = false)
    {
        var sycl = available.Where(d => Regex.IsMatch(d.Name, @"^SYCL\d+$", RegexOptions.IgnoreCase)).ToArray();
        if (sycl.Length > 0) return enableSyclMultiGpu ? sycl : sycl.Take(1).ToArray();
        var cuda = available.Where(d => Regex.IsMatch(d.Name, @"^CUDA\d+$", RegexOptions.IgnoreCase)).ToArray();
        if (enableCudaMultiGpu && cuda.Length > 1) return cuda;
        var name = SelectGpu(available);
        return available.Where(d => d.Name == name).Take(1).ToArray();
    }

    public static string? SelectGpu(IReadOnlyList<Device> available)
    {
        var devices = new List<(string Name, int Priority, long Free)>();
        foreach (var device in available)
        {
            var name = device.Name;
            var description = device.Description;
            var openVino = name.StartsWith("OPENVINO", StringComparison.OrdinalIgnoreCase);
            if (openVino && !Regex.IsMatch(description, @"GGML_OPENVINO_DEVICE=GPU(?:\.\d+)?(?:\s|$)", RegexOptions.IgnoreCase)) continue;
            var integrated = description.Contains("(iGPU)", StringComparison.OrdinalIgnoreCase);
            var memory = Regex.Match(description, @"(\d+)\s*MiB\s+free", RegexOptions.IgnoreCase);
            long free = memory.Success && long.TryParse(memory.Groups[1].Value, out var value) ? value : 0;
            devices.Add((name, integrated ? 0 : 1, free));
        }
        return devices.OrderByDescending(d => d.Priority).ThenByDescending(d => d.Free).Select(d => d.Name).FirstOrDefault();
    }
}
