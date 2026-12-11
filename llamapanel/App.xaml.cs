using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Input;
using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.DataTransfer;

namespace llamapanel;

public partial class App : Application
{
    private MainWindow? window;
    private TaskbarIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private MenuFlyout? trayMenu;
    private bool quitting;
    private string trayState = "stopped";
    private int trayMenuGeneration;
    private readonly System.Collections.Generic.Dictionary<string, (string State, bool IsNpu)> trayModels = new(StringComparer.OrdinalIgnoreCase);
    private bool refreshingTrayModels;
    private bool trayModelsAvailable;

    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        bool startHidden = activation.Kind == ExtendedActivationKind.StartupTask ||
            Array.Exists(Environment.GetCommandLineArgs(), arg => string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase));
        var instance = AppInstance.FindOrRegisterForKey("LlamaManager.Main");
        if (!instance.IsCurrent)
        {
            await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Exit();
            return;
        }
        instance.Activated += (_, _) => window?.DispatcherQueue.TryEnqueue(RestoreWindow);

        bool trayReady = false;
        try
        {
            var menu = new MenuFlyout();
            trayMenu = menu;
            menu.Items.Add(new MenuFlyoutItem { Text = "显示窗口", Command = new RelayCommand(RestoreWindow) });
            menu.Items.Add(new MenuFlyoutItem { Text = "退出", Command = new RelayCommand(() => _ = QuitAsync()) });
            trayIcon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "tray", "stopped.ico"));
            tray = new TaskbarIcon { Icon = trayIcon, ToolTipText = "MyLlamaCPP · 服务已停止", ContextFlyout = menu, LeftClickCommand = new RelayCommand(RestoreWindow) };
            tray.ForceCreate(false);
            trayReady = tray.IsCreated;
            if (!trayReady) { tray.Dispose(); tray = null; trayIcon.Dispose(); trayIcon = null; }
        }
        catch (Exception)
        {
            tray?.Dispose(); tray = null;
            trayIcon?.Dispose(); trayIcon = null;
        }

        window = new MainWindow();
        window.ConfigureTray(trayReady);
        window.ServiceStateChanged += UpdateTray;
        if (trayMenu != null) BuildTrayMenu(trayMenu);
        if (startHidden && trayReady) window.AppWindow.Hide();
        else window.Activate();
        if (!trayReady) window.ShowTrayUnavailable();
    }

    private void BuildTrayMenu(MenuFlyout menu)
    {
        if (window == null) return;
        var currentWindow = window;
        menu.Items.Clear();
        menu.Items.Add(new MenuFlyoutItem { Text = "服务状态：" + currentWindow.TrayServiceStatus, IsEnabled = false });
        menu.Items.Add(new MenuFlyoutItem { Text = "端口：" + currentWindow.TrayPort, IsEnabled = false });
        string modelCount = trayModelsAvailable ? trayModels.Values.Count(s => s.State is "loaded" or "sleeping").ToString() : "--";
        menu.Items.Add(new MenuFlyoutItem { Text = "已加载模型：" + modelCount, IsEnabled = false });
        menu.Items.Add(new MenuFlyoutSeparator());
        var start = new MenuFlyoutItem { Text = "启动服务", IsEnabled = currentWindow.CanStartFromTray,
            Command = new RelayCommand(async () => { await currentWindow.StartFromTrayAsync(); if (currentWindow.CanStartFromTray) RestoreWindow(); }) };
        menu.Items.Add(start);
        var stop = new MenuFlyoutItem { Text = "停止服务", IsEnabled = currentWindow.CanStopFromTray,
            Command = new RelayCommand(async () => await currentWindow.StopFromTrayAsync()) };
        menu.Items.Add(stop);
        var copyUrl = new MenuFlyoutSubItem { Text = "复制 Base URL", IsEnabled = currentWindow.TrayPort != "--" };
        string port = currentWindow.TrayPort;
        copyUrl.Items.Add(new MenuFlyoutItem { Text = "本机（127.0.0.1）",
            Command = new RelayCommand(() => CopyBaseUrl($"http://127.0.0.1:{port}/v1")) });
        string? lanAddress = GetLanAddress();
        copyUrl.Items.Add(new MenuFlyoutItem { Text = lanAddress == null ? "局域网（无可用地址）" : $"局域网（{lanAddress}）",
            IsEnabled = lanAddress != null,
            Command = new RelayCommand(() => CopyBaseUrl($"http://{lanAddress}:{port}/v1")) });
        var load = new MenuFlyoutSubItem { Text = "加载模型", IsEnabled = false };
        var unload = new MenuFlyoutSubItem { Text = "卸载模型", IsEnabled = false };
        menu.Items.Add(load);
        menu.Items.Add(unload);
        menu.Items.Add(copyUrl);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "显示窗口", Command = new RelayCommand(RestoreWindow) });
        menu.Items.Add(new MenuFlyoutItem { Text = "退出", Command = new RelayCommand(() => _ = QuitAsync()) });

        if (!currentWindow.TrayModelsAccessible) return;
        foreach (bool isNpu in new[] { false, true })
        {
            load.Items.Add(new MenuFlyoutItem { Text = isNpu ? "NPU 模型" : "GPU 模型", IsEnabled = false });
            foreach (var (name, model) in trayModels.Where(entry => entry.Value.IsNpu == isNpu))
            {
                bool canLoad = model.State is "unloaded" or "failed" or "error";
                bool isLoaded = model.State is "loaded" or "sleeping";
                bool isLoading = model.State == "loading";
                bool canUnload = isLoaded || isLoading;
                if (isLoading)
                    load.Items.Add(new MenuFlyoutItem { Text = name, IsEnabled = false,
                        Icon = new SymbolIcon(Symbol.Clock) });
                if (canLoad || isLoaded)
                    load.Items.Add(new ToggleMenuFlyoutItem { Text = name, IsChecked = isLoaded, IsEnabled = canLoad && currentWindow.CanControlModelsFromTray,
                        Command = new RelayCommand(async () => await ChangeTrayModelAsync(name, true)) });
                if (canUnload)
                    unload.Items.Add(new MenuFlyoutItem { Text = name, IsEnabled = currentWindow.CanControlModelsFromTray,
                        Command = new RelayCommand(async () => await ChangeTrayModelAsync(name, false)) });
            }
        }
        load.IsEnabled = load.Items.Count > 2;
        unload.IsEnabled = unload.Items.Count > 0;
    }

    private async System.Threading.Tasks.Task ChangeTrayModelAsync(string name, bool load)
    {
        if (window?.CanControlModelsFromTray != true) return;
        if (load && trayModels.TryGetValue(name, out var model))
        {
            trayModels[name] = ("loading", model.IsNpu);
            if (trayMenu != null) BuildTrayMenu(trayMenu);
        }
        await window.ChangeTrayModelAsync(name, load);
        await RefreshTrayModelsAsync();
    }

    private static string? GetLanAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Select(n => n.GetIPProperties())
                .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))?.ToString();
        }
        catch (NetworkInformationException) { return null; }
    }

    private void CopyBaseUrl(string url)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(url);
            Clipboard.SetContent(data);
        }
        catch (Exception)
        {
            RestoreWindow();
            window?.ShowClipboardUnavailable();
        }
    }

    private async System.Threading.Tasks.Task RefreshTrayModelsAsync()
    {
        if (refreshingTrayModels || window == null || !window.CanControlModelsFromTray) return;
        refreshingTrayModels = true;
        int generation = trayMenuGeneration;
        try
        {
            var states = await window.GetTrayModelsAsync();
            if (generation != trayMenuGeneration || !window.CanControlModelsFromTray) return;
            trayModels.Clear();
            foreach (var (name, state) in states) trayModels[name] = state;
            trayModelsAvailable = true;
            if (trayMenu != null) BuildTrayMenu(trayMenu);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            trayModels.Clear();
            trayModelsAvailable = false;
            if (trayMenu != null) BuildTrayMenu(trayMenu);
        }
        finally { refreshingTrayModels = false; }
    }

    private void RestoreWindow()
    {
        if (window == null) return;
        window.AppWindow.Show();
        window.Activate();
    }

    private async System.Threading.Tasks.Task QuitAsync()
    {
        if (quitting || window == null) return;
        quitting = true;
        try
        {
            RestoreWindow();
            var dialog = new ContentDialog
            {
                XamlRoot = window.Content.XamlRoot,
                Title = "退出 MyLlamaCPP？",
                Content = "退出将停止服务和已加载的模型。",
                PrimaryButtonText = "退出",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await FinishExitAsync();
        }
        finally { quitting = false; }
    }

    public async System.Threading.Tasks.Task ExitFromWindowAsync()
    {
        if (quitting || window == null) return;
        quitting = true;
        try { await FinishExitAsync(); }
        finally { quitting = false; }
    }

    private async System.Threading.Tasks.Task FinishExitAsync()
    {
        if (window == null || !await window.PrepareExitAsync()) return;
        tray?.Dispose(); tray = null;
        trayIcon?.Dispose(); trayIcon = null;
        window.AllowClose();
        window.Close();
    }

    private void UpdateTray(string state, string text)
    {
        if (tray == null) return;
        if (window?.TrayModelsAccessible == true) _ = RefreshTrayModelsAsync();
        else { trayMenuGeneration++; trayModels.Clear(); trayModelsAvailable = false; }
        if (trayMenu != null) BuildTrayMenu(trayMenu);
        try
        {
            var iconName = state switch
            {
                "starting" or "stopping" => "stopping",
                "running" => "starting",
                "model-loaded" => "running",
                _ => state
            };
            if (trayState != iconName)
            {
                var icon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "tray", iconName + ".ico"));
                tray.Icon = icon;
                var previous = trayIcon;
                trayIcon = icon;
                trayState = iconName;
                previous?.Dispose();
            }
            tray.ToolTipText = "MyLlamaCPP · " + text;
        }
        catch (Exception) { tray.ToolTipText = "MyLlamaCPP · " + text; }
    }

    private sealed class RelayCommand(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
