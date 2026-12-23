using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MoonlightHub.UI.Views;

/// <summary>系统统一页面：以分段标签聚合「常规设置」「实用工具」「运行日志」。</summary>
public partial class SystemView : UserControl, IRefreshable
{
    private readonly SettingsView _settingsView;
    private readonly ToolsView? _toolsView;
    private readonly LogsView _logsView;

    public SystemView() : this(App.Instance.MainWin) { }

    public SystemView(MainWindow window)
    {
        InitializeComponent();
        _settingsView = new SettingsView(window);
        SettingsHost.Content = _settingsView;

        if (OperatingSystem.IsWindows())
        {
            _toolsView = new ToolsView(window);
            ToolsHost.Content = _toolsView;
        }
        else
        {
            TabTools.IsVisible = false;
        }

        _logsView = new LogsView(window);
        LogsHost.Content = _logsView;
    }

    /// <summary>供概览或快捷跳转直接定位到指定子页（settings / tools / logs）。</summary>
    /// <param name="tab">目标子分页标识。</param>
    public void SelectTab(string tab)
    {
        switch (tab)
        {
            case "tools" when OperatingSystem.IsWindows(): TabTools.IsChecked = true; break;
            case "logs": TabLogs.IsChecked = true; break;
            default: TabSettings.IsChecked = true; break;
        }
    }

    private void Tab_Changed(object? sender, RoutedEventArgs e)
    {
        if (SettingsHost == null || ToolsHost == null || LogsHost == null) return;
        SettingsHost.IsVisible = TabSettings.IsChecked == true;
        ToolsHost.IsVisible = TabTools.IsChecked == true && OperatingSystem.IsWindows();
        LogsHost.IsVisible = TabLogs.IsChecked == true;
        Refresh();
    }

    public void Refresh()
    {
        if (SettingsHost.IsVisible) _settingsView.Refresh();
        else if (ToolsHost.IsVisible) _toolsView?.Refresh();
        else if (LogsHost.IsVisible) _logsView.Refresh();
    }
}
