using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Vda5050AgvSimulator.Models.ButtonBox;
using Vda5050AgvSimulator.Services.ButtonBox;

namespace Vda5050AgvSimulator.Views
{
    public partial class ButtonBoxConfigWindow : Window
    {
        private readonly ButtonBoxStoreService _store = ButtonBoxStoreService.Instance;
        private readonly ObservableCollection<DeviceRow> _rows = [];
        private readonly Dictionary<Button, KeyRow> _held = new Dictionary<Button, KeyRow>();
        private readonly DispatcherTimer _timer;
        private ICollectionView _view;
        private DeviceRow? _selected;
        private bool _busy, _ready, _closed, _updatingSelection;
        private long _logVersion = -1;
        private bool _detailOpen;
        private int _detailTransition;
        private IInputElement? _previousFocus;
        private Window? _floatingDetails;
        private int _modalDialogDepth;
        private bool _filterRefreshPending;

        private static Brush ColorBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private static readonly Brush Gray = ColorBrush("#9CA3AF");
        private static readonly Brush Green = ColorBrush("#16A05D");
        private static readonly Brush Amber = ColorBrush("#C58B17");
        private static readonly Brush Red = ColorBrush("#D94848");

        private static readonly Brush[] LampColors =
        [
            ColorBrush("#656A70"), ColorBrush("#EF4444"), ColorBrush("#20BF63"), ColorBrush("#E9B400"),
            ColorBrush("#2563EB"), ColorBrush("#C94FD5"), ColorBrush("#13B5CB"), Brushes.White
        ];

        public ButtonBoxConfigWindow()
        {
            InitializeComponent();
            KeyCountBox.ItemsSource = Enumerable.Range(1, 6).ToArray();
            _view = CollectionViewSource.GetDefaultView(_rows);
            _view.Filter = FilterRow;
            DeviceCards.ItemsSource = _view;
            FooterText.Text = string.IsNullOrEmpty(_store.LoadError) ? "配置文件：" + _store.ConfigPath : _store.LoadError;
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
            _timer.Tick += (_, __) =>
            {
                if (WindowState == WindowState.Minimized || _modalDialogDepth != 0 || StatusFilter.IsDropDownOpen ||
                    KeyCountBox.IsDropDownOpen) return;
                RefreshRuntime();
            };
            StatusFilter.DropDownClosed += (_, __) =>
            {
                if (!_ready || _closed) return;
                // 等原生 Popup 完成关闭及 SelectedIndex 提交后再刷新列表，避免干扰下拉选中过程。
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (!_ready || _closed) return;
                    if (_filterRefreshPending)
                    {
                        _filterRefreshPending = false;
                        RefreshFilter();
                    }

                    RefreshRuntime();
                }));
            };
            _ready = true;
            ReloadRows(null);
            Loaded += (_, __) =>
            {
                if (!_closed)
                {
                    _timer.Start();
                    RefreshRuntime();
                }
            };
            Deactivated += (_, __) => ReleaseHeld();
            Closed += (_, __) =>
            {
                _closed = true;
                _timer.Stop();
                ReleaseHeld();
            };
        }

        private bool FilterRow(object value)
        {
            var row = value as DeviceRow;
            if (row == null) return false;
            var text = (SearchBox?.Text ?? "").Trim();
            if (text.Length != 0 &&
                (row.Name + " " + row.Endpoint + " " + row.Service.Config.EffectiveSerialNumber).IndexOf(text,
                    StringComparison.OrdinalIgnoreCase) < 0) return false;
            switch (StatusFilter?.SelectedIndex ?? 0)
            {
                case 1: return row.Connected;
                case 2: return row.Running && !row.Connected;
                case 3: return !row.Running;
                default: return true;
            }
        }

        private void Search_Changed(object sender, TextChangedEventArgs e)
        {
            if (_ready) RefreshFilter();
        }

        private void Filter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready) return;
            if (StatusFilter.IsDropDownOpen)
            {
                _filterRefreshPending = true;
                return;
            }

            _filterRefreshPending = false;
            RefreshFilter();
        }

        private void RefreshFilter()
        {
            _view.Refresh();
            EmptyState.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            UpdateSelectionSummary();
        }

        private void ReloadRows(ButtonBoxDeviceService? preferred)
        {
            ReleaseHeld();
            var checkedIds = new HashSet<string>(_rows.Where(r => r.IsSelected).Select(r => r.Service.Config.Id));
            var detailId = preferred?.Config.Id ?? _selected?.Service.Config.Id;
            foreach (var r in _rows) r.PropertyChanged -= RowChanged;
            _rows.Clear();
            foreach (var service in _store.GetSnapshotList())
            {
                var row = new DeviceRow(service) { IsSelected = checkedIds.Contains(service.Config.Id) };
                row.Update(service.Snapshot(), _busy);
                row.PropertyChanged += RowChanged;
                _rows.Add(row);
            }

            _selected = _rows.FirstOrDefault(r => r.Service.Config.Id == detailId);
            if (_selected == null && _detailOpen) CloseDetails(false);
            LoadSelection();
            RefreshFilter();
            RefreshRuntime();
        }

        private void RowChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DeviceRow.IsSelected) && !_updatingSelection) UpdateSelectionSummary();
        }

        private void UpdateSelectionSummary()
        {
            if (!_ready) return;
            var count = _rows.Count(r => r.IsSelected);
            var visible = _view.Cast<DeviceRow>().ToArray();
            var hidden = count - visible.Count(r => r.IsSelected);
            SelectionText.Text = "已选 " + count + " 台" + (hidden > 0 ? "（隐藏 " + hidden + " 台）" : "");
            SelectAllBox.IsChecked = visible.Length > 0 && visible.All(r => r.IsSelected);
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            var selected = SelectAllBox.IsChecked == true;
            _updatingSelection = true;
            try
            {
                foreach (DeviceRow row in _view) row.IsSelected = selected;
            }
            finally
            {
                _updatingSelection = false;
                UpdateSelectionSummary();
            }
        }

        private ButtonBoxDeviceService[] SelectedDevices() =>
            [.. _rows.Where(r => r.IsSelected).Select(r => r.Service)];

        private static DoubleAnimation Motion(double from, double to, int milliseconds)
        {
            return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            };
        }

        private void OpenDetails(DeviceRow? row, int tab)
        {
            if (row == null || _closed) return;
            if (!ReferenceEquals(_selected, row))
            {
                _selected = row;
                LoadSelection();
            }

            DetailTabs.SelectedIndex = tab;
            if (_floatingDetails != null)
            {
                _floatingDetails.Title = row.Name + " · 按钮盒详情";
                if (_floatingDetails.WindowState == WindowState.Minimized)
                    _floatingDetails.WindowState = WindowState.Normal;
                _floatingDetails.Activate();
                RefreshRuntime();
                return;
            }

            // 报文入口采用非模态、可移动窗口：可以一边按键一边观察报文。
            if (!_detailOpen && tab == 1)
            {
                OpenFloatingDetails(row);
                RefreshRuntime();
                return;
            }

            if (!_detailOpen)
            {
                _detailOpen = true;
                ++_detailTransition;
                _previousFocus = Keyboard.FocusedElement;
                ReleaseHeld();
                MainContent.IsEnabled = false;
                DetailOverlay.IsHitTestVisible = true;
                DetailOverlay.Visibility = Visibility.Visible;
                DetailOffset.BeginAnimation(TranslateTransform.YProperty, null);
                DetailOffset.Y = 0;
                // 遮罩直接显示，只移动弹窗本身，不对整窗做透明度合成。
                if (SystemParameters.ClientAreaAnimation)
                {
                    var slide = Motion(6, 0, 120);
                    slide.FillBehavior = FillBehavior.Stop;
                    DetailOffset.BeginAnimation(TranslateTransform.YProperty, slide);
                }

                DetailCloseButton.Focus();
            }

            RefreshRuntime();
        }

        private void OpenFloatingDetails(DeviceRow row)
        {
            ReleaseHeld();
            _detailOpen = true;
            ++_detailTransition;
            // 复用同一套详情控件、绑定与日志刷新，不新增设备状态副本。
            DetailOverlay.Children.Remove(DetailsPanel);
            DetailsPanel.Width = double.NaN;
            DetailsPanel.MaxHeight = double.PositiveInfinity;
            DetailsPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            DetailsPanel.Margin = new Thickness(12);
            var window = new Window
            {
                Owner = this, Title = row.Name + " · 按钮盒详情",
                Width = 760, Height = 740, MinWidth = 660, MinHeight = 460,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, Background = ColorBrush("#F3F5F8"),
                FontFamily = FontFamily, FontSize = FontSize, Foreground = Foreground,
                UseLayoutRounding = true, Content = DetailsPanel
            };
            window.Resources.MergedDictionaries.Add(Resources);
            _floatingDetails = window;
            window.PreviewKeyDown += Window_PreviewKeyDown;
            window.Closed += (_, __) =>
            {
                window.Content = null;
                window.Resources.MergedDictionaries.Remove(Resources);
                DetailOffset.BeginAnimation(TranslateTransform.YProperty, null);
                DetailOffset.Y = 0;
                DetailsPanel.Width = 700;
                DetailsPanel.MaxHeight = 760;
                DetailsPanel.HorizontalAlignment = HorizontalAlignment.Center;
                DetailsPanel.Margin = new Thickness(18);
                DetailOverlay.Children.Add(DetailsPanel);
                _floatingDetails = null;
                _detailOpen = false;
                _selected = null;
                ++_detailTransition;
            };
            window.Show();
        }

        private void OpenConfig_Click(object sender, RoutedEventArgs e) =>
            OpenDetails(((Button)sender).DataContext as DeviceRow, 0);

        private void OpenLog_Click(object sender, RoutedEventArgs e) =>
            OpenDetails(((Button)sender).DataContext as DeviceRow, 1);

        private void CloseDetails_Click(object sender, RoutedEventArgs e) => CloseDetails(true);

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || !_detailOpen) return;
            if (_floatingDetails != null && !ReferenceEquals(sender, _floatingDetails)) return;
            if (KeyCountBox.IsDropDownOpen || StatusFilter.IsDropDownOpen) return;
            e.Handled = true;
            CloseDetails(true);
        }

        private void CloseDetails(bool animate)
        {
            if (!_detailOpen) return;
            if (_floatingDetails != null)
            {
                _floatingDetails.Close();
                return;
            }

            _detailOpen = false;
            _selected = null;
            var transition = ++_detailTransition;
            KeyCountBox.IsDropDownOpen = false;
            // 关闭期间仍拦截鼠标，避免穿透遮罩误点设备。
            DetailOverlay.IsHitTestVisible = true;
            var finish = () =>
            {
                if (_closed || transition != _detailTransition) return;
                DetailOverlay.Visibility = Visibility.Collapsed;
                DetailOverlay.IsHitTestVisible = false;
                DetailOffset.BeginAnimation(TranslateTransform.YProperty, null);
                DetailOffset.Y = 0;
                MainContent.IsEnabled = true;
                if (_previousFocus is UIElement element && element.IsVisible && element.IsEnabled)
                    Keyboard.Focus(element);
                else SearchBox.Focus();
                _previousFocus = null;
                RefreshRuntime();
            };
            if (!animate || !SystemParameters.ClientAreaAnimation)
            {
                finish();
                return;
            }

            var slide = Motion(DetailOffset.Y, 6, 90);
            slide.Completed += (_, __) => finish();
            DetailOffset.BeginAnimation(TranslateTransform.YProperty, slide);
        }

        private void LoadSelection()
        {
            _logVersion = -1;
            LogBox.Clear();
            var c = _selected?.Service.Config;
            NameBox.Text = c?.Name ?? "";
            IpBox.Text = c?.IpAddress ?? "";
            PortBox.Text = c?.Port.ToString() ?? "";
            SerialBox.Text = c?.SerialNumber ?? "";
            KeyCountBox.SelectedItem = c?.KeyCount ?? 6;
            PowerBox.Text = c?.Power.ToString() ?? "";
            RssiBox.Text = c?.Rssi.ToString() ?? "";
            QosBox.Text = c?.Qos.ToString() ?? "";
        }

        private static void SetText(TextBlock block, string text)
        {
            if (block.Text != text) block.Text = text;
        }

        private void RefreshRuntime()
        {
            if (!_ready || _closed) return;
            ButtonBoxSnapshot? selectedSnapshot = null;
            if (DetailOverlay.Visibility == Visibility.Visible && _floatingDetails == null)
            {
                // 配置弹窗遮住主界面：只刷新当前设备，不遍历后台所有卡片。
                if (_selected != null) selectedSnapshot = _selected.Service.Snapshot();
            }
            else
            {
                int running = 0, connected = 0;
                var filterChanged = false;
                foreach (var row in _rows)
                {
                    var s = row.Service.Snapshot();
                    if (row.Running != s.Running || row.Connected != s.Connected) filterChanged = true;
                    row.Update(s, _busy);
                    if (s.Running) running++;
                    if (s.Connected) connected++;
                    if (ReferenceEquals(row, _selected)) selectedSnapshot = s;
                }

                SetText(TotalText, _rows.Count.ToString());
                SetText(ListeningText, (running - connected).ToString());
                SetText(ConnectedText, connected.ToString());
                SetText(SummaryText, "TCP Server  ·  里格 V2 · 独立监听  ·  JSON / UTF-8");
                if (filterChanged && StatusFilter.SelectedIndex > 0) RefreshFilter();
            }

            if (!_detailOpen) return;
            var s2 = selectedSnapshot;
            var service = _selected?.Service;
            var editable = s2 != null && !s2.Running && !s2.Connected && !_busy;
            EditorGrid.IsEnabled = OptionsPanel.IsEnabled = SaveButton.IsEnabled = editable;
            ReportButton.IsEnabled = s2 != null && s2.Connected && !_busy;
            SetText(ActiveDeviceText, service == null ? "未选择设备" : service.Config.Name);
            SetText(DetailStateText,
                service == null || s2 == null
                    ? "TCP Server"
                    : "TCP Server  ·  " + s2.StateText + "  ·  " + service.Config.IpAddress + ":" +
                      service.Config.Port);
            SetText(EditHintText, editable ? "保存后立即写入本地配置文件" : "请先停止监听，再修改设备参数");
            if (_floatingDetails != null && service != null)
            {
                var title = service.Config.Name + " · 按钮盒详情";
                if (_floatingDetails.Title != title) _floatingDetails.Title = title;
            }

            if (DetailTabs.SelectedIndex != 1) return;
            if (s2 == null || service == null)
            {
                SetText(RuntimeText, "");
                return;
            }

            SetText(RuntimeText, "监听 " + service.Config.IpAddress + ":" + service.Config.Port + "  ·  " + s2.StateText +
                                 "\n" +
                                 "RCS 连接：" + s2.ClientCount + "  " + s2.RemoteEndpoints + "\n" +
                                 "SN：" + service.Config.EffectiveSerialNumber + "\n" +
                                 $"心跳：{(s2.HeartbeatSeconds > 0 ? s2.HeartbeatSeconds + " 秒" : "未收到")}  ·  待 ACK：{s2.PendingAckCount}\n" +
                                 $"发送 {s2.SentCount} / 接收 {s2.ReceivedCount}\nRTC {s2.VirtualUtcTime:yyyy-MM-dd HH:mm:ss} UTC" +
                                 (string.IsNullOrEmpty(s2.LastError) ? "" : "\n异常：" + s2.LastError));
            if (service.TryGetLogs(ref _logVersion, out var log))
            {
                LogBox.Text = log;
                LogBox.ScrollToEnd();
            }
        }

        // 每个按键绑定自身设备及索引，操作完全不依赖详情窗口选中的设备。
        private async void ButtonBoxKeyDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var b = (Button)sender;
            if (!(b.DataContext is KeyRow key) || _busy || _held.ContainsKey(b) ||
                !key.Service.Snapshot().Connected) return;
            b.Focus();
            if (b.CaptureMouse()) await PressAsync(b);
        }

        private void ButtonBoxKeyUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var b = (Button)sender;
            ReleaseButton(b);
            if (b.IsMouseCaptured) b.ReleaseMouseCapture();
        }

        private void KeyCaptureLost(object sender, MouseEventArgs e) => ReleaseButton((Button)sender);

        private void KeyFocusLost(object sender, KeyboardFocusChangedEventArgs e)
        {
            var b = (Button)sender;
            ReleaseButton(b);
            if (b.IsMouseCaptured) b.ReleaseMouseCapture();
        }

        private async void KeyKeyboardDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space) return;
            e.Handled = true;
            if (!e.IsRepeat) await PressAsync((Button)sender);
        }

        private void KeyKeyboardUp(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space) return;
            e.Handled = true;
            ReleaseButton((Button)sender);
        }

        private async Task PressAsync(Button b)
        {
            if (_busy || _closed || !(b.DataContext is KeyRow key) || _held.ContainsKey(b) ||
                !key.Service.Snapshot().Connected) return;
            _held.Add(b, key);
            try
            {
                await key.Service.SetKeyAsync(key.Index, true);
            }
            catch (Exception ex)
            {
                _held.Remove(b);
                if (b.IsMouseCaptured) b.ReleaseMouseCapture();
                if (!_closed) ShowError(ex.Message);
            }
            finally
            {
                RefreshRuntime();
            }
        }

        private async void ReleaseButton(Button b)
        {
            if (!_held.TryGetValue(b, out var key)) return;
            _held.Remove(b);
            try
            {
                await key.Service.SetKeyAsync(key.Index, false);
            }
            catch (Exception ex)
            {
                if (!_closed) ShowError(ex.Message);
            }
            finally
            {
                RefreshRuntime();
            }
        }

        private void ReleaseHeld()
        {
            foreach (var b in _held.Keys.ToArray())
            {
                ReleaseButton(b);
                if (b.IsMouseCaptured) b.ReleaseMouseCapture();
            }
        }

        private static string NextName(IEnumerable<ButtonBoxDeviceService> devices)
        {
            var names = new HashSet<string>(devices.Select(d => d.Config.Name), StringComparer.OrdinalIgnoreCase);
            for (var i = 1;; i++)
            {
                var name = "按钮盒-" + i.ToString("D3");
                if (!names.Contains(name)) return name;
            }
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            try
            {
                var devices = _store.GetSnapshotList();
                var last = devices.LastOrDefault()?.Config;
                var ip = last?.IpAddress ?? "127.0.0.1";
                var used = new HashSet<int>(devices.Where(x => x.Config.IpAddress == ip).Select(x => x.Config.Port));
                var port = Enumerable.Range(4000, 61536).FirstOrDefault(x => !used.Contains(x));
                if (port == 0) throw new InvalidOperationException("没有可用配置端口。");
                var d = _store.Add(new ButtonBoxModel { Name = NextName(devices), IpAddress = ip, Port = port });
                SearchBox.Clear();
                StatusFilter.SelectedIndex = 0;
                ReloadRows(d);
                OpenDetails(_selected, 0);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _selected == null) return;
            try
            {
                if (!(KeyCountBox.SelectedItem is int keyCount)) throw new ArgumentException("请选择按键数量。");
                var d = _store.Upsert(_selected.Service, new ButtonBoxModel
                {
                    Id = _selected.Service.Config.Id, Name = NameBox.Text.Trim(), IpAddress = IpBox.Text.Trim(),
                    Port = int.Parse(PortBox.Text), SerialNumber = SerialBox.Text.Trim(), KeyCount = keyCount,
                    Power = int.Parse(PowerBox.Text), Rssi = int.Parse(RssiBox.Text), Qos = int.Parse(QosBox.Text)
                });
                ReloadRows(d);
                CloseDetails(true); // 仅在保存成功并刷新列表后关闭配置弹窗。
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            var devices = SelectedDevices();
            if (devices.Length == 0) return;
            if (!ShowNotice("删除设备", $"确认删除所选 {devices.Length} 台按钮盒（包含筛选隐藏的已选设备）？", true)) return;
            try
            {
                _store.Delete(devices);
                ReloadRows(null);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }

        private void StartDevices(IEnumerable<ButtonBoxDeviceService> devices)
        {
            if (_busy) return;
            var errors = new List<string>();
            foreach (var d in devices)
            {
                try
                {
                    _store.Start(d);
                }
                catch (Exception ex)
                {
                    errors.Add(d.Config.Name + "：" + ex.Message);
                }
            }

            RefreshRuntime();
            if (errors.Count > 0) ShowError(string.Join("\n", errors));
        }

        private void StartSelected_Click(object sender, RoutedEventArgs e) => StartDevices(SelectedDevices());
        private void StartAll_Click(object sender, RoutedEventArgs e) => StartDevices(_store.GetSnapshotList());

        private async Task StopDevicesAsync(ButtonBoxDeviceService[] devices)
        {
            if (_busy) return;
            _busy = true;
            ReleaseHeld();
            RefreshRuntime();
            try
            {
                await Task.WhenAll(devices.Select(x => x.StopAsync()));
            }
            catch (Exception ex)
            {
                if (!_closed) ShowError(ex.Message);
            }
            finally
            {
                _busy = false;
                RefreshRuntime();
            }
        }

        private async void StopSelected_Click(object sender, RoutedEventArgs e) =>
            await StopDevicesAsync(SelectedDevices());

        private async void StopAll_Click(object sender, RoutedEventArgs e) =>
            await StopDevicesAsync(_store.GetSnapshotList());

        private async void ToggleDevice_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !(((Button)sender).DataContext is DeviceRow row)) return;
            if (row.Service.Snapshot().Running) await StopDevicesAsync([row.Service]);
            else StartDevices([row.Service]);
        }

        private async void Report_Click(object sender, RoutedEventArgs e)
        {
            if (_selected != null && !_busy)
            {
                try
                {
                    await _selected.Service.ReportStatusAsync();
                }
                catch (Exception ex)
                {
                    if (!_closed) ShowError(ex.Message);
                }
            }
        }

        private void ClearLogs_Click(object sender, RoutedEventArgs e)
        {
            _selected?.Service.ClearLogs();
            RefreshRuntime();
        }

        private void ShowError(string message)
        {
            if (!_closed) ShowNotice("操作未完成", message, false);
        }

        // 小型模态窗口使用统一的圆角外壳；报文窗口仍保留原生可缩放边框。
        private Window CreateDialog(string title, string subtitle, double width, double height,
            out Grid layout, out StackPanel actions, bool warning = false)
        {
            var owner = _floatingDetails != null && _floatingDetails.IsActive ? _floatingDetails : this;
            var dialog = new Window
            {
                Owner = owner, Title = title, Width = width,
                Height =
                    Math.Min(height, Math.Max(260, Math.Min(owner.ActualHeight, SystemParameters.WorkArea.Height))),
                WindowStyle = WindowStyle.None, AllowsTransparency = false, Background = ColorBrush("#F4F6FA"),
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, FontFamily = FontFamily, FontSize = 13,
                Foreground = ColorBrush("#172033"), UseLayoutRounding = true
            };
            dialog.Resources.MergedDictionaries.Add(Resources);
            var root = new Border
            {
                Background = ColorBrush("#F4F6FA"), CornerRadius = new CornerRadius(16),
                BorderBrush = ColorBrush("#E2E8F0"), BorderThickness = new Thickness(1)
            };
            dialog.Content = root;
            var grid = new Grid();
            layout = grid;
            root.Child = grid;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new DockPanel { LastChildFill = true };
            var close = new Button
            {
                Content = "×", Style = (Style)FindResource("DialogClose"), ToolTip = "关闭 (Esc)",
                VerticalAlignment = VerticalAlignment.Top
            };
            close.Click += (_, __) => dialog.DialogResult = false;
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            var mark = new Border
            {
                Width = 42, Height = 42, CornerRadius = new CornerRadius(11),
                Background = ColorBrush(warning ? "#FFF1F2" : "#EAF2FF"), Margin = new Thickness(0, 0, 13, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = warning ? "!" : "+", FontSize = 24, FontWeight = FontWeights.SemiBold,
                    Foreground = ColorBrush(warning ? "#BE3345" : "#2563EB"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            DockPanel.SetDock(mark, Dock.Left);
            header.Children.Add(mark);
            var headings = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            headings.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold });
            headings.Children.Add(new TextBlock
            {
                Text = subtitle, Foreground = ColorBrush("#64748B"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 0)
            });
            header.Children.Add(headings);
            var headerSurface = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(16, 16, 0, 0),
                Padding = new Thickness(22, 18, 22, 18), BorderBrush = ColorBrush("#E2E8F0"),
                BorderThickness = new Thickness(0, 0, 0, 1), Child = header
            };
            headerSurface.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                {
                    try
                    {
                        dialog.DragMove();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            };
            grid.Children.Add(headerSurface);
            var buttons = new StackPanel
                { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            actions = buttons;
            var footer = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(0, 0, 16, 16),
                Padding = new Thickness(22, 15, 22, 15), BorderBrush = ColorBrush("#E2E8F0"),
                BorderThickness = new Thickness(0, 1, 0, 0), Child = buttons
            };
            Grid.SetRow(footer, 2);
            grid.Children.Add(footer);
            dialog.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    dialog.DialogResult = false;
                }
            };
            dialog.Closed += (_, __) => dialog.Resources.MergedDictionaries.Remove(Resources);
            return dialog;
        }

        private bool? ShowModalDialog(Window dialog)
        {
            // ShowDialog 的嵌套消息循环仍会运行 DispatcherTimer，暂缓后台 UI 刷新。
            _modalDialogDepth++;
            try
            {
                return dialog.ShowDialog();
            }
            finally
            {
                _modalDialogDepth--;
                if (_modalDialogDepth == 0 && !_closed) RefreshRuntime();
            }
        }

        private bool ShowNotice(string title, string message, bool confirmDelete)
        {
            var dialog = CreateDialog(title, confirmDelete ? "请确认本次操作" : "请检查以下信息后重试", 480, 350, out var layout,
                out var actions, true);
            var text = new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Foreground = ColorBrush("#334155")
            };
            var content = new Border
            {
                Background = Brushes.White, CornerRadius = new CornerRadius(10), Padding = new Thickness(16),
                BorderBrush = ColorBrush("#E2E8F0"), BorderThickness = new Thickness(1), Child = text
            };
            var scroll = new ScrollViewer
            {
                Content = content, Margin = new Thickness(22, 16, 22, 16),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(scroll, 1);
            layout.Children.Add(scroll);
            if (confirmDelete)
            {
                var cancel = new Button
                {
                    Content = "取消", Style = (Style)FindResource("ToolbarButton"), IsCancel = true, IsDefault = true,
                    MinWidth = 88, Margin = new Thickness(0, 0, 10, 0)
                };
                actions.Children.Add(cancel);
            }

            var ok = new Button
            {
                Content = confirmDelete ? "确认删除" : "确定", Style = (Style)FindResource("PrimaryButton"), MinWidth = 102,
                Margin = new Thickness(0), IsDefault = !confirmDelete
            };
            if (confirmDelete)
            {
                ok.Background = ColorBrush("#C83D48");
                ok.BorderBrush = ok.Background;
            }

            ok.Click += (_, __) => dialog.DialogResult = true;
            actions.Children.Add(ok);
            return ShowModalDialog(dialog) == true;
        }

        // 批量添加只生成配置，不自动增加网卡 IP、不主动启动监听。
        private void BatchAdd_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            ReleaseHeld();
            var dialog = CreateDialog("批量添加按钮盒", "为多个按钮盒建立独立 TCP 监听端点", 570, 650, out var layout, out var actions);
            var panel = new StackPanel();
            var scroll = new ScrollViewer
            {
                Content = panel, Margin = new Thickness(22, 18, 22, 14),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(scroll, 1);
            layout.Children.Add(scroll);
            var fields = new StackPanel();
            panel.Children.Add(new Border { Style = (Style)FindResource("SectionCard"), Child = fields });
            fields.Children.Add(new TextBlock { Text = "本机监听地址", Style = (Style)FindResource("SectionTitle") });

            TextBox Field(Panel parent, string label, string value, Thickness margin)
            {
                var group = new StackPanel { Margin = margin };
                group.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("FieldLabel") });
                var box = new TextBox
                {
                    Text = value, Style = (Style)FindResource(typeof(TextBox)), Height = 40,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                group.Children.Add(box);
                parent.Children.Add(group);
                return box;
            }

            var last = _store.GetSnapshotList().LastOrDefault()?.Config;
            var ipBox = Field(fields, "起始监听 IPv4", last?.IpAddress ?? "127.0.0.1", new Thickness(0, 0, 0, 16));
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            fields.Children.Add(row);
            var left = new StackPanel();
            var right = new StackPanel();
            Grid.SetColumn(right, 2);
            row.Children.Add(left);
            row.Children.Add(right);
            var currentDevices = _store.GetSnapshotList();
            var usedPorts = new HashSet<int>(currentDevices.Where(x => x.Config.IpAddress == ipBox.Text)
                .Select(x => x.Config.Port));
            var startPort = Enumerable.Range(4000, 61536).FirstOrDefault(x => !usedPorts.Contains(x));
            var portBox = Field(left, "起始端口", (startPort == 0 ? 4000 : startPort).ToString(), new Thickness(0));
            var countBox = Field(right, "设备数量 (1～200)", "10", new Thickness(0));
            var localFields = new StackPanel();
            panel.Children.Add(new Border
            {
                Style = (Style)FindResource("SectionCard"), Margin = new Thickness(0, 14, 0, 0), Child = localFields
            });
            localFields.Children.Add(new TextBlock { Text = "地址生成规则", Style = (Style)FindResource("SectionTitle") });
            var incrementIp = new CheckBox
                { Content = "递增监听 IP（不勾选则递增端口）", Style = (Style)FindResource("Option"), Margin = new Thickness(0) };
            localFields.Children.Add(incrementIp);
            var hint = new TextBlock
            {
                Text = "同端口多设备需使用不同本机 IP，并提前配置辅助 IP；同 IP 多设备使用不同端口。仅保存配置，不修改网卡、不启动监听。",
                TextWrapping = TextWrapping.Wrap, Foreground = ColorBrush("#475569"), FontSize = 12, LineHeight = 20
            };
            panel.Children.Add(new Border
            {
                Background = ColorBrush("#EAF2FF"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14),
                Margin = new Thickness(0, 14, 0, 0), Child = hint
            });
            var error = new TextBlock
            {
                Foreground = ColorBrush("#BE3345"), TextWrapping = TextWrapping.Wrap, LineHeight = 20,
                Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed
            };
            panel.Children.Add(error);
            var cancel = new Button
            {
                Content = "取消", Style = (Style)FindResource("ToolbarButton"), MinWidth = 90, IsCancel = true,
                Margin = new Thickness(0, 0, 10, 0)
            };
            var confirm = new Button
            {
                Content = "生成设备", Style = (Style)FindResource("PrimaryButton"), MinWidth = 112, IsDefault = true,
                Margin = new Thickness(0)
            };
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            dialog.ContentRendered += (_, __) =>
            {
                ipBox.Focus();
                ipBox.SelectAll();
            };
            List<ButtonBoxModel>? pending = null;
            confirm.Click += (_, __) =>
            {
                try
                {
                    if (!IPAddress.TryParse(ipBox.Text.Trim(), out var ip) ||
                        ip.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("请输入 IPv4 地址。");
                    int port = int.Parse(portBox.Text), count = int.Parse(countBox.Text);
                    if (count < 1 || count > 200 || port < 1 || port > 65535) throw new ArgumentException("数量或端口超出范围。");
                    var ipMode = incrementIp.IsChecked == true;
                    var bytes = ip.GetAddressBytes();
                    if (ipMode && (bytes[3] < 1 || bytes[3] + count - 1 > 254))
                        throw new ArgumentException("递增监听 IP 不得超出当前 /24 网段的 1～254 地址范围。");
                    if (!ipMode && port + count - 1 > 65535) throw new ArgumentException("端口超出 65535。");
                    var devices = _store.GetSnapshotList();
                    var names = new HashSet<string>(devices.Select(d => d.Config.Name),
                        StringComparer.OrdinalIgnoreCase);
                    var endpoints = new HashSet<string>(devices.Select(d => d.Config.IpAddress + ":" + d.Config.Port));
                    var next = new List<ButtonBoxModel>();
                    var nameIndex = 1;
                    for (var i = 0; i < count; i++)
                    {
                        var address = ipMode
                            ? new IPAddress([bytes[0], bytes[1], bytes[2], (byte)(bytes[3] + i)]).ToString()
                            : ip.ToString();
                        string name;
                        do
                        {
                            name = "按钮盒-" + (nameIndex++).ToString("D3");
                        } while (!names.Add(name));

                        var model = new ButtonBoxModel
                            { Name = name, IpAddress = address, Port = ipMode ? port : port + i };
                        model.Validate();
                        if (!endpoints.Add(model.IpAddress + ":" + model.Port))
                            throw new ArgumentException("监听端点重复：" + model.IpAddress + ":" + model.Port);
                        next.Add(model);
                    }

                    pending = next;
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    error.Text = ex.Message;
                    error.Visibility = Visibility.Visible;
                    error.BringIntoView();
                }
            };
            if (ShowModalDialog(dialog) != true || pending == null) return;
            try
            {
                _store.AddRange(pending);
            }
            catch (Exception ex)
            {
                ShowError("批量保存失败：" + ex.Message);
            }
            finally
            {
                SearchBox.Clear();
                StatusFilter.SelectedIndex = 0;
                ReloadRows(null);
            }
        }

        public abstract class NotifyBase : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler? PropertyChanged;

            protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
            {
                if (EqualityComparer<T>.Default.Equals(field, value)) return false;
                field = value;
                Changed(name);
                return true;
            }

            protected void Changed(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public sealed class KeyRow : NotifyBase
        {
            public ButtonBoxDeviceService Service { get; }
            public int Index { get; }
            public string Label => "K" + (Index + 1);
            public string Hint => "KEY" + (Index + 1) + " · " + (IsDown ? "down" : "up") + "（按住 / 松开）";
            private bool _down, _canPress;

            public bool IsDown
            {
                get => _down;
                set
                {
                    if (Set(ref _down, value)) Changed(nameof(Hint));
                }
            }

            public bool CanPress
            {
                get => _canPress;
                set => Set(ref _canPress, value);
            }

            public KeyRow(ButtonBoxDeviceService service, int index)
            {
                Service = service;
                Index = index;
            }
        }

        public sealed class DeviceRow : NotifyBase
        {
            public ButtonBoxDeviceService Service { get; }
            public string Name => Service.Config.Name;
            public string Endpoint => Service.Config.IpAddress + ":" + Service.Config.Port;
            private string _connectionHint = "";

            public string ConnectionHint
            {
                get => _connectionHint;
                private set => Set(ref _connectionHint, value);
            }

            public int Power => Service.Config.Power;
            public string PowerText => Power + "%";
            public string RssiText => Service.Config.Rssi + " dBm";
            public KeyRow[] KeyItems { get; }
            public int KeyColumns => KeyItems.Length == 1 ? 1 : KeyItems.Length <= 4 ? 2 : 3;
            public bool Running { get; private set; }
            public bool Connected { get; private set; }
            public string ActionText => Running ? "停止" : "启动";
            private string _state = "已停止", _keysText = "", _rgbInfo = "";
            private Brush _stateBrush = Gray, _wifiBrush = Gray, _trafficBrush = Gray, _lampBrush = LampColors[0];
            private bool _selected;
            private long _lastTx, _lastRx;

            public bool IsSelected
            {
                get => _selected;
                set => Set(ref _selected, value);
            }

            public string State
            {
                get => _state;
                private set => Set(ref _state, value);
            }

            public string KeysText
            {
                get => _keysText;
                private set => Set(ref _keysText, value);
            }

            public string RgbInfo
            {
                get => _rgbInfo;
                private set => Set(ref _rgbInfo, value);
            }

            public Brush StateBrush
            {
                get => _stateBrush;
                private set => Set(ref _stateBrush, value);
            }

            public Brush WifiBrush
            {
                get => _wifiBrush;
                private set => Set(ref _wifiBrush, value);
            }

            public Brush TrafficBrush
            {
                get => _trafficBrush;
                private set => Set(ref _trafficBrush, value);
            }

            public Brush LampBrush
            {
                get => _lampBrush;
                private set => Set(ref _lampBrush, value);
            }

            public DeviceRow(ButtonBoxDeviceService service)
            {
                Service = service;
                KeyItems = [.. Enumerable.Range(0, service.Config.KeyCount).Select(i => new KeyRow(service, i))];
            }

            public void Update(ButtonBoxSnapshot s, bool busy)
            {
                if (Running != s.Running)
                {
                    Running = s.Running;
                    Changed(nameof(ActionText));
                }

                Connected = s.Connected;
                State = s.Connected ? "在线" : s.Running ? "监听中" : "离线";
                ConnectionHint = "监听：" + Endpoint + "\nRCS 连接：" + s.ClientCount + " " + s.RemoteEndpoints + "\nSN：" +
                                 Service.Config.EffectiveSerialNumber + "\n" + s.StateText +
                                 (string.IsNullOrEmpty(s.LastError) ? "" : "\n异常：" + s.LastError);
                StateBrush = s.Connected ? Green : s.Running ? Amber : Gray;
                WifiBrush = s.Running ? Green : Gray;
                TrafficBrush = s.Connected
                    ? (s.ReceivedCount != _lastRx ? Green : s.SentCount != _lastTx ? Red : Gray)
                    : Gray;
                _lastRx = s.ReceivedCount;
                _lastTx = s.SentCount;
                var color = s.Color;

                LampBrush = s.LampOn && color >= 0 && color < LampColors.Length ? LampColors[color] : LampColors[0];
                RgbInfo = $"RGB {s.Color} · 亮 {s.OnMs}ms / 灭 {s.OffMs}ms";
                foreach (var key in KeyItems)
                {
                    key.IsDown = key.Index < s.Keys.Length && s.Keys[key.Index];
                    key.CanPress = s.Connected && !busy;
                }

                KeysText = string.Join(" · ", KeyItems.Select(k => k.Label + (k.IsDown ? " ↓" : " ↑")));
            }
        }
    }
}