using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vda5050AgvSimulator.Services.Agv;
using Vda5050AgvSimulator.ViewModels;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Vda5050AgvSimulator;

public partial class MainWindow
{
    private Forms.NotifyIcon? _notifyIcon;

    private bool _isRealExit;
    private bool _exitInProgress;

    private const double StackedWorkspaceWidth = 930;
    private const double SplitterSize = 12;

    private bool _isWorkspaceStacked;

    // 左右列均使用 Star 宽度，允许任一列缩小到 0，并保留拖动比例。
    private GridLength _wideFleetWidth = new GridLength(932, GridUnitType.Star);
    private GridLength _wideDetailsWidth = new GridLength(372, GridUnitType.Star);
    private GridLength _stackedFleetHeight = new GridLength(1, GridUnitType.Star);
    private GridLength _stackedDetailsHeight = new GridLength(1.12, GridUnitType.Star);

    public MainWindow()
    {
        InitializeComponent();

        ConfigStoreService.Instance.EnsureLoaded();

        MapStoreService.Initialize();

        ConfigStoreService.Instance.StartMapConfigWatcher();

        DataContext = new MainViewModel();

        InitTrayIcon();

        Closing += MainWindow_Closing;

        Closed += MainWindow_Closed;
        IsVisibleChanged += (_, _) => UpdateAgvUiVisibility();
        StateChanged += (_, _) => UpdateAgvUiVisibility();
        Loaded += (_, _) => UpdateAgvUiVisibility();
    }

    private void UpdateAgvUiVisibility()
    {
        AgvStoreService.Instance.SetUiRefreshSuspended(!IsVisible || WindowState == WindowState.Minimized);
    }

    // 顶部性能监控卡片通过路由命令调用主窗口原有的打开逻辑。
    public static readonly RoutedUICommand OpenPerformanceCommand =
        new("性能监控", nameof(OpenPerformanceCommand), typeof(MainWindow));

    private void OpenPerformanceCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = !_exitInProgress && !_isRealExit;
        e.Handled = true;
    }

    private void OpenPerformanceCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (!_exitInProgress && !_isRealExit)
            PerformanceButton_Click(sender, e);
        e.Handled = true;
    }

    private Views.AgvPerformanceWindow? _performanceWindow;

    private void PerformanceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_performanceWindow == null)
        {
            _performanceWindow = new Views.AgvPerformanceWindow { Owner = this };
            _performanceWindow.Closed += (_, _) => _performanceWindow = null;
            _performanceWindow.Show();
        }
        else
        {
            _performanceWindow.Activate();
        }
    }

    private void WorkspaceGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || DetailsPanel == null)
        {
            return;
        }

        var stacked = e.NewSize.Width < StackedWorkspaceWidth;
        if (stacked == _isWorkspaceStacked)
        {
            return;
        }

        _isWorkspaceStacked = stacked;
        if (stacked)
        {
            _wideFleetWidth = FleetColumn.Width;
            _wideDetailsWidth = DetailsColumn.Width;
            FleetColumn.MinWidth = 0;
            // 即使宽屏时左侧已收起，窄屏模式也必须占满可用宽度。
            FleetColumn.Width = new GridLength(1, GridUnitType.Star);
            SplitterColumn.Width = new GridLength(0);
            DetailsColumn.MinWidth = 0;
            DetailsColumn.Width = new GridLength(0);

            FleetRow.MinHeight = 104;
            FleetRow.Height = _stackedFleetHeight;
            SplitterRow.Height = new GridLength(SplitterSize);
            DetailsRow.MinHeight = 144;
            DetailsRow.Height = _stackedDetailsHeight;

            Grid.SetColumn(DetailsPanel, 0);
            Grid.SetRow(DetailsPanel, 2);
            ColumnSplitter.Visibility = Visibility.Collapsed;
            RowSplitter.Visibility = Visibility.Visible;
            return;
        }

        _stackedFleetHeight = FleetRow.Height;
        _stackedDetailsHeight = DetailsRow.Height;
        FleetRow.MinHeight = 0;
        FleetRow.Height = new GridLength(1, GridUnitType.Star);
        SplitterRow.Height = new GridLength(0);
        DetailsRow.MinHeight = 0;
        DetailsRow.Height = new GridLength(0);

        FleetColumn.MinWidth = 0;
        FleetColumn.Width = _wideFleetWidth;
        SplitterColumn.Width = new GridLength(SplitterSize);
        DetailsColumn.MinWidth = 0;
        DetailsColumn.Width = _wideDetailsWidth;

        Grid.SetColumn(DetailsPanel, 2);
        Grid.SetRow(DetailsPanel, 0);
        ColumnSplitter.Visibility = Visibility.Visible;
        RowSplitter.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 初始化托盘图标。
    /// </summary>
    private void InitTrayIcon()
    {
        _notifyIcon = new Forms.NotifyIcon();

        _notifyIcon.Text = @"VDA5050 AGV Simulator";

        var exePath = Process.GetCurrentProcess().MainModule?.FileName;

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            _notifyIcon.Icon = Drawing.Icon.ExtractAssociatedIcon(exePath);
        }

        _notifyIcon.Visible = true;

        _notifyIcon.DoubleClick += NotifyIcon_DoubleClick;

        var menu = new Forms.ContextMenuStrip();

        var showMenuItem = new Forms.ToolStripMenuItem("显示主窗口");
        showMenuItem.Click += (_, _) => ShowMainWindow();

        var hideMenuItem = new Forms.ToolStripMenuItem("隐藏到托盘");
        hideMenuItem.Click += (_, _) => HideMainWindowToTray();

        var exitMenuItem = new Forms.ToolStripMenuItem("退出程序");
        exitMenuItem.Click += (_, _) => ExitApplication();

        menu.Items.Add(showMenuItem);
        menu.Items.Add(hideMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitMenuItem);

        _notifyIcon.ContextMenuStrip = menu;
    }

    /// <summary>
    /// 双击托盘图标恢复主窗口。
    /// </summary>
    private void NotifyIcon_DoubleClick(object sender, EventArgs e)
    {
        ShowMainWindow();
    }

    /// <summary>
    /// 隐藏主窗口到托盘。
    /// </summary>
    private void HideMainWindowToTray()
    {
        if (!IsVisible)
        {
            return;
        }

        Hide();

        ShowInTaskbar = false;

        if (_notifyIcon == null) return;
        _notifyIcon.Visible = true;
        _notifyIcon.BalloonTipTitle = @"VDA5050 AGV Simulator";
        _notifyIcon.BalloonTipText = @"程序已隐藏到托盘区，双击图标可恢复。";
        _notifyIcon.ShowBalloonTip(1000);
    }

    /// <summary>
    /// 显示主窗口。
    /// </summary>
    private void ShowMainWindow()
    {
        if (!ShowInTaskbar)
        {
            ShowInTaskbar = true;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();

        Focus();
    }

    /// <summary>
    /// 点击关闭按钮时默认隐藏到托盘，不直接退出。
    /// </summary>
    private void MainWindow_Closing(object sender, CancelEventArgs e)
    {
        if (_isRealExit)
        {
            return;
        }

        e.Cancel = true;

        Dispatcher.BeginInvoke(new Action(HideMainWindowToTray));
    }

    /// <summary>
    /// 从托盘菜单真正退出程序。
    /// </summary>
    private async void ExitApplication()
    {
        if (!Dispatcher.CheckAccess())
        {
            await Dispatcher.BeginInvoke(new Action(ExitApplication));
            return;
        }

        if (_exitInProgress) return;
        _exitInProgress = true;
        try
        {
            var view = Views.MqttConfigView.ActiveInstance;
            if (view != null) await view.ShutdownCommunicationAsync();
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.Write("退出前通讯停止或保存失败：" + ex);
            MessageBox.Show("退出前通讯停止或保存失败：" + ex.Message, "退出提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        _isRealExit = true;

        _notifyIcon?.Visible = false;

        // 增量修复：明确触发 WPF 应用关闭，关闭全部 Application.Windows 窗口。
        // 托盘事件不保证一定在 WPF Dispatcher 线程执行。
        var application = Application.Current;
        if (application != null)
        {
            if (application.Dispatcher.CheckAccess())
            {
                application.Shutdown();
            }
            else
            {
                await application.Dispatcher.BeginInvoke(new Action(application.Shutdown));
            }

            return;
        }

        Close();
    }

    /// <summary>
    /// 窗口关闭后释放托盘图标资源。
    /// </summary>
    private void MainWindow_Closed(object sender, EventArgs e)
    {
        if (_notifyIcon == null) return;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _notifyIcon = null;
    }
}