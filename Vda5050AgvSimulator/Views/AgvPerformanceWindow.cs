using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Services.Agv;

namespace Vda5050AgvSimulator.Views;

/// <summary>单页性能仪表盘：原生WPF矢量图标、60秒趋势及真实热点车辆。</summary>
public sealed class AgvPerformanceWindow : Window
{
    private static readonly Brush Ink = BrushOf(0x172B45),
        Muted = BrushOf(0x60738B),
        Line = BrushOf(0xE0E8F1),
        Blue = BrushOf(0x2563EB),
        Green = BrushOf(0x07876D),
        Amber = BrushOf(0xB66A08),
        Red = BrushOf(0xD13B48),
        Purple = BrushOf(0x7655CF),
        Slate = BrushOf(0x8492A5),
        Pale = BrushOf(0xF2F6FA);

    private readonly DispatcherTimer _timer;
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly List<AgvModel> _vehicles = [];
    private readonly int[] _initialGc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    private readonly MetricCard _cpu, _memory, _connection, _throughput, _simulation, _command;
    private readonly TrendChart _cpuChart, _memoryChart, _simChart, _mqttChart;
    private readonly StatusBar[] _distribution;
    private readonly TextBlock[] _alerts = new TextBlock[3];
    private readonly TextBlock[,] _table = new TextBlock[5, 8];
    private readonly TextBlock _service, _clock, _resources, _details, _hotNote, _freshness;
    private long _lastTick, _lastSimStamp, _lastMqttStamp;
    private TimeSpan _lastCpu;
    private bool _closed;

    public AgvPerformanceWindow()
    {
        Title = "AGV 性能监控中心";
        var work = SystemParameters.WorkArea;
        Width = Math.Min(1320, work.Width);
        Height = Math.Min(820, work.Height);
        MinWidth = Math.Min(820, work.Width);
        MinHeight = Math.Min(500, work.Height);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = BrushOf(0xEDF2F8);
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 12;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        // 固定设计比例 + Uniform Viewbox：整个仪表盘同屏展示，不使用内外滚动条。
        var page = new Grid { Width = 1240, Height = 740, Background = Background };
        var root = new Grid { Margin = new Thickness(12) };
        foreach (var h in new[] { 52d, 106d, 306d, 224d, 28d })
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(h) });
        page.Children.Add(root);
        Content = new Viewbox { Stretch = Stretch.Uniform, Child = page };

        // 标题、运行状态、采样时间。
        var header = new Grid { Margin = new Thickness(5, 0, 5, 5) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleRow = new StackPanel
            { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(IconTile(
            "M3,17 L3,7 L8,7 L8,17 M11,17 L11,3 L16,3 L16,17 M19,17 L19,10 L23,10 L23,17 M2,20 L23,20", Blue, 38));
        var titles = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        titles.Children.Add(Text("AGV 性能监控中心", 23, Ink, true));
        titles.Children.Add(Text("VDA5050  ·  单车独立通讯  /  实时运行指标", 11, Muted));
        titleRow.Children.Add(titles);
        Put(header, titleRow, 0, 0);
        var headRight = new StackPanel
            { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _service = Text("通讯状态 · 等待采样", 13, Muted, true);
        headRight.Children.Add(new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
            Child = _service
        });
        _clock = Text("—", 12, Muted);
        _clock.Margin = new Thickness(16, 0, 0, 0);
        _clock.VerticalAlignment = VerticalAlignment.Center;
        headRight.Children.Add(_clock);
        Put(header, headRight, 0, 1);
        Put(root, header, 0, 0);

        // 6个KPI卡片。
        var kpis = new Grid();
        for (var i = 0; i < 6; i++) kpis.ColumnDefinitions.Add(new ColumnDefinition());
        _cpu = new MetricCard("进程 CPU",
            "M6,6 H18 V18 H6 Z M9,2 V6 M15,2 V6 M9,18 V22 M15,18 V22 M2,9 H6 M2,15 H6 M18,9 H22 M18,15 H22", Blue);
        _memory = new MetricCard("工作集内存",
            "M3,6 H21 V17 H3 Z M7,9 V14 M12,9 V14 M17,9 V14 M6,17 V20 M10,17 V20 M14,17 V20 M18,17 V20", Purple);
        _connection = new MetricCard("有效 MQTT 连接", "M4,6 H10 V12 H4 Z M14,12 H20 V18 H14 Z M10,9 H17 V12 M7,12 V15 H14",
            Green);
        _throughput = new MetricCard("State + 坐标 / 秒", "M3,12 H21 M15,6 L21,12 L15,18 M3,6 H9 M3,18 H9", Blue);
        _simulation = new MetricCard("仿真间隔 P95", "M12,3 A9,9 0 1 1 11.99,3 M12,7 V12 L16,14", Green);
        _command = new MetricCard("接收→处理 P95", "M4,6 H20 M4,12 H20 M4,18 H15 M2,6 H2.5 M2,12 H2.5 M2,18 H2.5", Amber);
        var cards = new[] { _cpu, _memory, _connection, _throughput, _simulation, _command };
        for (var i = 0; i < cards.Length; i++) Put(kpis, cards[i].Element, 0, i);
        Put(root, kpis, 1, 0);

        // 左侧 2x2 趋势，右侧状态分布和告警。
        var middle = new Grid();
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var charts = new Grid();
        for (var i = 0; i < 2; i++)
        {
            charts.RowDefinitions.Add(new RowDefinition());
            charts.ColumnDefinitions.Add(new ColumnDefinition());
        }

        _cpuChart = new TrendChart("进程 CPU · %", "CPU", Blue, null, Slate, 100, true, 4);
        _memoryChart = new TrendChart("工作集内存 · MB", "工作集", Purple, null, Slate, 128, false, 4);
        _simChart = new TrendChart("仿真 & 指令 · P95 桶上界 ms", "仿真间隔", Green, "接收→处理", Amber, 20, false, 12);
        _mqttChart = new TrendChart("MQTT 延迟 · ms", "发送均值", Blue, "关键等待均值", Purple, 5, false, 12);
        Put(charts, _cpuChart.Element, 0, 0);
        Put(charts, _memoryChart.Element, 0, 1);
        Put(charts, _simChart.Element, 1, 0);
        Put(charts, _mqttChart.Element, 1, 1);
        Put(middle, charts, 0, 0);
        var side = new Grid();
        side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.15, GridUnitType.Star) });
        side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var fleet = new StackPanel();
        fleet.Children.Add(SectionTitle("车辆状态分布", "M3,11 H21 V18 H3 Z M6,7 H18 L21,11 M6,18 V21 M18,18 V21", Green));
        _distribution =
        [
            new StatusBar("已连接 · 运行", Green), new StatusBar("已连接 · 非运行", Blue), new StatusBar("期望上线 · 未连接", Amber),
            new StatusBar("未要求上线", Slate)
        ];
        foreach (var bar in _distribution) fleet.Children.Add(bar.Element);
        Put(side, Card(fleet, 10), 0, 0);
        var warnings = new StackPanel();
        warnings.Children.Add(SectionTitle("当前风险  /  建议阈值", "M12,3 L22,20 H2 Z M12,9 V14 M12,17 V18", Amber));
        for (var i = 0; i < _alerts.Length; i++)
        {
            _alerts[i] = Text("—", 12, Muted);
            _alerts[i].Margin = new Thickness(0, 4, 0, 3);
            warnings.Children.Add(_alerts[i]);
        }

        Put(side, Card(warnings, 10), 1, 0);
        Put(middle, side, 0, 1);
        Put(root, middle, 2, 0);

        // 热点表只显示五条；没有样本不填充虚假数据。
        var bottom = new Grid();
        bottom.RowDefinitions.Add(new RowDefinition { Height = new GridLength(31) });
        bottom.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        bottom.RowDefinitions.Add(new RowDefinition { Height = new GridLength(27) });
        var hotHeader = new Grid();
        hotHeader.ColumnDefinitions.Add(new ColumnDefinition());
        hotHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Put(hotHeader,
            SectionTitle("热点车辆 TOP 5", "M3,20 V13 H7 V20 M10,20 V8 H14 V20 M17,20 V3 H21 V20 M2,20 H22", Blue), 0, 0);
        _hotNote = Text("按延迟、积压和溢出风险排序", 11, Muted);
        _hotNote.VerticalAlignment = VerticalAlignment.Center;
        Put(hotHeader, _hotNote, 0, 1);
        Put(bottom, hotHeader, 0, 0);
        var table = new Grid();
        foreach (var weight in new[] { 0.85, 1.05, 1.15, 1.15, 0.8, 1.1, 1.25, 1.65 })
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
        table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(24) });
        for (var r = 0; r < 5; r++) table.RowDefinitions.Add(new RowDefinition());
        var headings = new[] { "车辆", "仿真 P95", "推进 P95", "指令 P95", "队列积压", "发送均值", "关键等待均值", "最近窗口风险" };
        for (var c = 0; c < headings.Length; c++)
        {
            var cell = new Border
                { Background = Pale, Child = TableText(headings[c], true), Padding = new Thickness(9, 0, 3, 0) };
            Put(table, cell, 0, c);
        }

        for (var r = 0; r < 5; r++)
        for (var c = 0; c < headings.Length; c++)
        {
            _table[r, c] = TableText("—", c == 0);
            var cell = new Border
            {
                Background = r % 2 == 0 ? Brushes.White : BrushOf(0xF8FAFD), Padding = new Thickness(9, 0, 3, 0),
                Child = _table[r, c]
            };
            Put(table, cell, r + 1, c);
        }

        Put(bottom, table, 1, 0);
        _details = Text("采样 / JSON / UI 耗时：—", 11, Muted);
        _details.VerticalAlignment = VerticalAlignment.Center;
        Put(bottom, _details, 2, 0);
        Put(root, Card(bottom, 10), 3, 0);

        var foot = new Grid { Margin = new Thickness(5, 0, 5, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition());
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _resources = Text("进程资源包含同进程 PLC 模块", 10.5, Muted);
        _resources.VerticalAlignment = VerticalAlignment.Center;
        _freshness = Text("统计窗口约5s · 趋势最近60s", 10.5, Muted);
        _freshness.VerticalAlignment = VerticalAlignment.Center;
        Put(foot, _resources, 0, 0);
        Put(foot, _freshness, 0, 1);
        Put(root, foot, 4, 0);

        _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshMetrics();
        Loaded += (_, _) => UpdateTimer();
        IsVisibleChanged += (_, _) => UpdateTimer();
        StateChanged += (_, _) => UpdateTimer();
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _vehicles.Clear();
            _process.Dispose();
        };
    }

    private void UpdateTimer()
    {
        if (_closed || !IsLoaded || !IsVisible || WindowState == WindowState.Minimized)
        {
            _timer.Stop();
            _vehicles.Clear();
            _lastTick = 0;
            return;
        }

        if (!_timer.IsEnabled)
        {
            _lastTick = 0;
            _timer.Start();
            RefreshMetrics();
        }
    }

    private void RefreshMetrics()
    {
        if (_closed || !IsVisible || WindowState == WindowState.Minimized) return;
        try
        {
            _process.Refresh();
            var tick = Stopwatch.GetTimestamp();
            var cpu = _process.TotalProcessorTime;
            var elapsed = _lastTick == 0 ? 0 : (tick - _lastTick) / (double)Stopwatch.Frequency;
            var pct = elapsed > 0
                ? Math.Max(0,
                    Math.Min(100,
                        (cpu - _lastCpu).TotalSeconds / elapsed / Math.Max(1, Environment.ProcessorCount) * 100))
                : (double?)null;
            _lastCpu = cpu;
            _lastTick = tick;
            var memory = _process.WorkingSet64 / 1048576.0;
            _cpu.Set(pct.HasValue ? $"{pct:F1}%" : "—", $"{_process.Threads.Count} 个进程线程", pct >= 85 ? Amber : Blue);
            _memory.Set($"{memory:F0} MB", $"私有 {_process.PrivateMemorySize64 / 1048576.0:F0} MB", Purple);
            _cpuChart.Add(tick, pct, null);
            _memoryChart.Add(tick, memory, null);
            _cpuChart.SetLatest(pct.HasValue ? $"{pct:F1}%" : "—");
            _memoryChart.SetLatest($"{memory:F0} MB");
            var store = AgvStoreService.Instance;
            store.CopySnapshotTo(_vehicles);
            var view = MqttConfigView.ActiveInstance;
            var enabled = view?.CommunicationEnabled == true;
            int desired = 0, connected = 0, running = 0, stopped = 0, pending = 0, offline = 0;
            foreach (var agv in _vehicles)
            {
                if (agv.OnlineStatus != 1)
                {
                    offline++;
                    continue;
                }

                desired++;
                if (view?.IsVehicleConnected(agv) != true)
                {
                    pending++;
                    continue;
                }

                connected++;
                if (agv.RunStatus == 1) running++;
                else stopped++;
            }

            _connection.Set($"{connected} / {desired}",
                $"总数 {_vehicles.Count} · 客户端实连 {view?.ActualMqttConnections ?? 0}",
                !enabled ? Slate : pending > 0 ? Amber : Green);
            _service.Text = enabled ? "●  通讯服务已启用" : "●  通讯服务已停止";
            _service.Foreground = enabled ? Green : Slate;
            _clock.Text = DateTime.Now.ToString("yyyy-MM-dd  HH:mm:ss");
            _distribution[0].Set(running, _vehicles.Count);
            _distribution[1].Set(stopped, _vehicles.Count);
            _distribution[2].Set(pending, _vehicles.Count);
            _distribution[3].Set(offline, _vehicles.Count);
            var rawSim = AgvPerformanceMetrics.Simulation;
            var rawMqtt = AgvPerformanceMetrics.Communication;
            var sim = enabled && rawSim?.AgeSeconds <= 12 ? rawSim : null;
            var mqtt = enabled && rawMqtt?.AgeSeconds <= 12 ? rawMqtt : null;
            var stateRate = mqtt?.StateRate;
            var visRate = mqtt?.VisualizationRate;
            _throughput.Set(stateRate.HasValue && visRate.HasValue ? $"{stateRate + visRate:N0}" : "—",
                $"State {Rate(stateRate)}  /  Viz {Rate(visRate)}", Blue);
            _simulation.Set(AgvPerformanceMetrics.FormatP95(sim?.IntervalP95), $"线程 {Maybe(sim?.Workers)} · 目标 10ms",
                sim?.IntervalP95 > 20 ? Amber : Green);
            _command.Set(AgvPerformanceMetrics.FormatP95(sim?.CommandP95), $"接收到处理 · {Maybe(sim?.CommandCount)} 条",
                sim?.CommandP95 > 20 ? Amber : Blue);
            if (sim != null && sim.Timestamp != _lastSimStamp)
            {
                _simChart.Add(sim.Timestamp, PlotP95(sim.IntervalP95), PlotP95(sim.CommandP95));
                _lastSimStamp = sim.Timestamp;
            }

            if (mqtt != null && mqtt.Timestamp != _lastMqttStamp)
            {
                _mqttChart.Add(mqtt.Timestamp, mqtt.SendMs, mqtt.CriticalWaitMs);
                _lastMqttStamp = mqtt.Timestamp;
            }

            _simChart.SetLatest(AgvPerformanceMetrics.FormatP95(sim?.IntervalP95));
            _mqttChart.SetLatest(Ms(mqtt?.SendMs));
            UpdateAlerts(enabled, pending, pct, sim, mqtt);
            UpdateHotspots(sim, mqtt);
            _details.Text =
                $"推进 {AgvPerformanceMetrics.FormatP95(sim?.StepP95)}  ·  快照 {Ms(mqtt?.CaptureMs)}  ·  JSON {Ms(mqtt?.JsonMs)}  ·  关键帧 {Maybe(mqtt?.Critical)} / 最大等待 {Ms(mqtt?.CriticalMaxMs)}  ·  UI {store.LastDirtyFlushMs:F2} ms / {store.LastDirtyFlushCount}车";
            _resources.Text =
                $"进程含PLC · 托管 {GC.GetTotalMemory(false) / 1048576.0:F0} MB · GC 0/1/2：{GC.CollectionCount(0) - _initialGc[0]}/{GC.CollectionCount(1) - _initialGc[1]}/{GC.CollectionCount(2) - _initialGc[2]} · UI {(store.IsUiRefreshSuspended ? "暂停" : "正常")}";
            _resources.ToolTip =
                $"GC模式：{(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")} / {System.Runtime.GCSettings.LatencyMode}\n" +
                $"配置保存（进程累计）：请求 {store.SaveRequestCount}，写入 {store.SaveWriteCount}，无变化跳过 {store.SaveSkipCount}，失败 {store.SaveFailureCount}，最近 {store.LastSaveMs:F1}ms";
            _details.ToolTip = _resources.ToolTip;
            _freshness.Text =
                $"仿真 {Age(sim)} · MQTT {Age(mqtt)} · 采样 {(elapsed > 0 ? (elapsed * 1000).ToString("F0") + "ms" : "—")} · 趋势 60s";
        }
        catch (Exception ex)
        {
            _service.Text = "●  采样异常";
            _service.Foreground = Red;
            _alerts[0].Text = "采样失败：" + ex.Message;
            _alerts[0].Foreground = Red;
            _freshness.Text = "本次采样失败 · 其余数据可能为历史值";
        }
    }

    private void UpdateAlerts(bool enabled, int pending, double? cpu, AgvPerformanceMetrics.Sample? sim,
        AgvPerformanceMetrics.Sample? mqtt)
    {
        var alerts = new List<(string Text, Brush Color)>();
        if (!enabled) alerts.Add(("通讯未启用 · 未评估业务性能", Slate));
        else
        {
            if (mqtt?.Overflow > 0) alerts.Add(($"关键State溢出：{mqtt.Overflow} 帧 / 窗口", Red));
            if (pending > 0) alerts.Add(($"{pending} 台期望上线但尚未连接", Amber));
            if (sim?.IntervalP95 > 20) alerts.Add(("仿真间隔 P95 超过 20ms", Amber));
            if (sim?.CommandP95 > 20) alerts.Add(("接收→处理 P95 超过 20ms", Amber));
            if (sim?.StepP95 > 10) alerts.Add(("推进耗时 P95 超过 10ms", Amber));
            if (mqtt?.CriticalMaxMs > 50) alerts.Add(("关键State等待最大值超过 50ms", Amber));
            if (mqtt?.SendMs > 10) alerts.Add(("MQTT发送均值超过 10ms", Amber));
            if (sim == null || mqtt == null) alerts.Add(("等待新样本 / 统计已过期", Slate));
            else if (sim.MotionCount == 0 && sim.CommandCount == 0) alerts.Add(("当前窗口无运动或指令样本", Slate));
        }

        if (cpu >= 85) alerts.Add(("进程CPU ≥ 85%（包含PLC）", Amber));
        if (alerts.Count == 0) alerts.Add(("已采集指标未触发建议阈值", Green));
        for (var i = 0; i < _alerts.Length; i++)
        {
            _alerts[i].Text = i < alerts.Count ? "●  " + alerts[i].Text : "";
            _alerts[i].Foreground = i < alerts.Count ? alerts[i].Color : Muted;
        }

        if (alerts.Count > _alerts.Length) _alerts[2].Text += $"  (+{alerts.Count - _alerts.Length})";
    }

    private sealed class HotRow
    {
        public AgvPerformanceMetrics.SimulationRow? Sim;
        public AgvPerformanceMetrics.CommunicationRow? Mqtt;
        public int Id => Sim?.DeviceId ?? Mqtt?.DeviceId ?? 0;

        public double Score => Math.Max(Math.Max((Sim?.IntervalP95 ?? 0) / 20.0, (Sim?.CommandP95 ?? 0) / 20.0),
            Math.Max(
                Math.Max(Math.Max((Sim?.Pending ?? 0) / 5.0, (Mqtt?.SendMs ?? 0) / 10.0), (Sim?.StepP95 ?? 0) / 10.0),
                (Mqtt?.CriticalMaxMs ?? 0) / 50.0)) + ((Mqtt?.Overflow ?? 0) > 0 ? 10000 : 0);

        public bool HasData => (Sim?.MotionCount ?? 0) > 0 || (Sim?.CommandCount ?? 0) > 0 || (Sim?.Pending ?? 0) > 0 ||
                               Mqtt?.SendMs != null || (Mqtt?.Overflow ?? 0) > 0;

        public string Risk => Mqtt?.Overflow > 0 ? $"溢出 {Mqtt.Overflow} 帧" :
            Sim?.Pending > 0 ? $"积压 {Sim.Pending} 条" :
            Mqtt?.CriticalMaxMs > 50 ? "关键State等待" :
            Sim?.IntervalP95 > 20 ? "仿真周期偏高" :
            Sim?.CommandP95 > 20 ? "指令响应偏高" :
            Sim?.StepP95 > 10 ? "推进耗时偏高" :
            Mqtt?.SendMs > 10 ? "发送耗时偏高" : "未触发阈值";
    }

    private void UpdateHotspots(AgvPerformanceMetrics.Sample? sim, AgvPerformanceMetrics.Sample? mqtt)
    {
        var map = new Dictionary<AgvModel, HotRow>();
        if (sim != null)
            foreach (var s in sim.SimulationRows)
                if (s.Agv is { } agv && !agv.IsRemovedFromStore)
                    map[agv] = new HotRow { Sim = s };
        if (mqtt != null)
            foreach (var m in mqtt.CommunicationRows)
            {
                if (m.Agv is not { } agv || agv.IsRemovedFromStore) continue;
                if (!map.TryGetValue(agv, out var row))
                {
                    row = new HotRow();
                    map.Add(agv, row);
                }

                row.Mqtt = m;
            }

        var current = new HashSet<AgvModel>(_vehicles);
        var rows = map.Where(x => current.Contains(x.Key) && x.Value.HasData).Select(x => x.Value)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Id).Take(5).ToArray();
        _hotNote.Text = rows.Length == 0 ? "等待真实单车统计样本" : "近期窗口 · P95分桶（>1000图中截顶） · 仅列前5台";
        for (var r = 0; r < 5; r++)
        {
            var row = r < rows.Length ? rows[r] : null;
            var values = row == null
                ? new[] { "—", "—", "—", "—", "—", "—", "—", "—" }
                : new[]
                {
                    $"AGV {row.Id}", AgvPerformanceMetrics.FormatP95(row.Sim?.IntervalP95),
                    AgvPerformanceMetrics.FormatP95(row.Sim?.StepP95),
                    AgvPerformanceMetrics.FormatP95(row.Sim?.CommandP95), Maybe(row.Sim?.Pending), Ms(row.Mqtt?.SendMs),
                    Ms(row.Mqtt?.CriticalWaitMs), row.Risk
                };
            for (var c = 0; c < values.Length; c++)
            {
                _table[r, c].Text = values[c];
                _table[r, c].Foreground = c == 7 && row != null
                    ? (row.Risk == "未触发阈值" ? Green : row.Mqtt?.Overflow > 0 ? Red : Amber)
                    : Ink;
            }
        }
    }

    // 溢出桶以1000ms下限绘制；数字卡片仍明确显示 >1000ms。
    private static double? PlotP95(int? bound) => bound.HasValue ? Math.Min(1000, bound.Value) : null;
    private static string Rate(double? value) => value.HasValue ? value.Value.ToString("N0") : "—";
    private static string Ms(double? value) => value.HasValue ? value.Value.ToString("F2") + " ms" : "—";
    private static string Maybe(long? value) => value.HasValue ? value.Value.ToString("N0") : "—";

    private static string Age(AgvPerformanceMetrics.Sample? value) =>
        value == null ? "无新样本" : $"{value.AgeSeconds:F0}s前";

    private static Brush BrushOf(int rgb)
    {
        var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        b.Freeze();
        return b;
    }

    private static TextBlock Text(string text, double size, Brush color, bool bold = false) => new TextBlock
    {
        Text = text, FontSize = size, Foreground = color, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };

    private static TextBlock TableText(string text, bool bold) => Text(text, 11.5, bold ? Ink : Muted, bold);

    private static void Put(Grid grid, UIElement child, int row, int col)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, col);
        grid.Children.Add(child);
    }

    private static Border Card(UIElement child, double padding = 10) => new Border
    {
        Child = child, Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(11), Padding = new Thickness(padding), Margin = new Thickness(4)
    };

    private static Border IconTile(string geometry, Brush color, double size)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geometry), Stroke = color, StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Stretch = Stretch.Uniform,
            Width = size * .55, Height = size * .55
        };
        return new Border
        {
            Width = size, Height = size, Background = Pale, CornerRadius = new CornerRadius(8), Child = path,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static StackPanel SectionTitle(string title, string geometry, Brush color)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        s.Children.Add(IconTile(geometry, color, 25));
        var t = Text(title, 13.5, Ink, true);
        t.Margin = new Thickness(7, 0, 0, 0);
        s.Children.Add(t);
        return s;
    }

    private sealed class MetricCard
    {
        public Border Element { get; }
        private readonly TextBlock _value, _detail;

        public MetricCard(string label, string icon, Brush color)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(25) });
            g.RowDefinitions.Add(new RowDefinition());
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(19) });
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(IconTile(icon, color, 25));
            var name = Text(label, 12, Muted, true);
            name.Margin = new Thickness(6, 0, 0, 0);
            header.Children.Add(name);
            _value = Text("—", 24, color, true);
            _detail = Text("等待采样", 10.5, Muted);
            Put(g, header, 0, 0);
            Put(g, _value, 1, 0);
            Put(g, _detail, 2, 0);
            Element = Card(g, 9);
        }

        public void Set(string value, string detail, Brush color)
        {
            _value.Text = value;
            _detail.Text = detail;
            _value.Foreground = color;
        }
    }

    private sealed class StatusBar
    {
        public Grid Element { get; }
        private readonly TextBlock _value;
        private readonly Border _fill;
        private readonly ColumnDefinition _filled = new(), _empty = new();

        public StatusBar(string label, Brush color)
        {
            Element = new Grid { Height = 26 };
            Element.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(145) });
            Element.ColumnDefinitions.Add(new ColumnDefinition());
            Element.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            var t = Text(label, 11, Muted);
            Put(Element, t, 0, 0);
            var track = new Grid
                { Height = 7, VerticalAlignment = VerticalAlignment.Center, Background = Pale, ClipToBounds = true };
            track.ColumnDefinitions.Add(_filled);
            track.ColumnDefinitions.Add(_empty);
            _fill = new Border { Background = color, CornerRadius = new CornerRadius(4) };
            Put(track, _fill, 0, 0);
            Put(Element, track, 0, 1);
            _value = Text("—", 12, color, true);
            _value.TextAlignment = TextAlignment.Right;
            Put(Element, _value, 0, 2);
        }

        public void Set(int count, int total)
        {
            var part = total > 0 ? Math.Max(0, Math.Min(1, count / (double)total)) : 0;
            _filled.Width = new GridLength(part, GridUnitType.Star);
            _empty.Width = new GridLength(1 - part, GridUnitType.Star);
            _fill.Visibility = part > 0 ? Visibility.Visible : Visibility.Collapsed;
            _value.Text = count.ToString();
        }
    }

    // 自绘趋势：每个序列只存最近60秒的实际样本；不插值/填补无样本时间段。
    private sealed class TrendChart : FrameworkElement
    {
        private sealed class PointSample
        {
            public long Tick;
            public double? A, B;
        }

        private readonly List<PointSample> _samples = [];
        private readonly string _title, _nameA;
        private readonly string? _nameB;
        private readonly Brush _a, _b;
        private readonly double _minimumMax, _gapSeconds;
        private readonly bool _fixed;
        private readonly TextBlock _latest;
        public Border Element { get; }

        public TrendChart(string title, string nameA, Brush a, string? nameB, Brush b, double minimumMax, bool fixedMax,
            double gapSeconds)
        {
            _title = title;
            _nameA = nameA;
            _nameB = nameB;
            _a = a;
            _b = b;
            _minimumMax = minimumMax;
            _fixed = fixedMax;
            _gapSeconds = gapSeconds;
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(23) });
            g.RowDefinitions.Add(new RowDefinition());
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Put(header, Text(_title, 11.5, Ink, true), 0, 0);
            _latest = Text("—", 12, a, true);
            Put(header, _latest, 0, 1);
            Put(g, header, 0, 0);
            Put(g, this, 1, 0);
            Element = Card(g, 8);
        }

        public void Add(long tick, double? a, double? b)
        {
            if (_samples.Count == 0 || tick > _samples[_samples.Count - 1].Tick)
                _samples.Add(new PointSample { Tick = tick, A = a, B = b });
        }

        public void SetLatest(string text)
        {
            _latest.Text = text;
            var cutoff = Stopwatch.GetTimestamp() - 60L * Stopwatch.Frequency;
            _samples.RemoveAll(p => p.Tick < cutoff);
            InvalidateVisual();
        }

        private static void DrawText(DrawingContext dc, string text, Point position, Brush color, double dpi,
            double size = 10)
        {
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), size, color, dpi);
            dc.DrawText(ft, position);
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var w = ActualWidth;
            var h = ActualHeight;
            if (w < 80 || h < 45) return;
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var plot = new Rect(39, 4, Math.Max(1, w - 47), Math.Max(1, h - 34));
            var upper = _minimumMax;
            if (!_fixed)
            {
                foreach (var s in _samples) upper = Math.Max(upper, Math.Max(s.A ?? 0, s.B ?? 0));
                var power = Math.Pow(10, Math.Floor(Math.Log10(upper)));
                upper = Math.Ceiling(upper / power) * power;
            }

            var now = Stopwatch.GetTimestamp();
            var from = now - 60L * Stopwatch.Frequency;
            var gridPen = new Pen(Line, 1);
            gridPen.Freeze();
            for (var i = 0; i < 3; i++)
            {
                var y = plot.Y + i * plot.Height / 2;
                dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                DrawText(dc, (upper * (2 - i) / 2).ToString("0.#"), new Point(0, y - 5), Muted, dpi);
            }

            DrawText(dc, "-60s", new Point(plot.Left, plot.Bottom + 1), Muted, dpi);
            DrawText(dc, "现在", new Point(plot.Right - 21, plot.Bottom + 1), Muted, dpi);
            dc.PushClip(new RectangleGeometry(plot));
            DrawSeries(dc, plot, from, now, upper, false, _a);
            if (_nameB != null) DrawSeries(dc, plot, from, now, upper, true, _b);
            dc.Pop();
            dc.DrawEllipse(_a, null, new Point(44, h - 7), 3, 3);
            DrawText(dc, _nameA, new Point(51, h - 14), Muted, dpi);
            if (_nameB != null)
            {
                dc.DrawEllipse(_b, null, new Point(125, h - 7), 3, 3);
                DrawText(dc, _nameB, new Point(132, h - 14), Muted, dpi);
            }

            if (!_samples.Any(s => s.A.HasValue || s.B.HasValue))
                DrawText(dc, "等待采样", new Point(plot.Left + 8, plot.Top + 8), Muted, dpi);
        }

        private void DrawSeries(DrawingContext dc, Rect plot, long from, long now, double upper, bool second,
            Brush color)
        {
            var pen = new Pen(color, 1.8);
            pen.Freeze();
            Point? previous = null;
            long previousTick = 0;
            foreach (var sample in _samples)
            {
                var value = second ? sample.B : sample.A;
                if (!value.HasValue || sample.Tick < from || sample.Tick > now)
                {
                    previous = null;
                    continue;
                }

                var point = new Point(plot.Left + (sample.Tick - from) / (60.0 * Stopwatch.Frequency) * plot.Width,
                    plot.Bottom - Math.Max(0, Math.Min(1, value.Value / upper)) * plot.Height);
                if (previous.HasValue && (sample.Tick - previousTick) / (double)Stopwatch.Frequency <= _gapSeconds)
                    dc.DrawLine(pen, previous.Value, point);
                dc.DrawEllipse(color, null, point, 1.8, 1.8);
                previous = point;
                previousTick = sample.Tick;
            }
        }
    }
}