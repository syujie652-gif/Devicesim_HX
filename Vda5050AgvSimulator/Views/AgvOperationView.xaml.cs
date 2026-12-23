#nullable disable

using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Vda5050AgvSimulator.Helpers;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Services.Agv;

namespace Vda5050AgvSimulator.Views;

public partial class AgvOperationView
{
    private readonly DispatcherTimer _refreshRetryTimer;
    private AgvModel _selectedAgv;
    private volatile bool _listening;
    private int _refreshPending;

    public AgvOperationView()
    {
        InitializeComponent();
        _refreshRetryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _refreshRetryTimer.Tick += (_, _) =>
        {
            _refreshRetryTimer.Stop();
            RequestSelectedAgvRefresh();
        };

        SetOperationEnabled(false);
        Loaded += AgvOperationView_Loaded;
        Unloaded += AgvOperationView_Unloaded;
        IsVisibleChanged += AgvOperationView_IsVisibleChanged;
    }

    private void AgvOperationView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_listening)
        {
            return;
        }

        var store = AgvStoreService.Instance;
        store.SelectedAgvChanged += AgvStoreService_SelectedAgvChanged;
        store.SelectedAgvUpdated += AgvStoreService_AgvStateUpdated;
        store.AgvStateUpdated += AgvStoreService_AgvStateUpdated;
        _listening = true;
        RequestSelectedAgvRefresh();
    }

    private void AgvOperationView_Unloaded(object sender, RoutedEventArgs e)
    {
        _listening = false;
        _refreshRetryTimer.Stop();
        var store = AgvStoreService.Instance;
        store.SelectedAgvChanged -= AgvStoreService_SelectedAgvChanged;
        store.SelectedAgvUpdated -= AgvStoreService_AgvStateUpdated;
        store.AgvStateUpdated -= AgvStoreService_AgvStateUpdated;
        SetSelectedAgv(null);
    }

    private void AgvOperationView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            RequestSelectedAgvRefresh();
        }
        else
        {
            _refreshRetryTimer.Stop();
        }
    }

    private void AgvStoreService_SelectedAgvChanged(object sender, AgvModel agv)
    {
        RequestSelectedAgvRefresh();
    }

    private void AgvStoreService_AgvStateUpdated(object sender, EventArgs e)
    {
        RequestSelectedAgvRefresh();
    }

    private void SetSelectedAgv(AgvModel agv)
    {
        if (ReferenceEquals(_selectedAgv, agv))
        {
            return;
        }

        if (_selectedAgv is INotifyPropertyChanged previousAgv)
        {
            previousAgv.PropertyChanged -= SelectedAgv_PropertyChanged;
        }

        _selectedAgv = agv;
        if (_selectedAgv is INotifyPropertyChanged selectedAgv)
        {
            selectedAgv.PropertyChanged += SelectedAgv_PropertyChanged;
        }

        ResetSummary(agv);
    }

    private void SelectedAgv_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case null:
            case "":
            case nameof(AgvModel.DeviceID):
            case nameof(AgvModel.OnlineStatus):
            case nameof(AgvModel.MqttConnectionReady):
            case nameof(AgvModel.RunStatus):
            case nameof(AgvModel.Angle):
            case nameof(AgvModel.PalletWorldAngle):
            case nameof(AgvModel.PositionID):
            case nameof(AgvModel.Equantity):
            case nameof(AgvModel.LoadStatus):
            case nameof(AgvModel.ControlStatus):
            case nameof(AgvModel.AlarmCode):
            case nameof(AgvModel.StopButtonStatus):
                RequestSelectedAgvRefresh();
                break;
        }
    }

    private void RequestSelectedAgvRefresh()
    {
        if (!_listening || AgvStoreService.Instance.IsUiRefreshSuspended || Dispatcher.HasShutdownStarted ||
            Interlocked.CompareExchange(ref _refreshPending, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            if (_listening && IsVisible)
            {
                SetSelectedAgv(AgvStoreService.Instance.SelectedAgv);
                RefreshSelectedAgvView();
            }
        }));
    }

    private void ResetSummary(AgvModel agv)
    {
        SelectedAgvIdTextBlock.Text = agv == null ? "选择一台 AGV" : $"AGV {agv.DeviceID}";
        SelectedStatusBorder.Visibility = Visibility.Collapsed;
        SelectedPositionTextBlock.Text = "—";
        SelectedElectricTextBlock.Text = "—";
        SelectedBatteryBar.Value = 0;
        SelectedRunStatusTextBlock.Text = "—";
        SelectedLoadStatusTextBlock.Text = "—";
        LiftPositionTextBlock.Text = "—";
        HeadAngleTextBox.Text = "0";
        PalletAngleTextBox.Text = "0";
        PoseControlHintTextBlock.Text = "车头范围 0°～360°；托盘相对车体范围 -90°～90°。运行中的活动订单请先暂停。恢复订单后，车头仍按订单节点目标运行。";
        StartButton.Content = "启动";
        PauseButton.Content = "暂停";
        UpdateSelectionStyle(PauseButton, false);
        SelectedSafetyTextBlock.Text = "—";
        SelectedSafetyTextBlock.Foreground = (Brush)FindResource("OpMuted");
        UpdateSelectionStyle(OnlineButton, false);
        UpdateSelectionStyle(OfflineButton, false);
        UpdateSelectionStyle(ManualModeButton, false);
        UpdateSelectionStyle(AutomaticModeButton, false);
        SetOperationEnabled(agv != null);
    }

    private void RefreshSelectedAgvView()
    {
        var agv = _selectedAgv;
        if (agv == null)
        {
            _refreshRetryTimer.Stop();
            return;
        }

        if (!Monitor.TryEnter(agv.SimulationStateLock))
        {
            _refreshRetryTimer.Start();
            return;
        }

        int deviceId;
        int positionId;
        int runStatus;
        int onlineStatus;
        int controlStatus;
        int stopButtonStatus;
        int alarmCode;
        double battery;
        double bodyAngle;
        double palletRelativeAngle;
        double liftHeight;
        bool isPaused;
        bool hasActiveRoute;
        string loadStatus;
        try
        {
            deviceId = agv.DeviceID;
            positionId = agv.PositionID;
            runStatus = agv.RunStatus;
            onlineStatus = agv.OnlineStatus;
            controlStatus = agv.ControlStatus;
            stopButtonStatus = agv.StopButtonStatus;
            alarmCode = agv.AlarmCode;
            battery = agv.Equantity;
            bodyAngle = agv.Angle;
            palletRelativeAngle = agv.TurntableAngle;
            liftHeight = agv.LiftHeight;
            isPaused = agv.VdaPaused;
            var routeRuntime = agv.RouteRuntime;
            hasActiveRoute = routeRuntime != null && !routeRuntime.IsCompleted;
            loadStatus = agv.LoadStatus;
        }
        finally
        {
            Monitor.Exit(agv.SimulationStateLock);
        }

        _refreshRetryTimer.Stop();
        SelectedAgvIdTextBlock.Text = $"AGV {deviceId}";
        SelectedPositionTextBlock.Text = positionId.ToString();
        SelectedRunStatusTextBlock.Text = isPaused ? "暂停中" : GetRunStatusText(runStatus);
        SelectedLoadStatusTextBlock.Text = loadStatus?.Trim().ToUpperInvariant() switch
        {
            "LOADED" => "带载",
            "UNLOAD" => "空载",
            _ => "未知"
        };

        var hasBattery = !double.IsNaN(battery) && !double.IsInfinity(battery);
        SelectedElectricTextBlock.Text = hasBattery ? $"{battery:0.#}%" : "—";
        SelectedBatteryBar.Value = hasBattery ? Math.Min(100, Math.Max(0, battery)) : 0;

        // 输入框获得焦点时不覆盖用户正在编辑的内容。
        if (!HeadAngleTextBox.IsKeyboardFocusWithin)
        {
            HeadAngleTextBox.Text = bodyAngle.ToString("0.##", CultureInfo.CurrentCulture);
        }

        if (!PalletAngleTextBox.IsKeyboardFocusWithin)
        {
            PalletAngleTextBox.Text = palletRelativeAngle.ToString("0.##", CultureInfo.CurrentCulture);
        }

        var poseControlEnabled = isPaused || (!hasActiveRoute && runStatus != 1);
        ApplyHeadAngleButton.IsEnabled = poseControlEnabled;
        ApplyPalletAngleButton.IsEnabled = poseControlEnabled;
        LiftPositionTextBlock.Text = liftHeight > 0 ? $"高位 · {liftHeight:0.###} m" : "低位 · 0 m";
        LiftUpButton.IsEnabled = LiftDownButton.IsEnabled = poseControlEnabled && stopButtonStatus == 0 && alarmCode == 0;
        UpdateSelectionStyle(LiftUpButton, liftHeight > 0);
        UpdateSelectionStyle(LiftDownButton, liftHeight <= 0);
        PoseControlHintTextBlock.Text = poseControlEnabled
            ? (isPaused
                ? "车辆已暂停，可调整姿态。恢复活动订单后，车头仍可能按订单节点目标继续调整。"
                : "当前没有活动路线，可以调整姿态。")
            : "车辆正在执行订单，请先暂停，再调整车头或托盘角度。";

        StartButton.Content = isPaused ? "恢复运行" : "启动";
        PauseButton.Content = isPaused ? "已暂停" : "暂停";
        PauseButton.IsEnabled = !isPaused;
        UpdateSelectionStyle(PauseButton, isPaused);

        RefreshOnlineStatusView(onlineStatus, agv.MqttConnectionReady);
        UpdateSelectionStyle(OnlineButton, onlineStatus == 1);
        UpdateSelectionStyle(OfflineButton, onlineStatus == 2);
        UpdateSelectionStyle(ManualModeButton, controlStatus == AgvHelper.AgvControlStatus.Manual);
        UpdateSelectionStyle(AutomaticModeButton, controlStatus == AgvHelper.AgvControlStatus.Automatic);

        SelectedSafetyTextBlock.Text = stopButtonStatus != 0 ? "急停已触发"
            : alarmCode != 0 ? $"故障码 {alarmCode}" : "正常";
        SelectedSafetyTextBlock.Foreground = (Brush)FindResource(
            stopButtonStatus != 0 || alarmCode != 0 ? "OpDanger" : "OpMuted");
    }

    private void RefreshOnlineStatusView(int onlineStatus, bool mqttConnected)
    {
        switch (onlineStatus)
        {
            case 1:
                if (mqttConnected) SetSelectedStatusView("已连接", "OpOnlineText", "OpOnlineFill");
                else SetSelectedStatusView("待连接", "OpMuted", "OpNeutralFill");
                return;
            case 2:
                SetSelectedStatusView("离线", "OpOfflineText", "OpOfflineFill");
                return;
            default:
                SetSelectedStatusView("未知", "OpMuted", "OpNeutralFill");
                return;
        }
    }

    private void SetSelectedStatusView(string text, string foregroundResource, string backgroundResource)
    {
        if (SelectedStatusTextBlock.Text != text)
        {
            SelectedStatusTextBlock.Text = text;
            SelectedStatusTextBlock.Foreground = (Brush)FindResource(foregroundResource);
            SelectedStatusBorder.Background = (Brush)FindResource(backgroundResource);
        }

        SelectedStatusBorder.Visibility = Visibility.Visible;
    }

    private void UpdateSelectionStyle(Button button, bool selected)
    {
        button.Style = (Style)FindResource(selected ? "ButtonSelected" : "ButtonStandard");
    }

    private void SetOperationEnabled(bool enabled)
    {
        OnlineButton.IsEnabled = enabled;
        OfflineButton.IsEnabled = enabled;
        ManualModeButton.IsEnabled = enabled;
        AutomaticModeButton.IsEnabled = enabled;
        StartButton.IsEnabled = enabled;
        PauseButton.IsEnabled = enabled;
        HeadAngleTextBox.IsEnabled = enabled;
        PalletAngleTextBox.IsEnabled = enabled;
        ApplyHeadAngleButton.IsEnabled = enabled;
        ApplyPalletAngleButton.IsEnabled = enabled;
        StopOrderButton.IsEnabled = enabled;
        LiftUpButton.IsEnabled = enabled;
        LiftDownButton.IsEnabled = enabled;
        ResetButton.IsEnabled = enabled;
        EmergencyStopButton.IsEnabled = enabled;
        ReleaseEmergencyStopButton.IsEnabled = enabled;
    }

    private void OnlineButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv => agv.OnlineStatus = 1);
    }

    private void OfflineButton_Click(object sender, RoutedEventArgs e)
    {
        if (CheckSelectedAgv())
        {
            AgvStoreService.Instance.SetAgvOffLine(_selectedAgv);
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSelectedAgv())
        {
            return;
        }

        var agv = _selectedAgv;
        bool manual;
        lock (agv.SimulationStateLock)
        {
            manual = agv.ControlStatus == AgvHelper.AgvControlStatus.Manual;
            if (!manual)
            {
                agv.VdaPaused = false;
                agv.RunStatus = MqttConfigView.ActiveInstance?.AgvControlService.HasManualResumeWork(agv) == true ? 1 : 0;
            }
        }

        if (manual)
        {
            MessageBox.Show("当前AGV处于手动模式，请先切换到自动模式。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        NotifyAgvChanged();
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv =>
        {
            // 暂停只冻结当前仿真，不清除订单和路线；续单也不会自动解除该标志。
            agv.VdaPaused = true;
            agv.RunStatus = 0;
        });
    }

    private void StopOrderButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSelectedAgv()) return;
        var agv = _selectedAgv;
        var service = MqttConfigView.ActiveInstance?.AgvControlService;
        if (service == null)
        {
            MessageBox.Show("AGV控制服务尚未就绪。", "提示");
            return;
        }
        if (MessageBox.Show($"确定停止 AGV {agv.DeviceID} 当前订单？剩余路线和未完成动作将取消。",
                "停止订单", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        if (!service.TryStopManualOrder(agv, out var reason))
        {
            MessageBox.Show(reason, "停止订单");
            return;
        }
        NotifyAgvChanged();
    }

    private void LiftUpButton_Click(object sender, RoutedEventArgs e) => ApplyManualLift(true);

    private void LiftDownButton_Click(object sender, RoutedEventArgs e) => ApplyManualLift(false);

    private void ApplyManualLift(bool raised)
    {
        if (!CheckSelectedAgv()) return;
        var service = MqttConfigView.ActiveInstance?.AgvControlService;
        if (service == null)
        {
            MessageBox.Show("AGV控制服务尚未就绪。", "提示");
            return;
        }
        if (!service.TrySetManualLift(_selectedAgv, raised, out var reason))
        {
            MessageBox.Show(reason, "举升控制");
            return;
        }
        NotifyAgvChanged();
    }

    private void ApplyHeadAngleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSelectedAgv())
        {
            return;
        }

        if (!TryParseAngle(HeadAngleTextBox.Text, out var angle) || angle < 0 || angle > 360)
        {
            MessageBox.Show("车头角度必须是 0°～360° 之间的有效数字。", "角度输入错误",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            HeadAngleTextBox.Focus();
            HeadAngleTextBox.SelectAll();
            return;
        }

        var agv = _selectedAgv;
        var blocked = false;
        lock (agv.SimulationStateLock)
        {
            if (!CanAdjustPose(agv))
            {
                blocked = true;
            }
            else
            {
                // 车头角度调整时保持托盘相对车体角度不变。
                var palletRelativeAngle = agv.TurntableAngle;
                agv.SetBodyAngleDegree(angle);
                agv.SetPalletWorldAngleDegree(agv.Angle + palletRelativeAngle);
            }
        }

        if (blocked)
        {
            MessageBox.Show("当前车辆正在执行活动订单，请先暂停车辆，再调整车头角度。",
                "暂不可调整", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        NotifyAgvChanged();
    }

    private void ApplyPalletAngleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSelectedAgv())
        {
            return;
        }

        if (!TryParseAngle(PalletAngleTextBox.Text, out var relativeAngle) ||
            relativeAngle < -90 || relativeAngle > 90)
        {
            MessageBox.Show("托盘相对车体角度必须是 -90°～90° 之间的有效数字。",
                "角度输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            PalletAngleTextBox.Focus();
            PalletAngleTextBox.SelectAll();
            return;
        }

        var agv = _selectedAgv;
        var blocked = false;
        lock (agv.SimulationStateLock)
        {
            if (!CanAdjustPose(agv))
            {
                blocked = true;
            }
            else
            {
                // 模型保存托盘地图绝对角度；界面输入的是相对车体角度。
                agv.SetPalletWorldAngleDegree(agv.Angle + relativeAngle);
            }
        }

        if (blocked)
        {
            MessageBox.Show("当前车辆正在执行活动订单，请先暂停车辆，再调整托盘角度。",
                "暂不可调整", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        NotifyAgvChanged();
    }

    private static bool CanAdjustPose(AgvModel agv)
    {
        var runtime = agv.RouteRuntime;
        var hasActiveRoute = runtime != null && !runtime.IsCompleted;

        // 活动订单未暂停时，仿真线程会继续按订单节点更新姿态。
        return agv.VdaPaused || (!hasActiveRoute && agv.RunStatus != 1);
    }

    private static bool TryParseAngle(string text, out double angle)
    {
        const NumberStyles styles = NumberStyles.Float;

        if (!double.TryParse(text?.Trim(), styles, CultureInfo.CurrentCulture, out angle) &&
            !double.TryParse(text?.Trim(), styles, CultureInfo.InvariantCulture, out angle))
        {
            return false;
        }

        return !double.IsNaN(angle) && !double.IsInfinity(angle);
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv =>
        {
            agv.AlarmCode = 0;
            agv.StopButtonStatus = 0;
            agv.RunStatus = 0;
        });
    }

    private void ManualModeButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv =>
        {
            agv.ControlStatus = AgvHelper.AgvControlStatus.Manual;
            agv.VdaPaused = true;
            agv.RunStatus = 0;
        });
    }

    private void AutomaticModeButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv =>
        {
            agv.ControlStatus = AgvHelper.AgvControlStatus.Automatic;
            agv.VdaPaused = false;
        });
    }

    private void EmergencyStopButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv =>
        {
            agv.StopButtonStatus = 1;
            agv.AlarmCode = 1;
            agv.RunStatus = 0;
            agv.VdaPaused = true;
        });
    }

    private void ReleaseEmergencyStopButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyCommand(agv =>
        {
            agv.StopButtonStatus = 0;
            agv.AlarmCode = 0;
        });
    }

    private void ApplyCommand(Action<AgvModel> command)
    {
        if (!CheckSelectedAgv())
        {
            return;
        }

        var agv = _selectedAgv;
        lock (agv.SimulationStateLock)
        {
            command(agv);
        }

        NotifyAgvChanged();
    }

    private bool CheckSelectedAgv()
    {
        SetSelectedAgv(AgvStoreService.Instance.SelectedAgv);
        if (_selectedAgv != null)
        {
            return true;
        }

        MessageBox.Show("请先在车辆列表中选择一台 AGV。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private static void NotifyAgvChanged()
    {
        var store = AgvStoreService.Instance;
        store.NotifySelectedAgvUpdated();
        store.NotifyAgvStateUpdated();
    }

    private static string GetRunStatusText(int runStatus)
    {
        return runStatus switch
        {
            0 => "停止",
            1 => "运行中",
            2 => "到点停止",
            _ => "未知"
        };
    }
}
