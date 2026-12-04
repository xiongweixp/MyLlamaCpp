using System;
using System.IO;
using System.Windows.Input;
using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;

namespace llamapanel;

public partial class App : Application
{
    private MainWindow? window;
    private TaskbarIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private bool quitting;
    private string trayState = "stopped";

    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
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
        window.Activate();
        if (!trayReady) window.ShowTrayUnavailable();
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
