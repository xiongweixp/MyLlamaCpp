using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LlamaManager.Domain;
using LlamaManager.Infrastructure;
using LlamaManager.Interop;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;

namespace llamapanel;

public sealed partial class MainWindow : Window
{
    private readonly SettingsService settingsService = new();
    private readonly ModelLibraryService modelLibrary = new();
    private readonly FastFlowLmModelLibrary npuModelLibrary = new();
    private readonly FastFlowLmProxy npuProxy = new();
    private readonly ServerController serverController = new(GetServerDataDirectory());
    private readonly IntelOvmsController intelNpuController = new(Path.Combine(GetServerDataDirectory(), "intel-npu"));
    private readonly StartLuxContainer startLuxContainer;
    private readonly UnifiedProxy unifiedProxy;
    private bool settingsLoaded;
    private bool scanningModels;
    private bool intelNpuDetected;
    private bool intelNpuModelsConfigured;
    private int versionProbeGeneration;
    private int flmVersionProbeGeneration;
    private int intelNpuProbeGeneration;
    private int syclProbeGeneration;
    private bool savedSyclMultiGpu;
    private bool savedCudaMultiGpu;
    private string savedCudaServerPath = "";
    private string savedSyclServerPath = "";
    private bool trayAvailable;
    private bool allowClose;
    private bool closeToTray = true;
    private bool updatingAutostartSwitch;
    private bool updatingCloseToTraySwitch;
    private bool updatingStartServerWithAppSwitch;
    private bool exiting;
    private bool showingExitDialog;
    private readonly AutostartService autostartService = new();
    private readonly System.Threading.SemaphoreSlim settingsEditGate = new(1, 1);
    private Task portSaveTask = Task.CompletedTask;
    public event Action<string, string>? ServiceStateChanged;
    private bool pollingModelStates;
    private bool pollingNpuModelStates;
    private bool monitoringService;
    private int healthFailures;
    private int activePort;
    private int serviceStateVersion;
    private string serviceState = "stopped";
    private readonly DispatcherTimer serviceMonitorTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool modelActionPending;
    private bool savingModelName;
    private readonly DispatcherTimer modelStateTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ModelEntry? selectedModel;
    private FastFlowLmModel? selectedNpuModel;
    private ModelEntry? selectedIntelNpuModel;
    private readonly ModelProfileService profileService = new(GetServerDataDirectory());
    private readonly ConcurrentQueue<(DateTimeOffset Timestamp, string Text)> pendingLogLines = new();
    private readonly SolidColorBrush logTimestampBrush = new(Windows.UI.Color.FromArgb(255, 38, 135, 145));
    private readonly DispatcherTimer logTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool followLogs = true;
    private bool scrollingLogs;

    private static string GetServerDataDirectory()
    {
        try
        {
            return Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "LlamaManager");
        }
        catch (InvalidOperationException)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaManager");
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        startLuxContainer = new StartLuxContainer(async token => serverController.IsRunning
            ? StartLuxContainer.AreModelsResident(await serverController.GetModelStatesAsync(token), serverController.ActiveNativeNames)
            : null);
        unifiedProxy = new UnifiedProxy(serverController, npuProxy, token => DecisionModelCatalog.LoadOrCreateAsync(
            GetServerDataDirectory(), Path.Combine(AppContext.BaseDirectory, "Assets", "decision-models.json"), token), startLuxContainer: startLuxContainer, intelNpu: intelNpuController);
        startLuxContainer.StateChanged += state => DispatcherQueue.TryEnqueue(() => StartLuxStatus.Text = state);
        startLuxContainer.LogLine += line => pendingLogLines.Enqueue((DateTimeOffset.Now, line));
        unifiedProxy.LogLine += line => pendingLogLines.Enqueue((DateTimeOffset.Now, line));
        ConfigureParameterInput(ModelContext, ModelParameterRegistry.Context);
        ConfigureParameterInput(ModelGpuLayers, ModelParameterRegistry.GpuLayers);
        ConfigureParameterInput(ModelParallel, ModelParameterRegistry.Parallel);
        ConfigureParameterInput(ModelBatch, ModelParameterRegistry.Batch);
        ConfigureParameterInput(ModelMicroBatch, ModelParameterRegistry.MicroBatch);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(880, 760));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        Navigation.SelectedItem = Navigation.MenuItems[0];
        AppWindow.Closing += (sender, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            if (trayAvailable && closeToTray) AppWindow.Hide();
            else _ = ((App)Application.Current).ExitFromWindowAsync();
        };
        Closed += (_, _) => { serverController.Dispose(); intelNpuController.Dispose(); };
        intelNpuController.LogLine += line => pendingLogLines.Enqueue((DateTimeOffset.Now, "[Intel NPU] " + line));
        intelNpuController.UnexpectedExit += () => DispatcherQueue.TryEnqueue(() =>
        {
            SetServiceState("failed", "Intel NPU 服务异常退出");
            StartServerButton.IsEnabled = true;
            StopServerButton.IsEnabled = unifiedProxy.IsRunning;
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "Intel NPU 服务异常退出";
            ServerMessage.Message = "请检查 Intel NPU 服务日志。";
            ServerMessage.IsOpen = true;
        });
        npuProxy.LogLine += line => pendingLogLines.Enqueue((DateTimeOffset.Now, line));
        serverController.LogLine += line =>
        {
            pendingLogLines.Enqueue((DateTimeOffset.Now, line));
            while (pendingLogLines.Count > 5000) pendingLogLines.TryDequeue(out _);
        };
        logTimer.Tick += (_, _) => FlushLogLines();
        logTimer.Start();
        modelStateTimer.Tick += async (_, _) => { UpdateRequestLoadingStates(); await RefreshModelStatesAsync(); await RefreshNpuModelStatesAsync(); RefreshIntelNpuModelStates(); };
        modelStateTimer.Start();
        serviceMonitorTimer.Tick += async (_, _) => await MonitorServiceAsync();
        serviceMonitorTimer.Start();
        serverController.UnexpectedExit += () => DispatcherQueue.TryEnqueue(() =>
        {
            SetServiceState("failed", "服务异常退出");
            StartServerButton.IsEnabled = true;
            StopServerButton.IsEnabled = unifiedProxy.IsRunning;
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "服务异常退出";
            ServerMessage.Message = "请检查端口、模型目录和服务程序后重试。";
            ServerMessage.IsOpen = true;
        });
        LoadSettings();
        _ = DetectNpusAsync();
        _ = LoadAutostartAsync();
    }

    public void ConfigureTray(bool available)
    {
        trayAvailable = available;
        CloseToTraySwitch.IsEnabled = available && settingsLoaded;
    }
    public void AllowClose() => allowClose = true;

    public void ShowTrayUnavailable()
    {
        ServerMessage.Severity = InfoBarSeverity.Warning;
        ServerMessage.Title = "托盘不可用";
        ServerMessage.Message = "关闭窗口将退出应用并停止服务，请检查系统托盘后重新启动。";
        ServerMessage.IsOpen = true;
    }

    public async Task<bool> PrepareExitAsync()
    {
        exiting = true;
        try
        {
            SetServiceState("stopping", "服务停止中");
            await unifiedProxy.StopAsync();
            await npuProxy.StopAsync();
            await intelNpuController.StopAsync();
            await serverController.StopAsync();
            await startLuxContainer.StopAsync();
            SetServiceState("stopped", "服务已停止");
            return true;
        }
        catch (Exception)
        {
            exiting = false;
            SetServiceState("failed", "服务停止失败");
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "无法停止服务";
            ServerMessage.Message = "请检查服务状态后重试退出。";
            ServerMessage.IsOpen = true;
            return false;
        }
    }

    private void SetServiceState(string state, string text, string? trayIconState = null)
    {
        if (serviceState != state) { serviceState = state; serviceStateVersion++; }
        UpdatePortEnabled();
        ServerStatus.Text = text;
        ServiceStateChanged?.Invoke(trayIconState ?? state, text);
    }

    private void UpdatePortEnabled()
    {
        Port.IsEnabled = settingsLoaded && !exiting && (serviceState is "stopped" or "failed") &&
            !unifiedProxy.IsRunning && !serverController.IsRunning && !npuProxy.IsRunning && !intelNpuController.IsRunning;
    }

    private async Task MonitorServiceAsync()
    {
        if (monitoringService || serviceState is not ("running" or "unresponsive") || !unifiedProxy.IsRunning) return;
        monitoringService = true;
        int version = serviceStateVersion;
        try
        {
            try
            {
                if (serverController.IsRunning) await serverController.CheckHealthAsync();
                if (intelNpuController.IsRunning) await intelNpuController.CheckHealthAsync();
                if (!serverController.IsRunning && !intelNpuController.IsRunning && !npuProxy.IsRunning) throw new InvalidOperationException("没有正在运行的后端。");
                if (version != serviceStateVersion) return;
                healthFailures = 0;
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                if (version != serviceStateVersion || !unifiedProxy.IsRunning) return;
                if (++healthFailures >= 3) SetServiceState("unresponsive", "服务无响应 · 建议检查服务");
                return;
            }

            try
            {
                var states = await unifiedProxy.GetModelStatesAsync();
                if (version != serviceStateVersion) return;
                int loaded = System.Linq.Enumerable.Count(states.Values, s => s is "loaded" or "sleeping");
                int loading = System.Linq.Enumerable.Count(states.Values, s => s == "loading");
                string loadingText = loading > 0 ? $" · {loading} 个加载中" : "";
                string iconState = loading > 0 ? "model-loading" : loaded > 0 ? "model-loaded" : "running";
                SetServiceState("running", $"运行中 {activePort} 端口 · {loaded} 个已加载{loadingText}", iconState);
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
            {
                if (version == serviceStateVersion && serviceState == "running")
                    ServiceStateChanged?.Invoke("running", $"运行中 {activePort} 端口 · 模型状态不可用");
            }
        }
        finally { monitoringService = false; }
    }

    private void FlushLogLines()
    {
        bool changed = false;
        for (var i = 0; i < 500 && pendingLogLines.TryDequeue(out var line); i++)
        {
            var paragraph = new Paragraph();
            paragraph.Inlines.Add(new Run { Text = line.Timestamp.ToString("HH:mm:ss.fff") + "  ", Foreground = logTimestampBrush });
            paragraph.Inlines.Add(new Run { Text = line.Text });
            LogsText.Blocks.Add(paragraph);
            changed = true;
        }
        while (LogsText.Blocks.Count > 2000) LogsText.Blocks.RemoveAt(0);
        if (changed && followLogs && LogsPanel.Visibility == Visibility.Visible)
        {
            LogsScroll.UpdateLayout();
            scrollingLogs = true;
            LogsScroll.ChangeView(null, LogsScroll.ScrollableHeight, null, true);
            scrollingLogs = false;
        }
    }

    private void LogsScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!scrollingLogs && !e.IsIntermediate)
            followLogs = LogsScroll.ScrollableHeight - LogsScroll.VerticalOffset <= 8;
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        pendingLogLines.Clear();
        LogsText.Blocks.Clear();
        followLogs = true;
    }

    private void OpenServerLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = serverController.CurrentLogPath;
            if (path == null || !File.Exists(path))
            {
                LogsMessage.Severity = InfoBarSeverity.Informational;
                LogsMessage.Title = "暂无服务日志";
                LogsMessage.Message = "启动服务并产生输出后即可打开日志。";
                LogsMessage.IsOpen = true;
                return;
            }
            NotepadLauncher.Open(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LogsMessage.Severity = InfoBarSeverity.Error;
            LogsMessage.Title = "无法打开日志";
            LogsMessage.Message = "请检查日志目录权限和记事本是否可用。";
            LogsMessage.IsOpen = true;
        }
    }

    private async void StartServer_Click(object sender, RoutedEventArgs e) => await StartServerAsync();

    private async Task StartServerAsync()
    {
        if (exiting || serviceState is "starting" or "running" or "stopping") return;
        StartServerButton.IsEnabled = false;
        StopServerButton.IsEnabled = false;
        SetServiceState("starting", "服务启动中");
        ServerMessage.IsOpen = false;
        try
        {
            await portSaveTask;
            var settings = await settingsService.LoadAsync();
            if (double.IsNaN(Port.Value) || Port.Value != settings.Port)
                throw new InvalidOperationException("服务端口无效或未能保存，请检查后重试。");
            if (exiting) return;
            if (unifiedProxy.IsRunning) { await unifiedProxy.StopAsync(); await npuProxy.StopAsync(); await intelNpuController.StopAsync(); await serverController.StopAsync(); }
            if (string.IsNullOrWhiteSpace(settings.ServerExePath) != string.IsNullOrWhiteSpace(settings.ModelsDirectory))
                throw new InvalidOperationException("请同时设置 llama-server 程序和 GPU 模型目录。");
            if (string.IsNullOrWhiteSpace(settings.FastFlowLmExePath) != string.IsNullOrWhiteSpace(settings.FastFlowLmModelsDirectory))
                throw new InvalidOperationException("请同时设置 FLM 程序和 NPU 模型目录。");
            if (string.IsNullOrWhiteSpace(settings.IntelNpuServerExePath) != string.IsNullOrWhiteSpace(settings.IntelNpuModelsDirectory))
                throw new InvalidOperationException("请同时设置 Intel NPU 的 OVMS 和模型目录。");
            if (string.IsNullOrWhiteSpace(settings.ServerExePath) && string.IsNullOrWhiteSpace(settings.FastFlowLmExePath) && string.IsNullOrWhiteSpace(settings.IntelNpuServerExePath))
                throw new InvalidOperationException("请至少配置一个推理引擎。");
            if (!string.IsNullOrWhiteSpace(settings.FastFlowLmExePath) && !string.IsNullOrWhiteSpace(settings.FastFlowLmModelsDirectory))
            {
                do
                {
                    var probe = new TcpListener(IPAddress.Loopback, 0);
                    probe.Start();
                    settings.FastFlowLmPort = ((IPEndPoint)probe.LocalEndpoint).Port;
                    probe.Stop();
                } while (settings.FastFlowLmPort == settings.Port);
                await npuProxy.StartAsync(settings);
            }
            if (!string.IsNullOrWhiteSpace(settings.ServerExePath)) await serverController.StartAsync(settings, internalOnly: true);
            if (!string.IsNullOrWhiteSpace(settings.IntelNpuServerExePath)) await intelNpuController.StartAsync(settings);
            await unifiedProxy.StartAsync(settings);
            startLuxContainer.StartMonitoring(settings.IdleUnloadSeconds);
            if (exiting) return;
            activePort = settings.Port;
            healthFailures = 0;
            SetServiceState("running", $"服务运行中 · {(unifiedProxy.LocalOnly ? "127.0.0.1" : "0.0.0.0")}:{settings.Port}");
            StopServerButton.IsEnabled = true;
            _ = MonitorServiceAsync();
        }
        catch (Exception ex)
        {
            try { await unifiedProxy.StopAsync(); await npuProxy.StopAsync(); await intelNpuController.StopAsync(); await serverController.StopAsync(); await startLuxContainer.StopAsync(); } catch (Exception) { }
            SetServiceState("failed", "服务启动失败");
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "服务启动失败";
            ServerMessage.Message = ex is OperationCanceledException ? "启动超时，请检查服务程序和端口后重试。" : ex.Message;
            ServerMessage.IsOpen = true;
            StartServerButton.IsEnabled = true;
        }
    }

    private async void StopServer_Click(object sender, RoutedEventArgs e)
        => await StopServerAsync();

    private async Task StopServerAsync()
    {
        if (exiting || serviceState is not ("running" or "unresponsive" or "failed") || (!serverController.IsRunning && !unifiedProxy.IsRunning && !npuProxy.IsRunning && !intelNpuController.IsRunning)) return;
        StartServerButton.IsEnabled = false;
        StopServerButton.IsEnabled = false;
        SetServiceState("stopping", "服务停止中");
        try { await unifiedProxy.StopAsync(); await npuProxy.StopAsync(); await intelNpuController.StopAsync(); await serverController.StopAsync(); await startLuxContainer.StopAsync(); SetServiceState("stopped", "服务已停止"); }
        catch (Exception) { SetServiceState("failed", "服务停止失败"); }
        finally { StartServerButton.IsEnabled = true; }
    }

    public string TrayServiceStatus => serviceState switch
    {
        "running" => "运行中",
        "starting" => "启动中",
        "stopping" => "停止中",
        "unresponsive" => "无响应",
        "failed" => "故障",
        _ => "已停止"
    };
    public string TrayPort => unifiedProxy.IsRunning && activePort > 0 ? activePort.ToString() : "--";
    public void ShowClipboardUnavailable()
    {
        ServerMessage.Severity = InfoBarSeverity.Error;
        ServerMessage.Title = "复制失败";
        ServerMessage.Message = "请检查剪贴板是否可用，然后重试。";
        ServerMessage.IsOpen = true;
    }
    public bool CanStartFromTray => !exiting && (serviceState is "stopped" or "failed") && !serverController.IsRunning && !intelNpuController.IsRunning;
    public bool IsLlamaBackendRunning => serverController.IsRunning;
    public bool CanStopFromTray => !exiting && (serviceState is "running" or "unresponsive" or "failed") && (serverController.IsRunning || unifiedProxy.IsRunning || npuProxy.IsRunning || intelNpuController.IsRunning);
    public bool TrayModelsAccessible => !exiting && serviceState == "running" && unifiedProxy.IsRunning;
    public bool CanControlModelsFromTray => TrayModelsAccessible && !modelActionPending;
    public Task StartFromTrayAsync() => StartServerAsync();
    public Task StopFromTrayAsync() => StopServerAsync();
    public Task<System.Collections.Generic.IReadOnlyDictionary<string, (string State, bool IsNpu)>> GetTrayModelsAsync() => unifiedProxy.GetTrayModelStatesAsync();

    public async Task ChangeTrayModelAsync(string name, bool load)
    {
        if (!CanControlModelsFromTray) return;
        modelActionPending = true;
        try
        {
            await unifiedProxy.ChangeModelAsync(name, load);
            _ = MonitorServiceAsync();
            await RefreshModelStatesAsync();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "模型操作失败";
            ModelsMessage.Message = ex.Message;
            ModelsMessage.IsOpen = true;
            AppWindow.Show();
            Activate();
        }
        finally { modelActionPending = false; if (selectedModel != null) UpdateDrawerState(selectedModel); }
    }

    private async void LoadSettings()
    {
        SaveButton.IsEnabled = false;
        try
        {
            var settings = await settingsService.LoadAsync();
            savedSyclMultiGpu = settings.EnableSyclMultiGpu;
            savedSyclServerPath = settings.SyclMultiGpuServerPath;
            savedCudaMultiGpu = settings.EnableCudaMultiGpu;
            savedCudaServerPath = settings.CudaMultiGpuServerPath;
            ServerPath.Text = settings.ServerExePath;
            _ = RefreshSyclDevicesAsync();
            _ = RefreshServerVersionAsync();
            ModelsPath.Text = settings.ModelsDirectory;
            IntelNpuServerPath.Text = settings.IntelNpuServerExePath;
            IntelNpuModelsPath.Text = settings.IntelNpuModelsDirectory;
            IntelNpuMaxModels.Value = settings.IntelNpuMaxLoadedModels;
            IntelOvmsIdleUnload.Value = settings.IntelOvmsIdleUnloadSeconds;
            IntelNpuContext.Value = settings.IntelNpuContextSize;
            IntelNpuLayers.Value = settings.IntelNpuLayers ?? -1;
            if (!string.IsNullOrWhiteSpace(settings.IntelNpuServerExePath)) _ = ProbeIntelNpuServerAsync();
            FastFlowLmPath.Text = settings.FastFlowLmExePath;
            _ = RefreshFastFlowLmVersionAsync();
            FastFlowLmModelsPath.Text = settings.FastFlowLmModelsDirectory;
            FastFlowLmContext.Value = settings.FastFlowLmContextSize;
            FastFlowLmIdleShutdown.Value = settings.FastFlowLmIdleShutdownSeconds;
            FastFlowLmQueueLength.Value = settings.FastFlowLmQueueLength;
            FastFlowLmSocketCount.Value = settings.FastFlowLmSocketCount;
            FastFlowLmPowerMode.SelectedIndex = settings.FastFlowLmPowerMode switch { "balanced" => 1, "powersaver" => 2, "turbo" => 3, _ => 0 };
            Port.Value = settings.Port;
            MaxModels.Value = settings.MaxLoadedModels;
            IdleUnload.Value = settings.IdleUnloadSeconds;
            IdleSleep.Value = settings.IdleSleepSeconds;
            ContextSize.Value = settings.ContextSize;
            GpuLayers.Value = settings.GpuLayers ?? -1;
            closeToTray = settings.MinimizeToTray;
            updatingCloseToTraySwitch = true;
            CloseToTraySwitch.IsOn = closeToTray;
            updatingCloseToTraySwitch = false;
            settingsLoaded = true;
            UpdatePortEnabled();
            SaveButton.IsEnabled = true;
            CloseToTraySwitch.IsEnabled = trayAvailable;
            updatingStartServerWithAppSwitch = true;
            StartServerWithAppSwitch.IsOn = settings.StartServerWithApp;
            updatingStartServerWithAppSwitch = false;
            StartServerWithAppSwitch.IsEnabled = true;
            if (settings.StartServerWithApp && !exiting) await StartServerAsync();
        }
        catch (Exception)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "无法读取设置", "请检查本地应用数据目录的访问权限和配置版本。为保护现有配置，保存已禁用。 ");
        }
    }

    private async void StartServerWithAppSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (updatingStartServerWithAppSwitch || !StartServerWithAppSwitch.IsEnabled || !settingsLoaded) return;
        bool requested = StartServerWithAppSwitch.IsOn;
        StartServerWithAppSwitch.IsEnabled = false;
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.StartServerWithApp = requested;
            await settingsService.SaveAsync(settings);
            ShowStartupMessage(InfoBarSeverity.Success, requested ? "启动应用时自动启动服务已启用" : "启动应用时自动启动服务已关闭", "下次启动应用时生效。");
        }
        catch (Exception)
        {
            updatingStartServerWithAppSwitch = true;
            StartServerWithAppSwitch.IsOn = !requested;
            updatingStartServerWithAppSwitch = false;
            ShowStartupMessage(InfoBarSeverity.Error, "无法保存自动启动服务设置", "请检查应用数据目录的权限和磁盘空间。");
        }
        finally { settingsEditGate.Release(); StartServerWithAppSwitch.IsEnabled = true; }
    }

    private async Task LoadAutostartAsync()
    {
        try
        {
            bool enabled = await autostartService.IsEnabledAsync();
            updatingAutostartSwitch = true;
            AutostartSwitch.IsOn = enabled;
            updatingAutostartSwitch = false;
            AutostartSwitch.IsEnabled = true;
        }
        catch (Exception)
        {
            ShowStartupMessage(InfoBarSeverity.Error, "无法读取开机自启动状态", "请检查 Windows 启动项或应用程序权限。");
        }
    }

    private async void AutostartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (updatingAutostartSwitch || !AutostartSwitch.IsEnabled) return;
        bool requested = AutostartSwitch.IsOn;
        AutostartSwitch.IsEnabled = false;
        try
        {
            bool enabled = await autostartService.SetEnabledAsync(requested);
            updatingAutostartSwitch = true;
            AutostartSwitch.IsOn = enabled;
            updatingAutostartSwitch = false;
            if (enabled != requested)
                ShowStartupMessage(InfoBarSeverity.Warning, "未能启用开机自启动", "请在 Windows 设置的启动应用中检查是否被禁用。");
            else
                ShowStartupMessage(InfoBarSeverity.Success, enabled ? "开机自启动已启用" : "开机自启动已关闭", "");
        }
        catch (Exception ex)
        {
            updatingAutostartSwitch = true;
            AutostartSwitch.IsOn = !requested;
            updatingAutostartSwitch = false;
            ShowStartupMessage(InfoBarSeverity.Error, "无法更改开机自启动", ex is InvalidOperationException ? ex.Message : "请检查 Windows 启动项和应用程序权限后重试。");
        }
        finally { AutostartSwitch.IsEnabled = true; }
    }

    private async void CloseToTraySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (updatingCloseToTraySwitch || !CloseToTraySwitch.IsEnabled || !settingsLoaded) return;
        bool requested = CloseToTraySwitch.IsOn;
        CloseToTraySwitch.IsEnabled = false;
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.MinimizeToTray = requested;
            await settingsService.SaveAsync(settings);
            closeToTray = requested;
            ShowStartupMessage(InfoBarSeverity.Success, "窗口关闭行为已保存", "");
        }
        catch (Exception)
        {
            updatingCloseToTraySwitch = true;
            CloseToTraySwitch.IsOn = closeToTray;
            updatingCloseToTraySwitch = false;
            ShowStartupMessage(InfoBarSeverity.Error, "无法保存窗口关闭行为", "请检查应用数据目录的权限和磁盘空间。");
        }
        finally
        {
            settingsEditGate.Release();
            CloseToTraySwitch.IsEnabled = trayAvailable;
        }
    }

    private void ShowStartupMessage(InfoBarSeverity severity, string title, string message)
    {
        StartupMessage.Severity = severity;
        StartupMessage.Title = title;
        StartupMessage.Message = message;
        StartupMessage.IsOpen = true;
    }

    private void ChooseServer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ServerFilePicker.Pick(WindowNative.GetWindowHandle(this));
            if (path != null)
            {
                if (!string.Equals(Path.GetFileName(path), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
                    ShowSettingsMessage(InfoBarSeverity.Error, "文件名不匹配", "请选择 llama-server.exe。");
                else
                {
                    ServerPath.Text = path;
                    _ = RefreshServerVersionAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "无法选择文件", $"请检查文件选择器是否可用，或直接输入可执行文件路径。错误：{ex.Message}");
        }
    }

    private async void ServerPath_LostFocus(object sender, RoutedEventArgs e) => await RefreshServerVersionAsync();

    private async void ServerPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SyclMultiGpuSwitch != null && CudaMultiGpuSwitch != null) await RefreshSyclDevicesAsync();
    }

    private async Task RefreshSyclDevicesAsync()
    {
        int generation = ++syclProbeGeneration;
        string path = ServerPath.Text.Trim();
        SyclMultiGpuSwitch.IsEnabled = false;
        SyclMultiGpuSwitch.IsOn = false;
        SyclMultiGpuPanel.Visibility = Visibility.Collapsed;
        CudaMultiGpuSwitch.IsEnabled = false;
        CudaMultiGpuSwitch.IsOn = false;
        CudaMultiGpuPanel.Visibility = Visibility.Collapsed;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !string.Equals(Path.GetFileName(path), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
        {
            SyclMultiGpuHint.Text = "选择服务程序后检测";
            return;
        }
        SyclMultiGpuHint.Text = "正在检测显卡…";
        try
        {
            var devices = await ServerDeviceProbe.ListAsync(path);
            if (generation != syclProbeGeneration) return;
            var cuda = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(devices, d => d.Name.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase)));
            if (cuda.Length >= 2)
            {
                CudaMultiGpuPanel.Visibility = Visibility.Visible;
                CudaMultiGpuSwitch.IsOn = savedCudaMultiGpu && string.Equals(path, savedCudaServerPath, StringComparison.OrdinalIgnoreCase);
                CudaMultiGpuSwitch.IsEnabled = true;
                CudaMultiGpuHint.Text = "保存后重启服务生效";
            }
            var sycl = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(devices, d => d.Name.StartsWith("SYCL", StringComparison.OrdinalIgnoreCase)));
            if (sycl.Length == 0) return;
            SyclMultiGpuPanel.Visibility = Visibility.Visible;
            if (sycl.Length < 2)
            {
                SyclMultiGpuHint.Text = "需要多张 SYCL 显卡";
                return;
            }
            SyclMultiGpuSwitch.IsOn = savedSyclMultiGpu && string.Equals(path, savedSyclServerPath, StringComparison.OrdinalIgnoreCase);
            SyclMultiGpuSwitch.IsEnabled = true;
            SyclMultiGpuHint.Text = "保存后重启服务生效";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            if (generation == syclProbeGeneration) SyclMultiGpuHint.Text = "显卡检测失败";
        }
    }

    private async Task RefreshServerVersionAsync()
    {
        int generation = ++versionProbeGeneration;
        string path = ServerPath.Text.Trim();
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !string.Equals(Path.GetFileName(path), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
        {
            ServerVersion.Text = "版本：请选择有效的 llama-server.exe";
            return;
        }
        ServerVersion.Text = "版本：检测中…";
        try
        {
            var version = await ServerVersionProbe.GetVersionAsync(path);
            if (generation == versionProbeGeneration && string.Equals(path, ServerPath.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                ServerVersion.Text = "版本：" + version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            if (generation == versionProbeGeneration && string.Equals(path, ServerPath.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                ServerVersion.Text = "版本：检测失败，请检查程序是否可运行";
        }
    }

    private async void FastFlowLmPath_LostFocus(object sender, RoutedEventArgs e) => await RefreshFastFlowLmVersionAsync();

    private async Task RefreshFastFlowLmVersionAsync()
    {
        int generation = ++flmVersionProbeGeneration;
        string path = FastFlowLmPath.Text.Trim();
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !string.Equals(Path.GetFileName(path), "flm.exe", StringComparison.OrdinalIgnoreCase))
        {
            FastFlowLmVersion.Text = "版本：请选择有效的 flm.exe";
            return;
        }
        FastFlowLmVersion.Text = "版本：检测中…";
        try
        {
            var version = await ServerVersionProbe.GetVersionAsync(path);
            if (generation == flmVersionProbeGeneration && string.Equals(path, FastFlowLmPath.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                FastFlowLmVersion.Text = "版本：" + version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            if (generation == flmVersionProbeGeneration && string.Equals(path, FastFlowLmPath.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                FastFlowLmVersion.Text = "版本：检测失败，请检查程序是否可运行";
        }
    }

    private void SettingsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (GpuSettingsContent == null || AmdNpuSettingsContent == null || IntelNpuSettingsContent == null) return;
        GpuSettingsContent.Visibility = ReferenceEquals(sender, GpuTab) ? Visibility.Visible : Visibility.Collapsed;
        AmdNpuSettingsContent.Visibility = ReferenceEquals(sender, AmdNpuTab) ? Visibility.Visible : Visibility.Collapsed;
        IntelNpuSettingsContent.Visibility = ReferenceEquals(sender, IntelNpuTab) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ChooseIntelNpuServer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ServerFilePicker.Pick(WindowNative.GetWindowHandle(this), "ovms.exe", "选择 ovms.exe");
            if (path == null) return;
            IntelNpuServerPath.Text = path;
            await ProbeIntelNpuServerAsync();
        }
        catch (Exception ex) { ShowIntelNpuMessage(InfoBarSeverity.Error, "无法选择文件", ex.Message); }
    }

    private async void IntelNpuServerPath_LostFocus(object sender, RoutedEventArgs e) => await ProbeIntelNpuServerAsync();

    private async Task<bool> ProbeIntelNpuServerAsync()
    {
        var path = IntelNpuServerPath.Text.Trim();
        var generation = ++intelNpuProbeGeneration;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !string.Equals(Path.GetFileName(path), "ovms.exe", StringComparison.OrdinalIgnoreCase))
        {
            IntelNpuVersion.Text = "请选择有效的 ovms.exe。";
            return false;
        }
        IntelNpuVersion.Text = "正在检测 OVMS 版本…";
        try
        {
            var version = await ServerVersionProbe.GetVersionAsync(path);
            if (generation != intelNpuProbeGeneration || !string.Equals(path, IntelNpuServerPath.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            bool isOvms = version.Contains("OpenVINO Model Server", StringComparison.OrdinalIgnoreCase);
            IntelNpuVersion.Text = isOvms ? version : "无法确认 OVMS 版本：" + version;
            return isOvms;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            if (generation == intelNpuProbeGeneration) IntelNpuVersion.Text = "检测失败：" + ex.Message;
            return false;
        }
    }

    private async void ChooseIntelNpuModels_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) IntelNpuModelsPath.Text = folder.Path;
        }
        catch (Exception ex) { ShowIntelNpuMessage(InfoBarSeverity.Error, "无法选择目录", ex.Message); }
    }

    private void ShowIntelNpuMessage(InfoBarSeverity severity, string title, string message)
    {
        IntelNpuMessage.Severity = severity;
        IntelNpuMessage.Title = title;
        IntelNpuMessage.Message = message;
        IntelNpuMessage.IsOpen = true;
    }

    private async void SaveIntelNpuSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!settingsLoaded) return;
        string path = IntelNpuServerPath.Text.Trim(), models = IntelNpuModelsPath.Text.Trim();
        if (!Path.IsPathFullyQualified(models) || !Directory.Exists(models) || string.Equals(Path.TrimEndingDirectorySeparator(models), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(models)!), StringComparison.OrdinalIgnoreCase))
        {
            ShowIntelNpuMessage(InfoBarSeverity.Error, "模型目录无效", "请选择存在的非磁盘根目录。");
            return;
        }
        static bool Valid(double value, int min, int max) => !double.IsNaN(value) && value >= min && value <= max && value == Math.Truncate(value);
        if (!Valid(IntelNpuContext.Value, 0, 1048576) || !Valid(IntelOvmsIdleUnload.Value, 0, 86400))
        {
            ShowIntelNpuMessage(InfoBarSeverity.Error, "参数无效", "请检查上下文长度和空闲卸载时间，均须为有效整数。");
            return;
        }
        if (!await ProbeIntelNpuServerAsync() || !string.Equals(path, IntelNpuServerPath.Text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            ShowIntelNpuMessage(InfoBarSeverity.Error, "OVMS 检测失败", "请选择有效的 ovms.exe。");
            return;
        }
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.IntelNpuServerExePath = path;
            settings.IntelNpuModelsDirectory = models;
            settings.IntelNpuContextSize = (int)IntelNpuContext.Value;
            settings.IntelOvmsIdleUnloadSeconds = (int)IntelOvmsIdleUnload.Value;
            await settingsService.SaveAsync(settings);
            ShowIntelNpuMessage(InfoBarSeverity.Success, "Intel NPU 设置已保存", unifiedProxy.IsRunning ? "重启服务后生效。" : "启动服务后生效。");
        }
        catch (Exception ex) { ShowIntelNpuMessage(InfoBarSeverity.Error, "保存失败", ex.Message); }
        finally { settingsEditGate.Release(); }
    }

    private async void ClearIntelNpuSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!settingsLoaded) return;
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.IntelNpuServerExePath = "";
            settings.IntelNpuModelsDirectory = "";
            await settingsService.SaveAsync(settings);
            ++intelNpuProbeGeneration;
            IntelNpuServerPath.Text = "";
            IntelNpuModelsPath.Text = "";
            IntelNpuVersion.Text = "版本：未检测";
            ShowIntelNpuMessage(InfoBarSeverity.Success, "Intel NPU 配置已清除", unifiedProxy.IsRunning ? "重启服务后生效。" : "");
        }
        catch (Exception ex) { ShowIntelNpuMessage(InfoBarSeverity.Error, "清除失败", ex.Message); }
        finally { settingsEditGate.Release(); }
    }

    private async Task DetectNpusAsync()
    {
        try
        {
            var devices = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                "System.Devices.Present:=System.StructuredQueryType.Boolean#True", null,
                Windows.Devices.Enumeration.DeviceInformationKind.Device);
            foreach (var device in devices)
            {
                string name = device.Name ?? "";
                string id = device.Id ?? "";
                bool npu = name.Contains("NPU", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("neural processing", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("IPU", StringComparison.OrdinalIgnoreCase) ||
                    (name.Contains("AI Boost", StringComparison.OrdinalIgnoreCase) &&
                     (name.Contains("Intel", StringComparison.OrdinalIgnoreCase) || id.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase)));
                if (!npu) continue;
                if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || id.Contains("VEN_1022", StringComparison.OrdinalIgnoreCase))
                    AmdNpuTab.Visibility = Visibility.Visible;
                if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase) || id.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase))
                {
                    intelNpuDetected = true;
                    IntelNpuTab.Visibility = Visibility.Visible;
                    IntelNpuModelsTab.Visibility = intelNpuModelsConfigured ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            ShowSettingsMessage(InfoBarSeverity.Warning, "NPU 检测失败", "无法枚举设备，请检查 Windows 设备驱动。");
        }
    }

    private void ChooseFastFlowLm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ServerFilePicker.Pick(WindowNative.GetWindowHandle(this), "flm.exe", "选择 flm.exe");
            if (path != null) { FastFlowLmPath.Text = path; _ = RefreshFastFlowLmVersionAsync(); }
        }
        catch (Exception ex)
        {
            NpuSettingsMessage.Severity = InfoBarSeverity.Error;
            NpuSettingsMessage.Title = "无法选择文件";
            NpuSettingsMessage.Message = ex.Message;
            NpuSettingsMessage.IsOpen = true;
        }
    }

    private async void ChooseNpuModels_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) FastFlowLmModelsPath.Text = folder.Path;
        }
        catch (Exception ex)
        {
            NpuSettingsMessage.Severity = InfoBarSeverity.Error;
            NpuSettingsMessage.Title = "无法选择目录";
            NpuSettingsMessage.Message = ex.Message;
            NpuSettingsMessage.IsOpen = true;
        }
    }

    private async void SaveNpuSettings_Click(object sender, RoutedEventArgs e)
    {
        string executable = FastFlowLmPath.Text.Trim();
        string directory = FastFlowLmModelsPath.Text.Trim();
        if (!settingsLoaded || !Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            !string.Equals(Path.GetFileName(executable), "flm.exe", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
        {
            NpuSettingsMessage.Severity = InfoBarSeverity.Error;
            NpuSettingsMessage.Title = "路径无效";
            NpuSettingsMessage.Message = "请选择存在的 flm.exe 和模型目录。";
            NpuSettingsMessage.IsOpen = true;
            return;
        }
        if (double.IsNaN(FastFlowLmContext.Value) || FastFlowLmContext.Value < 0 || FastFlowLmContext.Value > 1048576 || FastFlowLmContext.Value != Math.Truncate(FastFlowLmContext.Value) ||
            double.IsNaN(FastFlowLmIdleShutdown.Value) || FastFlowLmIdleShutdown.Value < 0 || FastFlowLmIdleShutdown.Value > 86400 || FastFlowLmIdleShutdown.Value != Math.Truncate(FastFlowLmIdleShutdown.Value) ||
            double.IsNaN(FastFlowLmQueueLength.Value) || FastFlowLmQueueLength.Value < 1 || FastFlowLmQueueLength.Value > 1024 || FastFlowLmQueueLength.Value != Math.Truncate(FastFlowLmQueueLength.Value) ||
            double.IsNaN(FastFlowLmSocketCount.Value) || FastFlowLmSocketCount.Value < FastFlowLmQueueLength.Value || FastFlowLmSocketCount.Value > 1024 || FastFlowLmSocketCount.Value != Math.Truncate(FastFlowLmSocketCount.Value) ||
            FastFlowLmPowerMode.SelectedItem is not ComboBoxItem { Tag: string })
        {
            NpuSettingsMessage.Severity = InfoBarSeverity.Error;
            NpuSettingsMessage.Title = "参数无效";
            NpuSettingsMessage.Message = "请检查参数；最大连接数不能小于请求队列长度。";
            NpuSettingsMessage.IsOpen = true;
            return;
        }
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.FastFlowLmExePath = executable;
            settings.FastFlowLmModelsDirectory = directory;
            settings.FastFlowLmContextSize = (int)FastFlowLmContext.Value;
            settings.FastFlowLmIdleShutdownSeconds = (int)FastFlowLmIdleShutdown.Value;
            settings.FastFlowLmQueueLength = (int)FastFlowLmQueueLength.Value;
            settings.FastFlowLmSocketCount = (int)FastFlowLmSocketCount.Value;
            settings.FastFlowLmPowerMode = (string)((ComboBoxItem)FastFlowLmPowerMode.SelectedItem).Tag;
            await settingsService.SaveAsync(settings);
            NpuSettingsMessage.Severity = InfoBarSeverity.Success;
            NpuSettingsMessage.Title = "NPU 设置已保存";
            NpuSettingsMessage.Message = unifiedProxy.IsRunning ? "重启服务后生效。" : "启动服务后生效。";
        }
        catch (Exception)
        {
            NpuSettingsMessage.Severity = InfoBarSeverity.Error;
            NpuSettingsMessage.Title = "保存失败";
            NpuSettingsMessage.Message = "请检查应用数据目录的权限和磁盘空间。";
        }
        finally { settingsEditGate.Release(); NpuSettingsMessage.IsOpen = true; }
    }

    private async void ChooseModels_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) ModelsPath.Text = folder.Path;
        }
        catch (Exception)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "无法选择目录", "请检查文件选择器是否可用，或直接输入模型目录路径。");
        }
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!settingsLoaded) return;
        var server = ServerPath.Text.Trim();
        var models = ModelsPath.Text.Trim();
        if (!Path.IsPathFullyQualified(server) || !File.Exists(server) ||
            !string.Equals(Path.GetFileName(server), "llama-server.exe", StringComparison.OrdinalIgnoreCase))
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "可执行文件无效", "请输入存在的 llama-server.exe 的绝对路径。");
            return;
        }
        if (!Path.IsPathFullyQualified(models) || !Directory.Exists(models) ||
            string.Equals(Path.TrimEndingDirectorySeparator(models), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(models)!), StringComparison.OrdinalIgnoreCase))
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "模型目录无效", "请输入存在的模型目录，不能使用磁盘根目录。");
            return;
        }
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(models).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "模型目录不可读", "请检查目录访问权限后重试。");
            return;
        }
        if (double.IsNaN(Port.Value) || Port.Value < 1 || Port.Value > 65535 || Port.Value != Math.Truncate(Port.Value) ||
            double.IsNaN(MaxModels.Value) || MaxModels.Value < 1 || MaxModels.Value > 64 || MaxModels.Value != Math.Truncate(MaxModels.Value) ||
            double.IsNaN(IdleUnload.Value) || IdleUnload.Value < 0 || IdleUnload.Value > 86400 || IdleUnload.Value != Math.Truncate(IdleUnload.Value) ||
            double.IsNaN(IdleSleep.Value) || IdleSleep.Value < 0 || IdleSleep.Value > 86400 || IdleSleep.Value != Math.Truncate(IdleSleep.Value) ||
            double.IsNaN(ContextSize.Value) || ContextSize.Value < 0 || ContextSize.Value > 1048576 || ContextSize.Value != Math.Truncate(ContextSize.Value) ||
            double.IsNaN(GpuLayers.Value) || GpuLayers.Value < -1 || GpuLayers.Value > 999 || GpuLayers.Value != Math.Truncate(GpuLayers.Value))
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "数值无效", "请检查端口、模型数量、空闲时间、上下文和 GPU 层数的范围，所有值须为整数。");
            return;
        }
        if (IdleSleep.Value > 0 && IdleUnload.Value > 0 && IdleUnload.Value < IdleSleep.Value)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "空闲时间无效", "启用睡眠和卸载时，卸载时间不能小于睡眠时间。");
            return;
        }
        SaveButton.IsEnabled = false;
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.ServerExePath = server;
            settings.ModelsDirectory = models;
            settings.Port = (int)Port.Value;
            settings.MaxLoadedModels = (int)MaxModels.Value;
            settings.IdleUnloadSeconds = (int)IdleUnload.Value;
            settings.IdleSleepSeconds = (int)IdleSleep.Value;
            settings.ContextSize = (int)ContextSize.Value;
            settings.GpuLayers = GpuLayers.Value < 0 ? null : (int)GpuLayers.Value;
            settings.EnableSyclMultiGpu = SyclMultiGpuSwitch.IsEnabled && SyclMultiGpuSwitch.IsOn;
            settings.SyclMultiGpuServerPath = settings.EnableSyclMultiGpu ? server : "";
            settings.EnableCudaMultiGpu = CudaMultiGpuSwitch.IsEnabled && CudaMultiGpuSwitch.IsOn;
            settings.CudaMultiGpuServerPath = settings.EnableCudaMultiGpu ? server : "";
            settings.MinimizeToTray = closeToTray;
            await settingsService.SaveAsync(settings);
            savedSyclMultiGpu = settings.EnableSyclMultiGpu;
            savedSyclServerPath = settings.SyclMultiGpuServerPath;
            savedCudaMultiGpu = settings.EnableCudaMultiGpu;
            savedCudaServerPath = settings.CudaMultiGpuServerPath;
            ShowSettingsMessage(InfoBarSeverity.Success, "设置已保存", serverController.IsRunning ? "服务设置将在重新启动服务后生效。" : "");
        }
        catch (Exception)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "保存失败", "请检查本地应用数据目录的访问权限和磁盘空间后重试。");
        }
        finally { settingsEditGate.Release(); SaveButton.IsEnabled = true; }
    }

    private void Port_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!settingsLoaded || double.IsNaN(args.NewValue) || args.NewValue < 1 || args.NewValue > 65535 || args.NewValue != Math.Truncate(args.NewValue)) return;
        portSaveTask = SavePortAsync();
    }

    private async Task SavePortAsync()
    {
        await settingsEditGate.WaitAsync();
        try
        {
            if (double.IsNaN(Port.Value) || Port.Value < 1 || Port.Value > 65535 || Port.Value != Math.Truncate(Port.Value)) return;
            var settings = await settingsService.LoadAsync();
            settings.Port = (int)Port.Value;
            await settingsService.SaveAsync(settings);
        }
        catch (Exception ex)
        {
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "保存端口失败";
            ServerMessage.Message = ex.Message;
            ServerMessage.IsOpen = true;
        }
        finally { settingsEditGate.Release(); }
    }

    private void ShowSettingsMessage(InfoBarSeverity severity, string title, string message)
    {
        SettingsMessage.Severity = severity;
        SettingsMessage.Title = title;
        SettingsMessage.Message = message;
        SettingsMessage.IsOpen = true;
    }

    private async void RefreshModels_Click(object sender, RoutedEventArgs e) => await RefreshModelsAsync();

    private async void ModelsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (GpuModelsHeader == null || NpuModelsHeader == null || ModelsList == null || NpuModelsList == null || IntelNpuModelsList == null || OpenModelConfigButton == null) return;
        bool npu = ReferenceEquals(sender, NpuModelsTab);
        bool intel = ReferenceEquals(sender, IntelNpuModelsTab);
        GpuModelsHeader.Visibility = ModelsList.Visibility = npu || intel ? Visibility.Collapsed : Visibility.Visible;
        NpuModelsHeader.Visibility = npu || intel ? Visibility.Visible : Visibility.Collapsed;
        NpuModelsList.Visibility = npu ? Visibility.Visible : Visibility.Collapsed;
        IntelNpuModelsList.Visibility = intel ? Visibility.Visible : Visibility.Collapsed;
        OpenModelConfigButton.Visibility = intel ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(OpenModelConfigButton, npu ? "打开应用设置文件，其中包含 NPU 模型配置" : "打开 GPU 模型配置文件");
        if (ModelsPanel.Visibility == Visibility.Visible) await RefreshModelsAsync();
    }

    private async void OpenModelConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = NpuModelsTab.IsChecked == true ? await settingsService.EnsureFileAsync() : await profileService.EnsureFileAsync();
            NotepadLauncher.Open(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "无法打开模型配置文件";
            ModelsMessage.Message = "请检查配置目录的访问权限和记事本是否可用。";
            ModelsMessage.IsOpen = true;
        }
    }

    private void OpenDecisionModels_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = GetServerDataDirectory();
            var path = DecisionModelCatalog.EnsureFile(directory, Path.Combine(AppContext.BaseDirectory, "Assets", "decision-models.json"));
            NotepadLauncher.Open(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "无法打开模型类型清单";
            ModelsMessage.Message = ex.Message;
            ModelsMessage.IsOpen = true;
        }
    }

    private async Task RefreshModelsAsync()
    {
        if (scanningModels) return;
        scanningModels = true;
        RefreshModelsButton.IsEnabled = false;
        GpuModelsTab.IsEnabled = false;
        NpuModelsTab.IsEnabled = false;
        IntelNpuModelsTab.IsEnabled = false;
        ModelsMessage.IsOpen = false;
        try
        {
            var settings = await settingsService.LoadAsync();
            System.Collections.Generic.IReadOnlySet<string> decisionModels;
            try
            {
                decisionModels = await DecisionModelCatalog.LoadOrCreateAsync(GetServerDataDirectory(), Path.Combine(AppContext.BaseDirectory, "Assets", "decision-models.json"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                ModelsMessage.Severity = InfoBarSeverity.Error;
                ModelsMessage.Title = "无法读取决策模型清单";
                ModelsMessage.Message = ex.Message;
                ModelsMessage.IsOpen = true;
                return;
            }
            bool npuConfigured = !string.IsNullOrWhiteSpace(settings.FastFlowLmExePath) && !string.IsNullOrWhiteSpace(settings.FastFlowLmModelsDirectory);
            NpuModelsTab.Visibility = npuConfigured ? Visibility.Visible : Visibility.Collapsed;
            intelNpuModelsConfigured = !string.IsNullOrWhiteSpace(settings.IntelNpuModelsDirectory);
            bool intelConfigured = intelNpuDetected && intelNpuModelsConfigured;
            IntelNpuModelsTab.Visibility = intelConfigured ? Visibility.Visible : Visibility.Collapsed;
            if (!npuConfigured && NpuModelsTab.IsChecked == true) GpuModelsTab.IsChecked = true;
            if (!intelConfigured && IntelNpuModelsTab.IsChecked == true) GpuModelsTab.IsChecked = true;
            if (IntelNpuModelsTab.IsChecked == true)
            {
                if (!Directory.Exists(settings.IntelNpuModelsDirectory)) throw new DirectoryNotFoundException();
                var intelModels = IntelOvmsController.ApplyModelNames(IntelOvmsController.ScanModels(settings.IntelNpuModelsDirectory), settings.IntelOvmsModelNames);
                IntelNpuModelsList.ItemsSource = intelModels;
                ModelsMessage.Severity = InfoBarSeverity.Informational;
                ModelsMessage.Title = $"发现 {intelModels.Count} 个 Intel NPU 模型";
                ModelsMessage.Message = "统一接口使用模型名称；OVMS 每次加载一个模型。";
                ModelsMessage.IsOpen = true;
                RefreshIntelNpuModelStates();
                return;
            }
            if (NpuModelsTab.IsChecked == true)
            {
                if (!Directory.Exists(settings.FastFlowLmModelsDirectory))
                    throw new DirectoryNotFoundException();
                var npuModels = await npuModelLibrary.ScanAsync(settings.FastFlowLmModelsDirectory);
                System.Collections.Generic.IReadOnlyList<FastFlowLmModelMapping> mappings;
                try { mappings = await FastFlowLmModelMappings.LoadAsync(settings); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { mappings = Array.Empty<FastFlowLmModelMapping>(); }
                foreach (var npuModel in npuModels)
                {
                    npuModel.IsDecisionModel = decisionModels.Contains(npuModel.NativeName);
                    var mapping = System.Linq.Enumerable.FirstOrDefault(mappings, item => string.Equals(item.Path, npuModel.Path, StringComparison.OrdinalIgnoreCase));
                    npuModel.IsEmbeddingModel = !npuModel.IsDecisionModel && (npuModel.IsEmbeddingModel || mapping?.IsEmbedding == true);
                    var savedName = System.Linq.Enumerable.FirstOrDefault(settings.FastFlowLmModelNames ?? new(), pair => string.Equals(pair.Key, npuModel.Path, StringComparison.OrdinalIgnoreCase)).Value;
                    if (!string.IsNullOrWhiteSpace(savedName)) npuModel.SetName(savedName);
                }
                NpuModelsList.ItemsSource = npuModels;
                ModelsMessage.Severity = InfoBarSeverity.Informational;
                ModelsMessage.Title = $"发现 {npuModels.Count} 个 NPU 模型";
                ModelsMessage.Message = "模型状态由服务提供。";
                ModelsMessage.IsOpen = true;
                await RefreshNpuModelStatesAsync();
                return;
            }
            if (string.IsNullOrWhiteSpace(settings.ModelsDirectory) || !Directory.Exists(settings.ModelsDirectory))
            {
                ModelsMessage.Severity = InfoBarSeverity.Warning;
                ModelsMessage.Title = "尚未设置模型目录";
                ModelsMessage.Message = "请先在设置中选择模型目录并保存。";
                ModelsMessage.IsOpen = true;
                return;
            }
            var models = await modelLibrary.ScanAsync(settings.ModelsDirectory);
            var profiles = await profileService.RefreshAsync(models);
            foreach (var model in models)
            {
                model.IsDecisionModel = decisionModels.Contains(model.NativeName);
                if (model.IsDecisionModel) model.IsEmbeddingModel = false;
                var profile = System.Linq.Enumerable.FirstOrDefault(profiles, p => string.Equals(p.ModelPath, model.Path, StringComparison.OrdinalIgnoreCase));
                if (profile != null) model.SetName(profile.Name);
            }
            ModelsList.ItemsSource = models;
            var unconfigured = System.Linq.Enumerable.Count(models, model => !System.Linq.Enumerable.Any(profiles, p => string.Equals(p.ModelPath, model.Path, StringComparison.OrdinalIgnoreCase)));
            ModelsMessage.Severity = unconfigured > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            ModelsMessage.Title = $"发现 {models.Count} 个模型";
            ModelsMessage.Message = unconfigured > 0
                ? $"{unconfigured} 个模型的名称与已有配置重复，未自动创建配置；请先处理名称冲突。"
                : "模型状态由服务提供；配置可在右侧面板中调整。";
            ModelsMessage.IsOpen = true;
            await RefreshModelStatesAsync();
        }
        catch (Exception)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "模型库扫描失败";
            ModelsMessage.Message = "请检查模型目录是否存在且可读取，然后重试。";
            ModelsMessage.IsOpen = true;
        }
        finally { scanningModels = false; RefreshModelsButton.IsEnabled = true; GpuModelsTab.IsEnabled = true; NpuModelsTab.IsEnabled = true; IntelNpuModelsTab.IsEnabled = true; }
    }

    private void RefreshIntelNpuModelStates()
    {
        if (modelActionPending || IntelNpuModelsList.ItemsSource is not System.Collections.Generic.IEnumerable<ModelEntry> models) return;
        System.Text.Json.Nodes.JsonArray? catalog;
        try { catalog = intelNpuController.GetCatalog()["data"]?.AsArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            foreach (var model in models) model.RuntimeState = "状态不可用";
            return;
        }
        foreach (var model in models)
        {
            if (!unifiedProxy.IsRunning || !intelNpuController.IsRunning) { model.RuntimeState = "服务未运行"; continue; }
            var entry = catalog == null ? null : System.Linq.Enumerable.FirstOrDefault(catalog, item => string.Equals(item?["id"]?.GetValue<string>(), model.Name, StringComparison.OrdinalIgnoreCase));
            model.RuntimeState = unifiedProxy.IsModelLoading(ModelBackend.IntelNpu, model.Name) ? "加载中" : entry?["status"]?["value"]?.GetValue<string>() switch { "loaded" => "已加载", "sleeping" => "休眠中", "failed" => "加载失败", "unloaded" => "未加载", _ => "服务未发现" };
        }
        if (selectedIntelNpuModel != null) DrawerModelState.Text = $"当前状态：{selectedIntelNpuModel.RuntimeState}";
    }

    private async void ToggleIntelNpuModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModelEntry model } || !model.CanToggle || modelActionPending) return;
        bool load = model.RuntimeState is "未加载" or "加载失败";
        modelActionPending = true;
        model.IsUnloading = !load;
        model.RuntimeState = load ? "加载中" : "卸载中";
        try
        {
            await unifiedProxy.ChangeModelAsync(model.Name, load);
            ModelsMessage.Severity = InfoBarSeverity.Success;
            ModelsMessage.Title = load ? "Intel NPU 模型已加载" : "Intel NPU 模型已卸载";
            ModelsMessage.Message = "";
        }
        catch (Exception ex)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "Intel NPU 模型操作失败";
            ModelsMessage.Message = ex.Message;
        }
        finally { model.IsUnloading = false; modelActionPending = false; ModelsMessage.IsOpen = true; RefreshIntelNpuModelStates(); }
    }

    private void UpdateRequestLoadingStates()
    {
        if (ModelsPanel.Visibility != Visibility.Visible) return;
        if (ModelsList.ItemsSource is System.Collections.Generic.IEnumerable<ModelEntry> gpuModels)
            foreach (var model in gpuModels)
                if (unifiedProxy.IsModelLoading(ModelBackend.Gpu, model.ActiveName)) model.RuntimeState = "加载中";
        if (NpuModelsList.ItemsSource is System.Collections.Generic.IEnumerable<FastFlowLmModel> npuModels)
            foreach (var model in npuModels)
                if (unifiedProxy.IsModelLoading(ModelBackend.Npu, model.Path)) model.RuntimeState = "加载中";
    }

    private async Task RefreshNpuModelStatesAsync()
    {
        if (pollingNpuModelStates || modelActionPending || ModelsPanel.Visibility != Visibility.Visible || NpuModelsList.ItemsSource is not System.Collections.Generic.IEnumerable<FastFlowLmModel> models) return;
        pollingNpuModelStates = true;
        try
        {
            if (!unifiedProxy.IsRunning || !npuProxy.IsRunning)
            {
                foreach (var model in models) model.RuntimeState = "服务未运行";
                return;
            }
            var mappings = await npuProxy.GetMappingsAsync();
            if (System.Linq.Enumerable.Any(models, model => unifiedProxy.IsModelLoading(ModelBackend.Npu, model.Path))) return;
            var loaded = await npuProxy.GetLoadedModelTagsAsync();
            foreach (var model in models)
            {
                var mapping = System.Linq.Enumerable.FirstOrDefault(mappings, item => string.Equals(item.Path, model.Path, StringComparison.OrdinalIgnoreCase));
                model.RuntimeState = unifiedProxy.IsModelLoading(ModelBackend.Npu, model.Path) ? "加载中" : mapping == null ? "未匹配 FLM 模型" : loaded.Contains(mapping.Tag) ? "已加载" : "未加载";
            }
        }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            foreach (var model in models) model.RuntimeState = "状态不可用";
        }
        finally
        {
            pollingNpuModelStates = false;
            if (selectedNpuModel != null) DrawerModelState.Text = $"当前状态：{selectedNpuModel.RuntimeState}";
        }
    }

    private async void ToggleNpuModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FastFlowLmModel model } || !model.CanToggle || modelActionPending) return;
        bool load = model.RuntimeState == "未加载";
        modelActionPending = true;
        model.RuntimeState = load ? "加载中" : "卸载中";
        try
        {
            await unifiedProxy.ChangeModelAsync(model.Name, load);
            ModelsMessage.Severity = InfoBarSeverity.Success;
            ModelsMessage.Title = load ? "NPU 模型已加载" : "NPU 模型已卸载";
            ModelsMessage.Message = "";
        }
        catch (Exception ex)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "NPU 模型操作失败";
            ModelsMessage.Message = ex.Message;
        }
        finally
        {
            modelActionPending = false;
            ModelsMessage.IsOpen = true;
            await RefreshNpuModelStatesAsync();
            await RefreshModelStatesAsync();
        }
    }

    private async void ConfigureIntelNpuModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModelEntry model }) return;
        selectedModel = null;
        selectedNpuModel = null;
        selectedIntelNpuModel = model;
        DrawerModelName.Text = model.Name;
        DrawerModelPath.Text = model.Path;
        DrawerModelState.Text = $"当前状态：{model.RuntimeState}";
        GpuModelConfigContent.Visibility = Visibility.Collapsed;
        NpuModelConfigContent.Visibility = Visibility.Collapsed;
        IntelNpuModelConfigContent.Visibility = Visibility.Visible;
        IntelEmbeddingSettings.Visibility = model.IsEmbeddingModel ? Visibility.Visible : Visibility.Collapsed;
        IntelModelInputHint.Text = model.IsEmbeddingModel
            ? "0 继承 Intel NPU 全局设置；全局为 0 时使用 512。"
            : "0 继承 Intel NPU 全局设置；全局为 0 时使用 OVMS 默认值。这是提示长度，不是总上下文长度。";
        IntelModelInputLength.Value = 0;
        IntelModelPooling.SelectedIndex = 0;
        IntelModelTruncate.SelectedIndex = 0;
        ModelConfigMessage.IsOpen = false;
        SaveModelButton.IsEnabled = false;
        ModelDrawerOverlay.Visibility = Visibility.Visible;
        try
        {
            var settings = await settingsService.LoadAsync();
            if (!ReferenceEquals(selectedIntelNpuModel, model)) return;
            var profile = settings.IntelOvmsModelSettings == null ? null : System.Linq.Enumerable.FirstOrDefault(settings.IntelOvmsModelSettings, pair => string.Equals(pair.Key, model.Path, StringComparison.OrdinalIgnoreCase)).Value;
            profile?.Validate();
            IntelModelInputLength.Value = profile?.InputLength ?? 0;
            IntelModelPooling.SelectedIndex = profile?.Pooling switch { "LAST" => 1, "MEAN" => 2, "CLS" => 3, _ => 0 };
            IntelModelTruncate.SelectedIndex = profile?.Truncate switch { false => 1, true => 2, _ => 0 };
            SaveModelButton.IsEnabled = true;
        }
        catch (Exception ex) { if (ReferenceEquals(selectedIntelNpuModel, model)) ShowModelConfigMessage(InfoBarSeverity.Error, "无法读取模型配置", ex.Message); }
    }

    private async Task SaveIntelNpuModelConfigAsync(ModelEntry model)
    {
        double length = IntelModelInputLength.Value;
        if (double.IsNaN(length) || length < 0 || length > 1048576 || length != Math.Truncate(length) || IntelModelPooling.SelectedItem is not ComboBoxItem { Tag: string pooling } || IntelModelTruncate.SelectedItem is not ComboBoxItem { Tag: string truncate })
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "参数无效", "请输入有效的整数长度并选择池化和截断方式。");
            return;
        }
        var profile = new IntelOvmsModelSettings
        {
            InputLength = length == 0 ? null : (int)length,
            Pooling = model.IsEmbeddingModel && pooling != "default" ? pooling : null,
            Truncate = model.IsEmbeddingModel ? truncate switch { "true" => true, "false" => false, _ => null } : null
        };
        SaveModelButton.IsEnabled = false;
        bool saved = false;
        try
        {
            profile.Validate();
            await settingsEditGate.WaitAsync();
            try
            {
                var settings = await settingsService.LoadAsync();
                settings.IntelOvmsModelSettings ??= new(StringComparer.OrdinalIgnoreCase);
                var existing = System.Linq.Enumerable.FirstOrDefault(settings.IntelOvmsModelSettings.Keys, path => string.Equals(path, model.Path, StringComparison.OrdinalIgnoreCase));
                if (existing != null) settings.IntelOvmsModelSettings.Remove(existing);
                if (profile.InputLength != null || profile.Pooling != null || profile.Truncate != null) settings.IntelOvmsModelSettings[model.Path] = profile;
                await settingsService.SaveAsync(settings);
                saved = true;
                await intelNpuController.UpdateModelSettingsAsync(model.Path, profile);
            }
            finally { settingsEditGate.Release(); }
            if (ReferenceEquals(selectedIntelNpuModel, model)) ShowModelConfigMessage(InfoBarSeverity.Success, "配置已保存", "重新加载该模型后生效；嵌入模型若重载失败，请重启服务。");
        }
        catch (Exception ex) { if (ReferenceEquals(selectedIntelNpuModel, model)) ShowModelConfigMessage(InfoBarSeverity.Error, saved ? "配置已保存，无法更新运行中的服务" : "保存失败", saved ? "请重启服务使配置生效。" : ex.Message); }
        finally { if (ReferenceEquals(selectedIntelNpuModel, model)) SaveModelButton.IsEnabled = true; }
    }

    private async void ConfigureNpuModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FastFlowLmModel model }) return;
        selectedModel = null;
        selectedIntelNpuModel = null;
        selectedNpuModel = model;
        DrawerModelName.Text = model.Name;
        DrawerModelPath.Text = model.Path;
        DrawerModelState.Text = $"当前状态：{model.RuntimeState}";
        GpuModelConfigContent.Visibility = Visibility.Collapsed;
        NpuModelConfigContent.Visibility = Visibility.Visible;
        IntelNpuModelConfigContent.Visibility = Visibility.Collapsed;
        ModelConfigMessage.IsOpen = false;
        NpuModelContext.Value = 0;
        NpuModelPrefill.Value = 0;
        SaveModelButton.IsEnabled = false;
        ModelDrawerOverlay.Visibility = Visibility.Visible;
        try
        {
            var settings = await settingsService.LoadAsync();
            if (!ReferenceEquals(selectedNpuModel, model)) return;
            var profile = settings.FastFlowLmModelSettings == null ? null : System.Linq.Enumerable.FirstOrDefault(settings.FastFlowLmModelSettings, pair => string.Equals(pair.Key, model.Path, StringComparison.OrdinalIgnoreCase)).Value;
            NpuModelContext.Value = profile?.ContextSize ?? 0;
            NpuModelPrefill.Value = profile?.PrefillChunkLength ?? 0;
            SaveModelButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(selectedNpuModel, model)) ShowModelConfigMessage(InfoBarSeverity.Error, "无法读取模型配置", ex.Message);
        }
    }

    private async Task SaveNpuModelConfigAsync(FastFlowLmModel model)
    {
        double context = NpuModelContext.Value, prefill = NpuModelPrefill.Value;
        if (double.IsNaN(context) || context < 0 || context > 1048576 || context != Math.Truncate(context) ||
            double.IsNaN(prefill) || prefill < 0 || prefill > 1048576 || prefill != Math.Truncate(prefill))
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "参数无效", "请输入有效的整数参数。");
            return;
        }
        var updated = new FastFlowLmModelSettings { ContextSize = (int)context, PrefillChunkLength = (int)prefill };
        SaveModelButton.IsEnabled = false;
        try
        {
            await settingsEditGate.WaitAsync();
            try
            {
                var settings = await settingsService.LoadAsync();
                settings.FastFlowLmModelSettings ??= new(StringComparer.OrdinalIgnoreCase);
                var existing = System.Linq.Enumerable.FirstOrDefault(settings.FastFlowLmModelSettings.Keys, path => string.Equals(path, model.Path, StringComparison.OrdinalIgnoreCase));
                if (existing != null) settings.FastFlowLmModelSettings.Remove(existing);
                settings.FastFlowLmModelSettings[model.Path] = updated;
                await settingsService.SaveAsync(settings);
                npuProxy.UpdateModelSettings(model.Path, updated);
            }
            finally { settingsEditGate.Release(); }
            if (ReferenceEquals(selectedNpuModel, model)) ShowModelConfigMessage(InfoBarSeverity.Success, "配置已保存", "重新加载模型后生效。");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(selectedNpuModel, model)) ShowModelConfigMessage(InfoBarSeverity.Error, "保存失败", ex.Message);
        }
        finally { if (ReferenceEquals(selectedNpuModel, model)) SaveModelButton.IsEnabled = true; }
    }

    private async void ConfigureModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModelEntry model })
        {
            selectedNpuModel = null;
            selectedIntelNpuModel = null;
            selectedModel = model;
            GpuModelConfigContent.Visibility = Visibility.Visible;
            NpuModelConfigContent.Visibility = Visibility.Collapsed;
            IntelNpuModelConfigContent.Visibility = Visibility.Collapsed;
            DrawerModelName.Text = model.Name;
            DrawerModelPath.Text = model.Path;
            ModelPropertiesText.Text = "模型加载后可读取服务报告的参数。";
            UpdateDrawerState(model);
            ModelConfigMessage.IsOpen = false;
            ModelContext.Value = 0;
            ModelParallel.Value = 0;
            ModelGpuLayers.Value = -1;
            ModelBatch.Value = 0;
            ModelMicroBatch.Value = 0;
            EnableDspark.IsOn = false;
            EnableDspark.IsEnabled = false;
            DsparkDetectionText.Text = "正在读取配置…";
            SaveModelButton.IsEnabled = false;
            ModelDrawerOverlay.Visibility = Visibility.Visible;
            try
            {
                var profiles = await profileService.LoadAsync();
                if (!ReferenceEquals(selectedModel, model)) return;
                var profile = System.Linq.Enumerable.FirstOrDefault(profiles, p => string.Equals(p.ModelPath, model.Path, StringComparison.OrdinalIgnoreCase));
                ModelContext.Value = profile?.ContextSize ?? 0;
                ModelParallel.Value = profile?.ParallelSlots ?? 0;
                UpdateParallelHint();
                ModelGpuLayers.Value = profile?.GpuLayers ?? -1;
                ModelBatch.Value = profile?.BatchSize ?? 0;
                ModelMicroBatch.Value = profile?.MicroBatchSize ?? 0;
                EnableDspark.IsOn = !string.IsNullOrWhiteSpace(profile?.DsparkDraftModelPath);
                EnableDspark.IsEnabled = model.DsparkDraftModelPath != null || EnableDspark.IsOn;
                DsparkDetectionText.Text = model.DsparkDraftModelPath != null
                    ? $"已扫描到：{Path.GetFileName(model.DsparkDraftModelPath)}。请确认草稿模型与主模型兼容。"
                    : model.DsparkAmbiguous
                        ? "同目录中有多个主模型或 DSpark 文件，无法确定对应关系。"
                        : "同目录中未扫描到 DSpark 草稿模型。";
                SaveModelButton.IsEnabled = model.IsComplete;
                if (!model.IsComplete) ShowModelConfigMessage(InfoBarSeverity.Warning, "模型分片不完整", "请补齐分片后再配置。");
            }
            catch (Exception)
            {
                ShowModelConfigMessage(InfoBarSeverity.Error, "无法读取模型配置", "请检查模型配置文件和目录访问权限。");
            }
        }
    }

    private async Task RefreshModelStatesAsync()
    {
        if (pollingModelStates || ModelsPanel.Visibility != Visibility.Visible || ModelsList.ItemsSource is not System.Collections.Generic.IEnumerable<ModelEntry> models) return;
        pollingModelStates = true;
        try
        {
            if (!serverController.IsRunning)
            {
                foreach (var model in models) { model.IsUnloading = false; model.RuntimeState = unifiedProxy.IsModelLoading(ModelBackend.Gpu, model.ActiveName) ? "加载中" : "服务未运行"; }
            }
            else
            {
                var states = await serverController.GetModelStatesAsync();
                foreach (var model in models)
                {
                    model.ActiveName = serverController.GetActiveModelName(model.Path, model.NativeName);
                    model.RuntimeState = unifiedProxy.IsModelLoading(ModelBackend.Gpu, model.ActiveName) ? "加载中" : states.TryGetValue(model.ActiveName, out var state) ? state switch
                    {
                        "loaded" => "已加载", "loading" => "加载中", "unloaded" => "未加载",
                        "sleeping" => "休眠中", "failed" or "error" => "加载失败", _ => "未知"
                    } : "服务未发现";
                    if (model.RuntimeState is "未加载" or "加载失败" or "服务未发现") model.IsUnloading = false;
                }
            }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            foreach (var model in models) model.RuntimeState = "状态不可用";
        }
        finally
        {
            pollingModelStates = false;
            if (selectedModel != null) UpdateDrawerState(selectedModel);
        }
    }

    private void UpdateDrawerState(ModelEntry model)
    {
        DrawerModelState.Text = $"当前状态：{model.RuntimeState}";
        ReadModelPropertiesButton.IsEnabled = model.RuntimeState == "已加载" && !modelActionPending && !model.IsUnloading;
        if (model.RuntimeState != "已加载") ModelPropertiesText.Text = "模型加载后可读取服务报告的参数。";
        LoadModelButton.IsEnabled = !modelActionPending && model.IsComplete && model.RuntimeState is "未加载" or "加载失败";
        UnloadModelButton.IsEnabled = !modelActionPending && !model.IsUnloading && (model.RuntimeState is "已加载" or "加载中" or "休眠中");
    }

    private async void ReadModelProperties_Click(object sender, RoutedEventArgs e)
    {
        var model = selectedModel;
        if (model == null || model.RuntimeState != "已加载") return;
        ReadModelPropertiesButton.IsEnabled = false;
        ModelPropertiesText.Text = "正在读取服务报告的参数…";
        try
        {
            var result = await serverController.GetModelPropertiesAsync(model.ActiveName);
            var profiles = await profileService.LoadAsync();
            var profile = System.Linq.Enumerable.FirstOrDefault(profiles, p => string.Equals(p.ModelPath, model.Path, StringComparison.OrdinalIgnoreCase));
            var global = await settingsService.LoadAsync();
            if (!ReferenceEquals(selectedModel, model)) return;
            string context = result.Context?.ToString() ?? "未报告";
            string slots = result.Slots?.ToString() ?? "未报告";
            int? expected = profile?.ContextSize ?? (global.ContextSize > 0 ? global.ContextSize : null);
            string comparison = expected == null ? "未显式设置上下文，无法比较。" :
                result.Context == null ? "服务未报告上下文，无法比较。" :
                result.Slots != 1 ? "多槽或槽位未知，不能直接按总上下文比较。" :
                result.Context == expected ? "与已保存的上下文设置一致。" : "与已保存的上下文设置不一致，请检查是否已应用。";
            string slotComparison = profile?.ParallelSlots is not int expectedSlots ? "未显式设置槽位数。" :
                result.Slots == null ? "服务未报告槽位数，无法比较。" :
                result.Slots == expectedSlots ? "槽位数与已保存设置一致。" : "槽位数与已保存设置不一致，请检查是否已重启服务。";
            ModelPropertiesText.Text = $"{DateTime.Now:HH:mm:ss} 读取：服务报告 n_ctx {context}，槽位数 {slots}。{comparison} {slotComparison} GPU 层数未由此接口报告，暂无法验证。";
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(selectedModel, model)) ModelPropertiesText.Text = "读取失败，请确认模型仍已加载并检查服务日志。";
        }
        finally { if (ReferenceEquals(selectedModel, model)) UpdateDrawerState(model); }
    }

    private async void LoadModel_Click(object sender, RoutedEventArgs e) { if (selectedModel != null) await ChangeModelStateAsync(selectedModel, true); }
    private async void UnloadModel_Click(object sender, RoutedEventArgs e) { if (selectedModel != null) await ChangeModelStateAsync(selectedModel, false); }
    private async void ToggleModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModelEntry model } && model.CanToggle)
            await ChangeModelStateAsync(model, model.RuntimeState is "未加载" or "加载失败");
    }

    private async Task ChangeModelStateAsync(ModelEntry model, bool load)
    {
        if (modelActionPending) return;
        modelActionPending = true;
        if (!load) { model.UnloadAttempt++; model.IsUnloading = true; }
        if (selectedModel == model) UpdateDrawerState(model);
        try
        {
            await unifiedProxy.ChangeModelAsync(model.ActiveName, load);
            _ = MonitorServiceAsync();
            if (!load) _ = ClearStalledUnloadAsync(model, model.UnloadAttempt);
            if (selectedModel == model) ShowModelConfigMessage(InfoBarSeverity.Informational, load ? "已发送加载请求" : "已发送卸载请求", "实际状态以服务返回为准。");
            await RefreshModelStatesAsync();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            if (!load) model.IsUnloading = false;
            if (selectedModel == model) ShowModelConfigMessage(InfoBarSeverity.Error, "操作失败", "请检查服务状态和日志后重试。");
            else
            {
                ModelsMessage.Severity = InfoBarSeverity.Error;
                ModelsMessage.Title = "模型操作失败";
                ModelsMessage.Message = "请检查服务状态和日志后重试。";
                ModelsMessage.IsOpen = true;
            }
        }
        finally { modelActionPending = false; if (selectedModel != null) UpdateDrawerState(selectedModel); }
    }

    private async Task ClearStalledUnloadAsync(ModelEntry model, int attempt)
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (!model.IsUnloading || model.UnloadAttempt != attempt) return;
        model.IsUnloading = false;
        if (selectedModel == model)
        {
            ShowModelConfigMessage(InfoBarSeverity.Warning, "卸载状态未确认", "请检查服务状态和日志后重试。");
            UpdateDrawerState(model);
        }
    }

    private void CloseModelDrawer_Click(object sender, RoutedEventArgs e)
    {
        ModelDrawerOverlay.Visibility = Visibility.Collapsed;
        selectedModel = null;
        selectedNpuModel = null;
        selectedIntelNpuModel = null;
    }

    private void ModelDrawerBackdrop_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        ModelDrawerOverlay.Visibility = Visibility.Collapsed;
        selectedModel = null;
        selectedNpuModel = null;
        selectedIntelNpuModel = null;
    }

    private async void SaveModelConfig_Click(object sender, RoutedEventArgs e)
    {
        if (selectedIntelNpuModel is { } intelModel) { await SaveIntelNpuModelConfigAsync(intelModel); return; }
        if (selectedNpuModel is { } npuModel) { await SaveNpuModelConfigAsync(npuModel); return; }
        var model = selectedModel;
        if (model == null) return;
        ModelProfile profile;
        try
        {
            profile = new ModelProfile { Name = model.Name, ModelPath = model.Path,
                ContextSize = ModelParameterRegistry.Context.ParseInput(ModelContext.Value),
                GpuLayers = ModelParameterRegistry.GpuLayers.ParseInput(ModelGpuLayers.Value),
                ParallelSlots = ModelParameterRegistry.Parallel.ParseInput(ModelParallel.Value),
                BatchSize = ModelParameterRegistry.Batch.ParseInput(ModelBatch.Value),
                MicroBatchSize = ModelParameterRegistry.MicroBatch.ParseInput(ModelMicroBatch.Value) };
            ModelParameterRegistry.Validate(profile);
        }
        catch (InvalidDataException ex)
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "参数无效", ex.Message);
            return;
        }
        if (ModelsList.ItemsSource is System.Collections.Generic.IEnumerable<ModelEntry> models &&
            System.Linq.Enumerable.Count(models, m => string.Equals(m.Name, model.Name, StringComparison.OrdinalIgnoreCase)) > 1)
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "模型名称重复", "请先处理模型目录中的同名条目。");
            return;
        }
        var draftPath = model.DsparkDraftModelPath;
        if (EnableDspark.IsOn &&
            (draftPath == null || !File.Exists(draftPath)))
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "未找到草稿模型", "请检查模型目录中的 DSpark 文件并刷新模型库，或关闭 DSpark。");
            return;
        }
        SaveModelButton.IsEnabled = false;
        try
        {
            profile.DsparkDraftModelPath = EnableDspark.IsOn ? draftPath : null;
            await profileService.SaveAsync(profile);
            ShowModelConfigMessage(InfoBarSeverity.Success, "配置已保存", "将在下次启动服务时使用。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "保存失败", "请检查配置文件和目录访问权限。");
        }
        finally { SaveModelButton.IsEnabled = true; }
    }

    private void ModelContextOrParallel_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateParallelHint();

    private static void ConfigureParameterInput(NumberBox input, IntegerModelParameter parameter)
    {
        input.Minimum = Math.Min(parameter.InheritValue, parameter.Minimum);
        input.Maximum = parameter.Maximum;
    }

    private void UpdateParallelHint()
    {
        if (ModelParallelHint == null || ModelContext == null || ModelParallel == null) return;
        var context = ModelContext.Value;
        var slots = ModelParallel.Value;
        ModelParallelHint.Text = slots > 0 && context > 0
            ? $"估算每槽上下文约 {Math.Floor(context / slots):N0}；实际容量以服务为准。"
            : "槽位数 0 使用服务默认值；设置上下文和槽位数后可估算每槽容量。";
    }

    private void ShowModelConfigMessage(InfoBarSeverity severity, string title, string message)
    {
        ModelConfigMessage.Severity = severity;
        ModelConfigMessage.Title = title;
        ModelConfigMessage.Message = message;
        ModelConfigMessage.IsOpen = true;
    }

    private async void EditIntelNpuModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModelEntry model } button) return;
        if (model.EditingNameActive) { await SaveIntelNpuModelNameAsync(model); return; }
        model.EditingName = model.Name;
        model.EditingNameActive = true;
        if (button.Parent is Grid grid && grid.Children[1] is TextBox editor)
        {
            editor.Text = model.Name;
            editor.Focus(FocusState.Programmatic);
            editor.SelectAll();
        }
    }

    private async void RenameIntelNpuModel_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: ModelEntry model } editor) return;
        if (e.Key == Windows.System.VirtualKey.Escape) { model.EditingNameActive = false; e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Enter) { model.EditingName = editor.Text; e.Handled = true; await SaveIntelNpuModelNameAsync(model); }
    }

    private async Task SaveIntelNpuModelNameAsync(ModelEntry model)
    {
        if (savingModelName) return;
        string name = model.EditingName.Trim();
        if (name == model.Name) { model.EditingNameActive = false; return; }
        if (string.IsNullOrWhiteSpace(name) || System.Linq.Enumerable.Any(name, char.IsControl))
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "模型名称无效";
            ModelsMessage.Message = "请输入非空名称，不能包含控制字符。";
            ModelsMessage.IsOpen = true;
            return;
        }
        savingModelName = true;
        bool saved = false;
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            settings.IntelOvmsModelNames ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (var other in IntelOvmsController.ApplyModelNames(IntelOvmsController.ScanModels(settings.IntelNpuModelsDirectory), settings.IntelOvmsModelNames))
                if (!string.Equals(other.Path, model.Path, StringComparison.OrdinalIgnoreCase) && string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("模型名称与其他 Intel NPU 模型重复。");
            if (Directory.Exists(settings.ModelsDirectory))
            {
                var gpuModels = await modelLibrary.ScanAsync(settings.ModelsDirectory);
                var profiles = await profileService.LoadAsync();
                foreach (var other in gpuModels)
                {
                    var profile = System.Linq.Enumerable.FirstOrDefault(profiles, item => string.Equals(item.ModelPath, other.Path, StringComparison.OrdinalIgnoreCase));
                    if (string.Equals(profile?.Name ?? other.NativeName, name, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("模型名称与 GPU 模型重复。");
                }
            }
            if (System.Linq.Enumerable.Any(serverController.ActiveNativeNames.Keys, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("模型名称与正在运行的 GPU 模型重复。");
            if (!string.IsNullOrWhiteSpace(settings.FastFlowLmExePath) && Directory.Exists(settings.FastFlowLmModelsDirectory) && File.Exists(Path.Combine(Path.GetDirectoryName(settings.FastFlowLmExePath)!, "model_list.json")))
            {
                var mappings = await FastFlowLmModelMappings.LoadAsync(settings);
                if (System.Linq.Enumerable.Any(mappings, item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Tag, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("模型名称与 AMD NPU 模型名称或 tag 重复。");
            }
            var oldKey = System.Linq.Enumerable.FirstOrDefault(settings.IntelOvmsModelNames.Keys, path => string.Equals(path, model.Path, StringComparison.OrdinalIgnoreCase));
            if (oldKey != null) settings.IntelOvmsModelNames.Remove(oldKey);
            if (!string.Equals(name, model.NativeName, StringComparison.Ordinal)) settings.IntelOvmsModelNames[model.Path] = name;
            await settingsService.SaveAsync(settings);
            saved = true;
            await intelNpuController.UpdateModelNamesAsync(settings.IntelOvmsModelNames);
            model.SetName(name);
            model.EditingNameActive = false;
            if (ReferenceEquals(selectedIntelNpuModel, model)) DrawerModelName.Text = name;
            ModelsMessage.Severity = InfoBarSeverity.Success;
            ModelsMessage.Title = "显示名称已保存";
            ModelsMessage.Message = "统一接口立即使用新名称，请同步更新客户端。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = saved ? "名称已保存，运行中的服务未更新" : "无法保存模型名称";
            ModelsMessage.Message = saved ? "请重启服务使新名称生效。" : ex.Message;
        }
        finally { settingsEditGate.Release(); savingModelName = false; ModelsMessage.IsOpen = true; }
    }

    private void CopyIntelNpuModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModelEntry model }) return;
        try { var data = new DataPackage(); data.SetText(model.Name); Clipboard.SetContent(data); }
        catch (Exception) { ModelsMessage.Severity = InfoBarSeverity.Error; ModelsMessage.Title = "复制失败"; ModelsMessage.Message = "请检查剪贴板是否可用，然后重试。"; ModelsMessage.IsOpen = true; }
    }

    private async void EditNpuModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FastFlowLmModel model } button) return;
        if (model.EditingNameActive) { await SaveNpuModelNameAsync(model); return; }
        model.EditingName = model.Name;
        model.EditingNameActive = true;
        if (button.Parent is Grid grid && grid.Children[1] is TextBox editor)
        {
            editor.Text = model.Name;
            editor.Focus(FocusState.Programmatic);
            editor.SelectAll();
        }
    }

    private async void RenameNpuModel_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: FastFlowLmModel model } editor) return;
        if (e.Key == Windows.System.VirtualKey.Escape) { model.EditingNameActive = false; e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Enter) { model.EditingName = editor.Text; e.Handled = true; await SaveNpuModelNameAsync(model); }
    }

    private async Task SaveNpuModelNameAsync(FastFlowLmModel model)
    {
        if (savingModelName) return;
        string name = model.EditingName.Trim();
        if (name == model.Name) { model.EditingNameActive = false; return; }
        if (string.IsNullOrWhiteSpace(name) || System.Linq.Enumerable.Any(name, char.IsControl))
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "模型名称无效";
            ModelsMessage.Message = "请输入非空名称，不能包含控制字符。";
            ModelsMessage.IsOpen = true;
            return;
        }
        savingModelName = true;
        await settingsEditGate.WaitAsync();
        try
        {
            var settings = await settingsService.LoadAsync();
            var models = await npuModelLibrary.ScanAsync(settings.FastFlowLmModelsDirectory);
            settings.FastFlowLmModelNames ??= new();
            foreach (var other in models)
            {
                if (string.Equals(other.Path, model.Path, StringComparison.OrdinalIgnoreCase)) continue;
                string? saved = System.Linq.Enumerable.FirstOrDefault(settings.FastFlowLmModelNames, pair => string.Equals(pair.Key, other.Path, StringComparison.OrdinalIgnoreCase)).Value;
                if (string.Equals(saved ?? other.NativeName, name, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("模型名称与其他 NPU 模型重复。");
            }
            var oldKey = System.Linq.Enumerable.FirstOrDefault(settings.FastFlowLmModelNames.Keys, key => string.Equals(key, model.Path, StringComparison.OrdinalIgnoreCase));
            if (oldKey != null) settings.FastFlowLmModelNames.Remove(oldKey);
            settings.FastFlowLmModelNames[model.Path] = name;
            await settingsService.SaveAsync(settings);
            npuProxy.UpdateModelNames(settings.FastFlowLmModelNames);
            model.SetName(name);
            model.EditingNameActive = false;
            ModelsMessage.Severity = InfoBarSeverity.Success;
            ModelsMessage.Title = "显示名称已保存";
            ModelsMessage.Message = "客户端可通过 NPU 代理使用该名称调用模型。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "无法保存模型名称";
            ModelsMessage.Message = ex.Message;
        }
        finally { settingsEditGate.Release(); savingModelName = false; ModelsMessage.IsOpen = true; }
    }

    private void CopyNpuModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FastFlowLmModel model }) return;
        try { var data = new DataPackage(); data.SetText(model.Name); Clipboard.SetContent(data); }
        catch (Exception)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "复制失败";
            ModelsMessage.Message = "请检查剪贴板是否可用，然后重试。";
            ModelsMessage.IsOpen = true;
        }
    }

    private async void EditModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModelEntry model } button) return;
        if (model.EditingNameActive) { await SaveModelNameAsync(model); return; }
        model.EditingName = model.Name;
        model.EditingNameActive = true;
        if (button.Parent is Grid grid && grid.Children[1] is TextBox editor)
        {
            editor.Text = model.Name;
            editor.Focus(FocusState.Programmatic);
            editor.SelectAll();
        }
    }

    private async void RenameModel_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: ModelEntry model } editor) return;
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            model.EditingNameActive = false;
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Enter)
        {
            model.EditingName = editor.Text;
            e.Handled = true;
            await SaveModelNameAsync(model);
        }
    }

    private async Task SaveModelNameAsync(ModelEntry model)
    {
        if (savingModelName) return;
        var name = model.EditingName.Trim();
        if (name == model.Name) { model.EditingNameActive = false; return; }
        savingModelName = true;
        try
        {
            var settings = await settingsService.LoadAsync();
            var scanned = await modelLibrary.ScanAsync(settings.ModelsDirectory);
            var profiles = await profileService.LoadAsync();
            foreach (var other in scanned)
            {
                if (string.Equals(other.Path, model.Path, StringComparison.OrdinalIgnoreCase)) continue;
                var configured = System.Linq.Enumerable.FirstOrDefault(profiles, p => string.Equals(p.ModelPath, other.Path, StringComparison.OrdinalIgnoreCase));
                if (string.Equals(configured?.Name ?? other.NativeName, name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("模型名称与其他模型重复，请选择不同的名称。");
            }
            var profile = System.Linq.Enumerable.FirstOrDefault(profiles, p => string.Equals(p.ModelPath, model.Path, StringComparison.OrdinalIgnoreCase))
                ?? new ModelProfile { ModelPath = model.Path };
            string oldName = model.Name;
            profile.Name = name;
            await profileService.SaveAsync(profile);
            model.SetName(name);
            model.EditingNameActive = false;
            pendingLogLines.Enqueue((DateTimeOffset.Now, $"模型名称已修改：{oldName} → {name}"));
            ModelsMessage.Severity = InfoBarSeverity.Success;
            ModelsMessage.Title = "模型名称已保存";
            ModelsMessage.Message = $"调用名将从 {oldName} 改为 {name}；重启服务后生效，请同步更新客户端。";
            ModelsMessage.IsOpen = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "无法保存模型名称";
            ModelsMessage.Message = ex.Message;
            ModelsMessage.IsOpen = true;
        }
        finally { savingModelName = false; }
    }

    private void CopyModelName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModelEntry model }) return;
        try
        {
            var data = new DataPackage();
            data.SetText(model.Name);
            Clipboard.SetContent(data);
        }
        catch (Exception)
        {
            ModelsMessage.Severity = InfoBarSeverity.Error;
            ModelsMessage.Title = "复制失败";
            ModelsMessage.Message = "请检查剪贴板是否可用，然后重试。";
            ModelsMessage.IsOpen = true;
        }
    }

    private async void Navigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem { Tag: "exit" } || showingExitDialog) return;
        showingExitDialog = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "退出 MyLlamaCpp？",
                Content = trayAvailable ? "退出程序会停止服务和已加载的模型；最小化到托盘会保持服务运行。" : "托盘不可用。退出程序会停止服务和已加载的模型。",
                PrimaryButtonText = "退出程序",
                SecondaryButtonText = "最小化到托盘",
                IsSecondaryButtonEnabled = trayAvailable,
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary) await ((App)Application.Current).ExitFromWindowAsync();
            else if (result == ContentDialogResult.Secondary && trayAvailable) AppWindow.Hide();
        }
        finally { showingExitDialog = false; }
    }

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item)
            return;

        ModelDrawerOverlay.Visibility = Visibility.Collapsed;
        selectedModel = null;
        selectedNpuModel = null;

        SettingsPanel.Visibility = item.Tag?.ToString() == "settings" ? Visibility.Visible : Visibility.Collapsed;
        ServerControlPanel.Visibility = SettingsPanel.Visibility;
        StartupPanel.Visibility = SettingsPanel.Visibility;
        ModelsPanel.Visibility = item.Tag?.ToString() == "models" ? Visibility.Visible : Visibility.Collapsed;
        LogsPanel.Visibility = item.Tag?.ToString() == "logs" ? Visibility.Visible : Visibility.Collapsed;
        MainContentScroll.Visibility = item.Tag?.ToString() == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PageContentRoot.MaxWidth = item.Tag?.ToString() == "settings" ? 744 : double.PositiveInfinity;
        if (item.Tag?.ToString() == "logs" && followLogs)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                LogsScroll.UpdateLayout();
                scrollingLogs = true;
                LogsScroll.ChangeView(null, LogsScroll.ScrollableHeight, null, true);
                scrollingLogs = false;
            });
        }
        UnavailableMessage.IsOpen = false;
        if (item.Tag?.ToString() == "models") _ = RefreshModelsAsync();

        (PageTitle.Text, PageDescription.Text) = item.Tag?.ToString() switch
        {
            "models" => ("模型配置", "管理本地 GGUF 模型及其运行参数。"),
            "logs" => ("日志", "查看服务运行日志和诊断信息。"),
            _ => ("设置", "配置模型引擎、模型目录及服务运行方式。")
        };
    }
}
