using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace LlamaManager.Infrastructure;

public interface IStartLuxContainer
{
    Task<IDisposable> AcquireAsync(CancellationToken token);
    void MarkRequestCompleted() { }
}

public sealed class StartLuxContainer : IStartLuxContainer, IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient readinessClient = new(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Func<CancellationToken, Task<bool?>>? checkModelResident;
    private readonly object sync = new();
    private CancellationTokenSource? stopping;
    private Task? monitor;
    private int activeRequests;
    private long lastActivity;
    private int idleSeconds;
    private bool observedResident;
    private string state = "未知";
    public string State { get { lock (sync) return state; } }
    public event Action<string>? StateChanged;
    public event Action<string>? LogLine;

    public void MarkRequestCompleted() { lock (sync) observedResident = true; }

    public StartLuxContainer(Func<CancellationToken, Task<bool?>>? checkModelResident = null) => this.checkModelResident = checkModelResident;

    public static bool? AreModelsResident(IReadOnlyDictionary<string, string> states, IReadOnlyDictionary<string, string> nativeNames)
    {
        var matches = states.Where(entry => UnifiedModelRouting.GetStartLuxModel(entry.Key, nativeNames) != null).ToArray();
        if (matches.Any(entry => entry.Value is "loaded" or "loading" or "sleeping")) return true;
        return matches.Length > 0 && matches.All(entry => entry.Value is "unloaded" or "failed" or "error") ? false : null;
    }

    private void SetState(string value)
    {
        lock (sync) { if (state == value) return; state = value; }
        StateChanged?.Invoke(value);
    }

    public void StartMonitoring(int unloadSeconds)
    {
        idleSeconds = unloadSeconds;
        lock (sync) lastActivity = Stopwatch.GetTimestamp();
        stopping = new CancellationTokenSource();
        monitor = MonitorAsync(stopping.Token);
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var status = await InspectAsync(token);
            if (status != "running")
            {
                SetState("启动中");
                await RunAsync(token, "start", "startlux");
            }
            await WaitUntilReadyAsync(readinessClient, new Uri("http://127.0.0.1:8888/v1/systemone"), token);
            lock (sync) { activeRequests++; lastActivity = Stopwatch.GetTimestamp(); }
            SetState("运行中");
            return new Lease(this);
        }
        catch (Exception ex)
        {
            SetState("启动失败");
            LogLine?.Invoke("StartLux 启动失败：" + ex.Message);
            throw new InvalidOperationException("StartLux 容器未能启动或服务未就绪：" + ex.Message, ex);
        }
        finally { gate.Release(); }
    }

    public static async Task WaitUntilReadyAsync(HttpClient client, Uri endpoint, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (true)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    // GET is side-effect free; aiohttp reports 405 once the POST route is available.
                    using var response = await client.GetAsync(endpoint, attempt.Token);
                    if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.MethodNotAllowed) return;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("等待 StartLux HTTP 接口就绪超过 90 秒。");
        }
    }

    private sealed class Lease(StartLuxContainer owner) : IDisposable
    {
        private StartLuxContainer? container = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref container, null);
            if (current == null) return;
            lock (current.sync) { current.activeRequests--; current.lastActivity = Stopwatch.GetTimestamp(); }
        }
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await gate.WaitAsync(token);
                try
                {
                    bool idle;
                    lock (sync) idle = idleSeconds > 0 && lastActivity != 0 && activeRequests == 0 && Stopwatch.GetElapsedTime(lastActivity).TotalSeconds >= idleSeconds;
                    var status = await InspectAsync(token);
                    bool evicted = false;
                    if (status == "running" && checkModelResident != null)
                    {
                        try
                        {
                            bool? resident = await checkModelResident(token);
                            lock (sync)
                            {
                                if (resident == true) observedResident = true;
                                evicted = resident == false && observedResident && activeRequests == 0;
                            }
                        }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or JsonException or OperationCanceledException)
                        {
                            if (token.IsCancellationRequested) throw;
                            LogLine?.Invoke("StartLux 模型状态检查失败：" + ex.Message);
                        }
                    }
                    if (status == "running" && (idle || evicted))
                    {
                        SetState("停止中");
                        await RunAsync(token, "stop", "startlux");
                        lock (sync) { lastActivity = 0; observedResident = false; }
                        if (evicted) LogLine?.Invoke("StartLux 模型已卸载，容器已停止。");
                        status = "exited";
                    }
                    else if (status != "running") { lock (sync) observedResident = false; }
                    SetState(status == "running" ? "运行中" : "已停止");
                }
                finally { gate.Release(); }
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                SetState("状态不可用");
                LogLine?.Invoke("StartLux 状态检查失败：" + ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), token); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private static async Task<string> InspectAsync(CancellationToken token)
    {
        var output = await RunAsync(token, "container", "inspect", "startlux");
        using var json = JsonDocument.Parse(output);
        return json.RootElement[0].GetProperty("State").GetProperty("Status").GetString() ?? "unknown";
    }

    private static async Task<string> RunAsync(CancellationToken token, params string[] args)
    {
        var info = new ProcessStartInfo("wslc.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 wslc。 ");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
        string result = await output, details = await error;
        if (process.ExitCode != 0) throw new InvalidOperationException($"wslc {args[0]} 失败：{details.Trim()}");
        return result;
    }

    public async Task StopAsync()
    {
        stopping?.Cancel();
        if (monitor != null) await monitor;
        await gate.WaitAsync();
        try
        {
            if (await InspectAsync(CancellationToken.None) == "running")
            {
                SetState("停止中");
                await RunAsync(CancellationToken.None, "stop", "startlux");
            }
            SetState("已停止");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or JsonException or OperationCanceledException)
        {
            SetState("状态不可用");
            LogLine?.Invoke("StartLux 停止失败：" + ex.Message);
        }
        finally { gate.Release(); stopping?.Dispose(); stopping = null; monitor = null; lock (sync) { lastActivity = 0; observedResident = false; } }
    }

    public async ValueTask DisposeAsync() { await StopAsync(); readinessClient.Dispose(); gate.Dispose(); }
}
