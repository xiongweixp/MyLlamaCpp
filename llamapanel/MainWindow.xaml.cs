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
    private readonly ServerController serverController = new(GetServerDataDirectory());
    private bool settingsLoaded;
    private bool scanningModels;
    private int versionProbeGeneration;
    private bool trayAvailable;
    private bool allowClose;
    private bool closeToTray = true;
    private bool updatingAutostartSwitch;
    private bool updatingCloseToTraySwitch;
    private readonly AutostartService autostartService = new();
    private readonly System.Threading.SemaphoreSlim settingsEditGate = new(1, 1);
    public event Action<string, string>? ServiceStateChanged;
    private bool pollingModelStates;
    private bool monitoringService;
    private int healthFailures;
    private int activePort;
    private int activeModelLimit;
    private int serviceStateVersion;
    private string serviceState = "stopped";
    private readonly DispatcherTimer serviceMonitorTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool modelActionPending;
    private readonly DispatcherTimer modelStateTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private ModelEntry? selectedModel;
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
        Closed += (_, _) => serverController.Dispose();
        serverController.LogLine += line =>
        {
            pendingLogLines.Enqueue((DateTimeOffset.Now, line));
            while (pendingLogLines.Count > 5000) pendingLogLines.TryDequeue(out _);
        };
        logTimer.Tick += (_, _) => FlushLogLines();
        logTimer.Start();
        modelStateTimer.Tick += async (_, _) => await RefreshModelStatesAsync();
        modelStateTimer.Start();
        serviceMonitorTimer.Tick += async (_, _) => await MonitorServiceAsync();
        serviceMonitorTimer.Start();
        serverController.UnexpectedExit += () => DispatcherQueue.TryEnqueue(() =>
        {
            SetServiceState("failed", "服务异常退出");
            StartServerButton.IsEnabled = true;
            StopServerButton.IsEnabled = false;
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "服务异常退出";
            ServerMessage.Message = "请检查端口、模型目录和服务程序后重试。";
            ServerMessage.IsOpen = true;
        });
        LoadSettings();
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
        try
        {
            SetServiceState("stopping", "服务停止中");
            await serverController.StopAsync();
            SetServiceState("stopped", "服务已停止");
            return true;
        }
        catch (Exception)
        {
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
        ServerStatus.Text = text;
        ServiceStateChanged?.Invoke(trayIconState ?? state, text);
    }

    private async Task MonitorServiceAsync()
    {
        if (monitoringService || serviceState is not ("running" or "unresponsive") || !serverController.IsRunning) return;
        monitoringService = true;
        int version = serviceStateVersion;
        try
        {
            try
            {
                await serverController.CheckHealthAsync();
                if (version != serviceStateVersion) return;
                healthFailures = 0;
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                if (version != serviceStateVersion || !serverController.IsRunning) return;
                if (++healthFailures >= 3) SetServiceState("unresponsive", "服务无响应 · 建议检查服务");
                return;
            }

            try
            {
                var states = await serverController.GetModelStatesAsync();
                if (version != serviceStateVersion) return;
                int loaded = System.Linq.Enumerable.Count(states.Values, s => s is "loaded" or "sleeping");
                int loading = System.Linq.Enumerable.Count(states.Values, s => s == "loading");
                string loadingText = loading > 0 ? $" · {loading} 个加载中" : "";
                string iconState = loading > 0 ? "model-loading" : loaded > 0 ? "model-loaded" : "running";
                SetServiceState("running", $"运行中 {activePort} 端口 · {loaded}/{activeModelLimit} 已加载{loadingText}", iconState);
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

    private async void StartServer_Click(object sender, RoutedEventArgs e)
    {
        StartServerButton.IsEnabled = false;
        StopServerButton.IsEnabled = false;
        SetServiceState("starting", "服务启动中");
        ServerMessage.IsOpen = false;
        try
        {
            var settings = await settingsService.LoadAsync();
            await serverController.StartAsync(settings);
            activePort = settings.Port;
            activeModelLimit = settings.MaxLoadedModels;
            healthFailures = 0;
            SetServiceState("running", $"服务运行中 · 0.0.0.0:{settings.Port}");
            StopServerButton.IsEnabled = true;
            _ = MonitorServiceAsync();
        }
        catch (Exception ex)
        {
            SetServiceState("failed", "服务启动失败");
            ServerMessage.Severity = InfoBarSeverity.Error;
            ServerMessage.Title = "服务启动失败";
            ServerMessage.Message = ex is OperationCanceledException ? "启动超时，请检查服务程序和端口后重试。" : ex.Message;
            ServerMessage.IsOpen = true;
            StartServerButton.IsEnabled = true;
        }
    }

    private async void StopServer_Click(object sender, RoutedEventArgs e)
    {
        StartServerButton.IsEnabled = false;
        StopServerButton.IsEnabled = false;
        SetServiceState("stopping", "服务停止中");
        try { await serverController.StopAsync(); SetServiceState("stopped", "服务已停止"); }
        catch (Exception) { SetServiceState("failed", "服务停止失败"); }
        finally { StartServerButton.IsEnabled = true; }
    }

    private async void LoadSettings()
    {
        SaveButton.IsEnabled = false;
        try
        {
            var settings = await settingsService.LoadAsync();
            ServerPath.Text = settings.ServerExePath;
            _ = RefreshServerVersionAsync();
            ModelsPath.Text = settings.ModelsDirectory;
            Port.Value = settings.Port;
            MaxModels.Value = settings.MaxLoadedModels;
            IdleUnload.Value = settings.IdleUnloadSeconds;
            ContextSize.Value = settings.ContextSize;
            GpuLayers.Value = settings.GpuLayers ?? -1;
            closeToTray = settings.MinimizeToTray;
            updatingCloseToTraySwitch = true;
            CloseToTraySwitch.IsOn = closeToTray;
            updatingCloseToTraySwitch = false;
            settingsLoaded = true;
            SaveButton.IsEnabled = true;
            CloseToTraySwitch.IsEnabled = trayAvailable;
        }
        catch (Exception)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "无法读取设置", "请检查本地应用数据目录的访问权限和配置版本。为保护现有配置，保存已禁用。 ");
        }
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
            double.IsNaN(ContextSize.Value) || ContextSize.Value < 0 || ContextSize.Value > 1048576 || ContextSize.Value != Math.Truncate(ContextSize.Value) ||
            double.IsNaN(GpuLayers.Value) || GpuLayers.Value < -1 || GpuLayers.Value > 999 || GpuLayers.Value != Math.Truncate(GpuLayers.Value))
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "数值无效", "请检查端口、模型数量、空闲时间、上下文和 GPU 层数的范围，所有值须为整数。");
            return;
        }
        SaveButton.IsEnabled = false;
        await settingsEditGate.WaitAsync();
        try
        {
            await settingsService.SaveAsync(new AppSettings { ServerExePath = server, ModelsDirectory = models, Port = (int)Port.Value, MaxLoadedModels = (int)MaxModels.Value, IdleUnloadSeconds = (int)IdleUnload.Value, ContextSize = (int)ContextSize.Value, GpuLayers = GpuLayers.Value < 0 ? null : (int)GpuLayers.Value, MinimizeToTray = closeToTray });
            ShowSettingsMessage(InfoBarSeverity.Success, "设置已保存", serverController.IsRunning ? "服务设置将在重新启动服务后生效。" : "");
        }
        catch (Exception)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "保存失败", "请检查本地应用数据目录的访问权限和磁盘空间后重试。");
        }
        finally { settingsEditGate.Release(); SaveButton.IsEnabled = true; }
    }

    private void TestPort_Click(object sender, RoutedEventArgs e)
    {
        if (double.IsNaN(Port.Value) || Port.Value < 1 || Port.Value > 65535 || Port.Value != Math.Truncate(Port.Value))
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "端口无效", "请输入 1–65535 之间的整数。");
            return;
        }

        var listener = new TcpListener(IPAddress.Any, (int)Port.Value);
        try
        {
            listener.ExclusiveAddressUse = true;
            listener.Start();
            ShowSettingsMessage(InfoBarSeverity.Success, "端口当前可用", "启动服务时仍会再次检查端口。");
        }
        catch (SocketException)
        {
            ShowSettingsMessage(InfoBarSeverity.Error, "端口不可用", "请关闭占用该端口的程序，或选择其他端口后重试。");
        }
        finally { listener.Stop(); }
    }

    private void ShowSettingsMessage(InfoBarSeverity severity, string title, string message)
    {
        SettingsMessage.Severity = severity;
        SettingsMessage.Title = title;
        SettingsMessage.Message = message;
        SettingsMessage.IsOpen = true;
    }

    private async void RefreshModels_Click(object sender, RoutedEventArgs e) => await RefreshModelsAsync();

    private async void OpenModelConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await profileService.EnsureFileAsync();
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

    private async Task RefreshModelsAsync()
    {
        if (scanningModels) return;
        scanningModels = true;
        RefreshModelsButton.IsEnabled = false;
        ModelsMessage.IsOpen = false;
        try
        {
            var settings = await settingsService.LoadAsync();
            if (string.IsNullOrWhiteSpace(settings.ModelsDirectory) || !Directory.Exists(settings.ModelsDirectory))
            {
                ModelsMessage.Severity = InfoBarSeverity.Warning;
                ModelsMessage.Title = "尚未设置模型目录";
                ModelsMessage.Message = "请先在设置中选择模型目录并保存。";
                ModelsMessage.IsOpen = true;
                return;
            }
            var models = await modelLibrary.ScanAsync(settings.ModelsDirectory);
            ModelsList.ItemsSource = models;
            ModelsMessage.Severity = InfoBarSeverity.Informational;
            ModelsMessage.Title = $"发现 {models.Count} 个模型";
            ModelsMessage.Message = "模型状态由服务提供；配置可在右侧面板中调整。";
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
        finally { scanningModels = false; RefreshModelsButton.IsEnabled = true; }
    }

    private async void ConfigureModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModelEntry model })
        {
            selectedModel = model;
            DrawerModelName.Text = model.Name;
            DrawerModelPath.Text = model.Path;
            ModelPropertiesText.Text = "模型加载后可读取服务报告的参数。";
            UpdateDrawerState(model);
            ModelConfigMessage.IsOpen = false;
            ModelContext.Value = 0;
            ModelGpuLayers.Value = -1;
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
                ModelGpuLayers.Value = profile?.GpuLayers ?? -1;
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
                foreach (var model in models) { model.IsUnloading = false; model.RuntimeState = "服务未运行"; }
            }
            else
            {
                var states = await serverController.GetModelStatesAsync();
                foreach (var model in models)
                {
                    model.RuntimeState = states.TryGetValue(model.Name, out var state) ? state switch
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
            var result = await serverController.GetModelPropertiesAsync(model.Name);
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
            ModelPropertiesText.Text = $"{DateTime.Now:HH:mm:ss} 读取：服务报告 n_ctx {context}，槽位数 {slots}。{comparison} GPU 层数未由此接口报告，暂无法验证。";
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
            await serverController.SetModelLoadedAsync(model.Name, load);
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
    }

    private void ModelDrawerBackdrop_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        ModelDrawerOverlay.Visibility = Visibility.Collapsed;
        selectedModel = null;
    }

    private async void SaveModelConfig_Click(object sender, RoutedEventArgs e)
    {
        var model = selectedModel;
        if (model == null) return;
        if (double.IsNaN(ModelContext.Value) || ModelContext.Value < 0 || ModelContext.Value > 1048576 || ModelContext.Value != Math.Truncate(ModelContext.Value) ||
            double.IsNaN(ModelGpuLayers.Value) || ModelGpuLayers.Value < -1 || ModelGpuLayers.Value > 999 || ModelGpuLayers.Value != Math.Truncate(ModelGpuLayers.Value))
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "参数无效", "上下文长度和 GPU 层数必须是有效范围内的整数。");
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
            await profileService.SaveAsync(new ModelProfile { Name = model.Name, ModelPath = model.Path,
                ContextSize = ModelContext.Value == 0 ? null : (int)ModelContext.Value,
                GpuLayers = ModelGpuLayers.Value == -1 ? null : (int)ModelGpuLayers.Value,
                DsparkDraftModelPath = EnableDspark.IsOn ? draftPath : null });
            ShowModelConfigMessage(InfoBarSeverity.Success, "配置已保存", "将在下次启动服务时使用。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            ShowModelConfigMessage(InfoBarSeverity.Error, "保存失败", "请检查配置文件和目录访问权限。");
        }
        finally { SaveModelButton.IsEnabled = true; }
    }

    private void ShowModelConfigMessage(InfoBarSeverity severity, string title, string message)
    {
        ModelConfigMessage.Severity = severity;
        ModelConfigMessage.Title = title;
        ModelConfigMessage.Message = message;
        ModelConfigMessage.IsOpen = true;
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

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item)
            return;

        ModelDrawerOverlay.Visibility = Visibility.Collapsed;
        selectedModel = null;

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
            _ => ("设置", "配置 llama-server、模型目录及服务运行方式。")
        };
    }
}
