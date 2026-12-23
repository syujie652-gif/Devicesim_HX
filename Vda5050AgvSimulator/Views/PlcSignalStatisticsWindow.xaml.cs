#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Newtonsoft.Json;
using Vda5050AgvSimulator.Services.Plc;

namespace Vda5050AgvSimulator.Views;

public partial class PlcSignalStatisticsWindow : Window
{
    private readonly PlcSignalStatisticsService _service = PlcSignalStatisticsService.Instance;
    private readonly DispatcherTimer _timer;
    private readonly ObservableCollection<StationRow> _stations = new();
    private readonly ObservableCollection<SummaryRow> _summaries = new();
    private readonly Dictionary<string, StationRow> _stationMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SummaryRow> _summaryMap = new(StringComparer.Ordinal);
    private List<PlcSignalStatisticsRow> _snapshot = new();
    private List<PlcSignalStatisticsRow> _filtered = new();
    private long _version = -1;
    private bool _ready, _updating;
    private string _lastStorageError;
    private string _lastRunningKey;
    private readonly ICollectionView _stationView, _summaryView;

    private static readonly string PreferencesPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vda5050AgvSimulator",
        "plc_signal_statistics_view.json");

    private sealed class ViewPreferences
    {
        public string Plc { get; set; }
        public string Db { get; set; }
        public string Signal { get; set; }
        public string Search { get; set; }
        public bool Heartbeat { get; set; }
        public bool Running { get; set; }
        public bool Details { get; set; } // 兼容旧版配置
        public int? DisplayModeIndex { get; set; }
        public int Tab { get; set; }
        public string ProcessRule { get; set; }
        public int? AnalysisSampleLimit { get; set; }
    }

    private void RestorePreferences()
    {
        try
        {
            if (!System.IO.File.Exists(PreferencesPath)) return;
            var p = JsonConvert.DeserializeObject<ViewPreferences>(System.IO.File.ReadAllText(PreferencesPath));
            if (p == null) return;
            HeartbeatFilter.IsChecked = p.Heartbeat;
            RunningFilter.IsChecked = p.Running;
            DisplayMode.SelectedIndex =
                p.DisplayModeIndex.HasValue && p.DisplayModeIndex.Value >= 0 && p.DisplayModeIndex.Value <= 3
                    ? p.DisplayModeIndex.Value
                    : (p.Details ? 3 : 1);
            SearchBox.Text = p.Search ?? "";
            RefreshData(true);
            if (PlcFilter.Items.Cast<Choice>().Any(x => x.Key == p.Plc)) PlcFilter.SelectedValue = p.Plc;
            if (DbFilter.Items.Cast<Choice>().Any(x => x.Key == p.Db)) DbFilter.SelectedValue = p.Db;
            if (SignalFilter.Items.Cast<Choice>().Any(x => x.Key == p.Signal)) SignalFilter.SelectedValue = p.Signal;
            if (p.AnalysisSampleLimit.HasValue)
            {
                var sampleChoice = AnalysisSampleWindow.Items.Cast<ComboBoxItem>()
                    .FirstOrDefault(x =>
                        x.Tag?.ToString() == p.AnalysisSampleLimit.Value.ToString(CultureInfo.InvariantCulture));
                if (sampleChoice != null) AnalysisSampleWindow.SelectedItem = sampleChoice;
            }

            if (p.Tab == 5) RulesTab.IsChecked = true;
            else if (p.Tab == 1) SummaryTab.IsChecked = true;
            else if (p.Tab == 2) RankTab.IsChecked = true;
            else if (p.Tab == 3 || p.Tab == 4)
            {
                if (p.Tab == 4) ProcessAnalysisTab.IsChecked = true;
                else ProcessTab.IsChecked = true;
                RefreshProcesses();
                if (p.ProcessRule != null && ProcessRuleFilter.Items.Cast<Choice>().Any(x => x.Key == p.ProcessRule))
                    ProcessRuleFilter.SelectedValue = p.ProcessRule;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("PLC统计看板配置读取失败：" + ex.Message);
        }
    }

    private void SavePreferences()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PreferencesPath));
            var p = new ViewPreferences
            {
                Plc = SelectedKey(PlcFilter), Db = SelectedKey(DbFilter), Signal = SelectedKey(SignalFilter),
                Search = SearchBox.Text,
                Heartbeat = HeartbeatFilter.IsChecked == true, Running = RunningFilter.IsChecked == true,
                Details = DisplayMode.SelectedIndex == 3, DisplayModeIndex = DisplayMode.SelectedIndex,
                Tab = RulesTab.IsChecked == true ? 5 : IsProcessAnalysisTab ? 4 :
                    IsProcessTab ? 3 :
                    SummaryTab.IsChecked == true ? 1 :
                    RankTab.IsChecked == true ? 2 : 0,
                ProcessRule = _processFilterInitialized ? SelectedKey(ProcessRuleFilter) : null,
                AnalysisSampleLimit = SelectedAnalysisSampleLimit()
            };
            System.IO.File.WriteAllText(PreferencesPath, JsonConvert.SerializeObject(p));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine("PLC统计看板配置保存失败：" + ex.Message);
        }
    }

    public PlcSignalStatisticsWindow()
    {
        InitializeComponent();
        _stationView = CollectionViewSource.GetDefaultView(_stations);
        _summaryView = CollectionViewSource.GetDefaultView(_summaries);
        StationGrid.ItemsSource = _stationView;
        SummaryGrid.ItemsSource = _summaryView;
        ProcessGrid.ItemsSource = _processRows;
        ApplyDefaultSort();
        _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) =>
        {
            if (RulesTab.IsChecked == true)
            {
                StatusText.Text = PlcVirtualServerService.Instance.IsRunning ? "运行中" : "无运行设备";
                return;
            }
            RefreshData(false);
            RefreshProcesses();
        };
        Loaded += (_, _) =>
        {
            _ready = true;
            PinButton.Content = Topmost ? "取消置顶" : "置顶";
            RefreshData(true);
            RestorePreferences();
            ApplyDisplayMode();
            RefreshData(true);
            RefreshProcesses();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            SavePreferences();
            _ready = false;
            _timer.Stop();
        };
    }

    private void RefreshData(bool force)
    {
        if (!_ready || _updating) return;
        string storageError = _service.StorageError;
        long currentVersion = _service.Version;
        var runningKey = string.Join(",", _snapshot.Where(r => r.Active).Select(r => r.PlcId).Distinct()
            .OrderBy(id => id)
            .Where(id => PlcVirtualServerService.Instance.IsPlcRunning(id)));
        if (!force && currentVersion == _version && storageError == _lastStorageError && runningKey == _lastRunningKey)
        {
            if (IsDurationMode && SummaryTab.IsChecked != true)
                foreach (var row in _stations)
                    row.RefreshCurrentDuration();
            UpdateText.Text = "更新 " + DateTime.Now.ToString("HH:mm:ss") + " · 500ms";
            return;
        }

        _updating = true;
        try
        {
            if (currentVersion != _version) _snapshot = _service.Snapshot(out _version);
            _lastStorageError = storageError;
            // 当前运行状态取实际服务，而不是仅取历史记录。
            var runningIds = new HashSet<int>(_snapshot.Where(r => r.Active).Select(r => r.PlcId)
                .Distinct().Where(id => PlcVirtualServerService.Instance.IsPlcRunning(id)));
            _lastRunningKey = string.Join(",", runningIds.OrderBy(id => id));
            var active = _snapshot.Where(r => r.Active && runningIds.Contains(r.PlcId)).ToList();
            PlcCount.Text = active.Select(r => r.PlcId).Distinct().Count().ToString("N0");
            DbCount.Text = active.Select(r => (r.PlcId, r.DbNumber)).Distinct().Count().ToString("N0");
            ReachedCount.Text = Total("ReachedPosition").ToString("N0");
            EnterCount.Text = Total("EnterRequest").ToString("N0");
            AllowedCount.Text = Total("EnterAllowed").ToString("N0");
            LeaveCount.Text = Total("LeaveRequest").ToString("N0");
            StatusText.Text = active.Count == 0 ? "无运行设备" : "统计中";
            var available = _snapshot.Where(r =>
                (RunningFilter.IsChecked != true || (r.Active && runningIds.Contains(r.PlcId))) &&
                (IsProcessTab || HeartbeatFilter.IsChecked == true || !IsHeartbeat(r))).ToList();
            SyncChoices(PlcFilter, "全部 PLC", available.GroupBy(r => r.PlcId).OrderBy(g => g.Key)
                .Select(g => new Choice(g.Key.ToString(CultureInfo.InvariantCulture),
                    $"{NameOr(g.First().PlcName, "PLC-" + g.Key)} · ID {g.Key}")));
            string plcKey = SelectedKey(PlcFilter);
            var plcRows = available.Where(r => plcKey == "" || r.PlcId.ToString(CultureInfo.InvariantCulture) == plcKey)
                .ToList();
            SyncChoices(DbFilter, "全部 DB 块", plcRows.GroupBy(r => (r.PlcId, r.DbNumber, r.StationInstance)).OrderBy(g => g.Key.PlcId)
                .ThenBy(g => g.Key.DbNumber)
                .Select(g => new Choice(DbKey(g.First()),
                    $"{NameOr(g.First().PlcName, "PLC-" + g.Key.PlcId)} / {NameOr(g.First().BlockName, "DB" + g.Key.DbNumber)} · DB{g.Key.DbNumber}{(g.Any(r => r.Active) ? "" : "（历史）")}")));
            string dbKey = SelectedKey(DbFilter);
            var dbRows = plcRows.Where(r => dbKey == "" || DbKey(r) == dbKey).ToList();
            SyncChoices(SignalFilter, "全部信号", dbRows.GroupBy(SignalKey)
                .OrderBy(g => g.First().SignalName, StringComparer.CurrentCulture)
                .Select(g => new Choice(g.Key, GroupName(g.First()))));
            string signalKey = SelectedKey(SignalFilter);
            string search = SearchBox.Text.Trim();
            _filtered = dbRows.Where(r => (signalKey == "" || SignalKey(r) == signalKey) && Matches(r, search))
                .ToList();
            if (!IsProcessTab) UpdateTables(runningIds);
            if (!IsProcessTab)
                FooterText.Text =
                    $"显示 {_filtered.Count:N0} 条信号 · 筛选触发 {_filtered.Sum(r => r.RisingCount):N0} 次 · 顶部为全局累计" +
                    (IsDurationMode ? " · ≥ 表示从注册/清零起的观察下限 · 仅完整周期参与平均" : "") +
                    (string.IsNullOrWhiteSpace(storageError) ? " · 每10秒自动保存" : " · " + storageError);
            UpdateText.Text = "更新 " + DateTime.Now.ToString("HH:mm:ss") + " · 500ms";
        }
        finally
        {
            _updating = false;
        }
    }

    private long Total(string code) => _snapshot
        .Where(r => string.Equals(r.SignalCode, code, StringComparison.OrdinalIgnoreCase)).Sum(r => r.RisingCount);

    private static bool IsHeartbeat(PlcSignalStatisticsRow r) =>
        string.Equals(r.SignalCode, "LifeBit", StringComparison.OrdinalIgnoreCase);

    private static string DbKey(PlcSignalStatisticsRow r) => DbKey(r.PlcId, r.DbNumber, r.StationInstance);
    private static string DbKey(int plc, int db, string instance) =>
        string.IsNullOrEmpty(instance) ? $"{plc}/{db}" : $"{plc}/{db}/{instance}";

    // 同名但地址不同的协议项不能混为同一信号（例如多个请求写入码的信号）。
    private static string SignalKey(PlcSignalStatisticsRow r) => $"{r.SignalCode}/{r.ByteOffset}/{r.BitOffset}";
    private static string GroupName(PlcSignalStatisticsRow r) => $"{r.SignalName} · DBX{r.ByteOffset}.{r.BitOffset}";
    private static string NameOr(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    private static string SelectedKey(ComboBox box) => box.SelectedValue as string ?? "";

    private static bool Matches(PlcSignalStatisticsRow r, string text)
    {
        if (text.Length == 0) return true;
        var haystack = $"{r.PlcName} {r.PlcId} {r.BlockName} {r.Address} {r.SignalName} {r.SignalCode}";
        return haystack.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void SyncChoices(ComboBox box, string allLabel, IEnumerable<Choice> items)
    {
        string previous = SelectedKey(box);
        var choices = new List<Choice> { new Choice("", allLabel) };
        choices.AddRange(items);
        var old = box.ItemsSource as List<Choice>;
        if (old != null && old.Count == choices.Count &&
            old.Zip(choices, (a, b) => a.Key == b.Key && a.Label == b.Label).All(equal => equal)) return;
        box.ItemsSource = choices;
        box.SelectedValue = choices.Any(c => c.Key == previous) ? previous : "";
    }

    private void UpdateTables(HashSet<int> runningIds)
    {
        var ranked = _filtered.OrderByDescending(r => r.RisingCount).ThenBy(r => r.PlcId).ThenBy(r => r.DbNumber)
            .ThenBy(r => r.ByteOffset).ThenBy(r => r.BitOffset).ToList();
        var ranks = ranked.Select((r, i) => new { r.Key, Rank = i + 1 }).ToDictionary(x => x.Key, x => x.Rank);
        var wanted = new HashSet<string>(_filtered.Select(r => r.Key));
        bool stationChanged = false;
        // 保持数据行对象，避免定时器每次重置 ItemsSource、滚动位置和多选状态。
        foreach (var key in _stationMap.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            _stations.Remove(_stationMap[key]);
            _stationMap.Remove(key);
            stationChanged = true;
        }

        foreach (var row in _filtered)
        {
            if (!_stationMap.TryGetValue(row.Key, out var viewRow))
            {
                viewRow = new StationRow(row, runningIds.Contains(row.PlcId), ranks[row.Key],
                    DisplayMode.SelectedIndex == 2);
                _stationMap.Add(row.Key, viewRow);
                _stations.Add(viewRow);
                stationChanged = true;
            }
            else
                stationChanged |= viewRow.Update(row, runningIds.Contains(row.PlcId), ranks[row.Key],
                    DisplayMode.SelectedIndex == 2);
        }

        if (stationChanged && _stationView.SortDescriptions.Count > 0) _stationView.Refresh();
        if (IsDurationMode && SummaryTab.IsChecked != true)
            foreach (var row in _stations)
                row.RefreshCurrentDuration();
        var groups = _filtered.GroupBy(SignalKey).ToList();
        var wantedGroups = new HashSet<string>(groups.Select(g => g.Key));
        bool summaryChanged = false;
        foreach (var key in _summaryMap.Keys.Where(k => !wantedGroups.Contains(k)).ToList())
        {
            _summaries.Remove(_summaryMap[key]);
            _summaryMap.Remove(key);
            summaryChanged = true;
        }

        foreach (var group in groups)
        {
            var data = group.ToList();
            if (!_summaryMap.TryGetValue(group.Key, out var viewRow))
            {
                viewRow = new SummaryRow(group.Key);
                _summaryMap.Add(group.Key, viewRow);
                _summaries.Add(viewRow);
                summaryChanged = true;
            }

            summaryChanged |= viewRow.Update(data, runningIds, DisplayMode.SelectedIndex == 2);
        }

        if (summaryChanged && _summaryView.SortDescriptions.Count > 0) _summaryView.Refresh();
    }

    private void ApplyDefaultSort()
    {
        using (_stationView.DeferRefresh())
        {
            _stationView.SortDescriptions.Clear();
            if (RankTab.IsChecked == true)
                _stationView.SortDescriptions.Add(new SortDescription(nameof(StationRow.Rank),
                    ListSortDirection.Ascending));
            else
            {
                _stationView.SortDescriptions.Add(new SortDescription(nameof(StationRow.PlcId),
                    ListSortDirection.Ascending));
                _stationView.SortDescriptions.Add(new SortDescription(nameof(StationRow.DbNumber),
                    ListSortDirection.Ascending));
                _stationView.SortDescriptions.Add(new SortDescription(nameof(StationRow.ByteOffset),
                    ListSortDirection.Ascending));
                _stationView.SortDescriptions.Add(new SortDescription(nameof(StationRow.BitOffset),
                    ListSortDirection.Ascending));
            }
        }

        using (_summaryView.DeferRefresh())
        {
            _summaryView.SortDescriptions.Clear();
            _summaryView.SortDescriptions.Add(new SortDescription(nameof(SummaryRow.RisingCount),
                ListSortDirection.Descending));
            _summaryView.SortDescriptions.Add(new SortDescription(nameof(SummaryRow.Name),
                ListSortDirection.Ascending));
        }
    }

    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _updating) return;
        bool editing = RulesTab.IsChecked == true;
        RulesPage.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        MetricCards.Visibility = StatisticsActions.Visibility = StatisticsFilters.Visibility =
            StatisticsBody.Visibility = StatisticsFooter.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        PageSubtitle.Text = editing ? "配置公共信号的计时规则与工站范围" : "实时记录实际信号边沿 · 默认显示上升沿触发次数";
        if (editing)
        {
            OpenRulePage();
            return;
        }
        bool summary = SummaryTab.IsChecked == true;
        bool process = IsProcessTab;
        bool analysis = IsProcessAnalysisTab;
        ProcessGrid.Visibility = process && !analysis ? Visibility.Visible : Visibility.Collapsed;
        ProcessAnalysisPanel.Visibility = analysis ? Visibility.Visible : Visibility.Collapsed;
        ProcessRuleFilter.Visibility = process ? Visibility.Visible : Visibility.Collapsed;
        SignalFilter.Visibility = DisplayMode.Visibility =
            HeartbeatFilter.Visibility = process ? Visibility.Collapsed : Visibility.Visible;
        ResetSelectedButton.Visibility = analysis ? Visibility.Collapsed : Visibility.Visible;
        SummaryGrid.Visibility = summary ? Visibility.Visible : Visibility.Collapsed;
        StationGrid.Visibility = summary || process ? Visibility.Collapsed : Visibility.Visible;
        RankColumn.Visibility = RankTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        foreach (var c in StationGrid.Columns) c.SortDirection = null;
        foreach (var c in SummaryGrid.Columns) c.SortDirection = null;
        ApplyDefaultSort();
        RefreshData(true);
        RefreshProcesses();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && !_updating)
        {
            RefreshData(true);
            RefreshProcesses();
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (_ready && !_updating)
        {
            RefreshData(true);
            RefreshProcesses();
        }
    }

    private bool IsDurationMode => DisplayMode.SelectedIndex == 1 || DisplayMode.SelectedIndex == 2;

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (_ready && !_updating)
        {
            RefreshData(true);
            RefreshProcesses();
        }
    }

    private void DisplayMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updating) return;
        ApplyDisplayMode();
        RefreshData(true);
    }

    private void ApplyDisplayMode()
    {
        var interval = DisplayMode.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        var duration = IsDurationMode ? Visibility.Visible : Visibility.Collapsed;
        FallingColumn.Visibility = AverageColumn.Visibility = MinColumn.Visibility = MaxColumn.Visibility = interval;
        DurationAverageColumn.Visibility = DurationMinColumn.Visibility = DurationMaxColumn.Visibility =
            DurationLastColumn.Visibility = DurationCurrentColumn.Visibility = duration;
        SummaryDurationAverageColumn.Visibility = SummaryDurationMinColumn.Visibility =
            SummaryDurationMaxColumn.Visibility = SummaryDurationSamplesColumn.Visibility = duration;
        string level = DisplayMode.SelectedIndex == 2 ? "低" : "高";
        DurationAverageColumn.Header = SummaryDurationAverageColumn.Header = "平均" + level + "电平(s)";
        DurationCurrentColumn.Header = "当前持续(s)";
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinButton.Content = Topmost ? "取消置顶" : "置顶";
    }

    private void ResetSelected_Click(object sender, RoutedEventArgs e)
    {
        if (IsProcessAnalysisTab) return;
        if (IsProcessTab)
        {
            ResetProcessRows(ProcessGrid.SelectedItems.OfType<ProcessViewRow>().Select(r => r.Key), "选中");
            return;
        }

        List<string> keys;
        if (SummaryTab.IsChecked == true)
        {
            var groups = new HashSet<string>(SummaryGrid.SelectedItems.OfType<SummaryRow>().Select(r => r.Key));
            keys = _filtered.Where(r => groups.Contains(SignalKey(r))).Select(r => r.Key).ToList();
        }
        else keys = StationGrid.SelectedItems.OfType<StationRow>().Select(r => r.Key).ToList();

        ConfirmReset(keys, "选中信号");
    }

    private void ResetFiltered_Click(object sender, RoutedEventArgs e)
    {
        if (IsProcessTab) ResetProcessRows(_processFiltered.Select(r => r.Key), "当前筛选结果");
        else ConfirmReset(_filtered.Select(r => r.Key).ToList(), "当前筛选结果");
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        if (IsProcessTab)
        {
            ResetProcessRows(null, "全部");
            return;
        }

        if (MessageBox.Show(this, "清零全部历史及当前信号的统计次数、节拍、持续时间和触发时间？不会写入 PLC 或改变当前值。", "全部清零", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _service.Reset(null);
        RefreshData(true);
    }

    private void ConfirmReset(List<string> keys, string scope)
    {
        if (keys.Count == 0)
        {
            MessageBox.Show(this, "没有可清零的信号。", "提示");
            return;
        }

        if (MessageBox.Show(this, $"清零{scope}的 {keys.Count} 条统计？不会修改 PLC 信号。", "确认清零", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _service.Reset(keys);
        RefreshData(true);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (IsProcessAnalysisTab)
        {
            ExportProcessAnalysisSamples();
            return;
        }

        if (IsProcessTab)
        {
            ExportProcesses();
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "CSV 文件 (*.csv)|*.csv", FileName = $"PLC信号统计_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            AddExtension = true, DefaultExt = ".csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            // 导出筛选后点位明细，包含完整节拍字段，便于 Excel 分析。
            var lines = new List<string>
            {
                "PLC ID,PLC名称,DB编号,DB块名称,信号,地址,上升沿,下降沿,当前值,最近上升沿,最近下降沿,平均间隔秒,最小间隔秒,最大间隔秒,高电平完整样本,高电平累计秒,高电平平均秒,高电平最短秒,高电平最长秒,高电平最近秒,低电平完整样本,低电平累计秒,低电平平均秒,低电平最短秒,低电平最长秒,低电平最近秒,当前持续秒,当前持续仅观察下限"
            };
            var culture = CultureInfo.InvariantCulture;
            foreach (var r in _filtered.OrderBy(r => r.PlcId).ThenBy(r => r.DbNumber).ThenBy(r => r.ByteOffset)
                         .ThenBy(r => r.BitOffset))
                lines.Add(string.Join(",", new[]
                {
                    r.PlcId.ToString(culture), Csv(r.PlcName), r.DbNumber.ToString(culture), Csv(r.BlockName),
                    Csv(r.SignalName), Csv(r.Address), r.RisingCount.ToString(culture),
                    r.FallingCount.ToString(culture), r.CurrentValue.HasValue ? (r.CurrentValue.Value ? "1" : "0") : "",
                    Csv(FormatFullTime(r.LastRiseUtc)), Csv(FormatFullTime(r.LastFallUtc)),
                    r.AverageIntervalSeconds?.ToString("F3", culture) ?? "",
                    r.MinIntervalSeconds?.ToString("F3", culture) ?? "",
                    r.MaxIntervalSeconds?.ToString("F3", culture) ?? "",
                    r.HighDurationCount.ToString(culture), r.HighDurationSumSeconds.ToString("F3", culture),
                    r.AverageHighDurationSeconds?.ToString("F3", culture) ?? "",
                    r.MinHighDurationSeconds?.ToString("F3", culture) ?? "",
                    r.MaxHighDurationSeconds?.ToString("F3", culture) ?? "",
                    r.LastHighDurationSeconds?.ToString("F3", culture) ?? "",
                    r.LowDurationCount.ToString(culture), r.LowDurationSumSeconds.ToString("F3", culture),
                    r.AverageLowDurationSeconds?.ToString("F3", culture) ?? "",
                    r.MinLowDurationSeconds?.ToString("F3", culture) ?? "",
                    r.MaxLowDurationSeconds?.ToString("F3", culture) ?? "",
                    r.LastLowDurationSeconds?.ToString("F3", culture) ?? "",
                    r.Active && PlcVirtualServerService.Instance.IsPlcRunning(r.PlcId)
                        ? r.CurrentDurationSeconds?.ToString("F3", culture) ?? ""
                        : "",
                    r.Active && r.CurrentDurationSeconds.HasValue &&
                    PlcVirtualServerService.Instance.IsPlcRunning(r.PlcId)
                        ? (r.CurrentDurationIsPartial ? "1" : "0")
                        : ""
                }));
            System.IO.File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
            MessageBox.Show(this, $"已导出 {lines.Count - 1} 条信号。", "导出成功");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool IsProcessTab => ProcessTab.IsChecked == true || IsProcessAnalysisTab;
    private bool IsProcessAnalysisTab => ProcessAnalysisTab.IsChecked == true;
    private readonly ObservableCollection<ProcessViewRow> _processRows = new();
    private readonly Dictionary<string, ProcessViewRow> _processMap = new(StringComparer.Ordinal);
    private List<PlcProcessStatisticsRow> _processFiltered = new();
    private bool _processUpdating, _processFilterInitialized;
    private long _lastAnalysisEngineVersion = -1;
    private string _lastAnalysisFilterKey;
    private string _analysisCacheKey;
    private List<AnalysisSampleRecord> _analysisSamples = new();
    private AnalysisStatistics _analysisStatistics;

    private sealed class AnalysisSampleRecord
    {
        public string Match { get; set; }
        public int PlcId { get; set; }
        public string PlcName { get; set; }
        public int DbNumber { get; set; }
        public string BlockName { get; set; }
        public string RuleName { get; set; }
        public double Seconds { get; set; }
        public DateTime EndUtc { get; set; }
    }

    private sealed class AnalysisStatistics
    {
        public int Count { get; set; }
        public double Mean { get; set; }
        public double? StandardDeviation { get; set; }
        public double? CoefficientOfVariation { get; set; }
        public double Min { get; set; }
        public double Max { get; set; }
        public double P50 { get; set; }
        public double P90 { get; set; }
        public double P95 { get; set; }
        public double P99 { get; set; }
        public double? Skewness { get; set; }
        public double? JarqueBeraPValue { get; set; }
        public string NormalityText { get; set; }
    }

    private void RefreshProcesses()
    {
        if (!_ready || !IsProcessTab || _processUpdating) return;
        _processUpdating = true;
        try
        {
            var engine = _service.Processes;
            var rules = engine.Rules(includeArchived: true);
            SyncChoices(ProcessRuleFilter, "全部流程规则", rules.Select(r => new Choice(r.Id,
                r.TimeoutSeconds == 0 ? $"{r.Name} · 无超时限制" :
                $"{r.Name} · {r.TimeoutSeconds:G} 秒{(r.ExpireOnTimeout ? "剔除" : "告警")}")));
            _processFilterInitialized = true;

            var plc = SelectedKey(PlcFilter);
            var db = SelectedKey(DbFilter);
            var rule = SelectedKey(ProcessRuleFilter);
            var search = SearchBox.Text.Trim();
            long engineVersion = engine.Version;
            string analysisFilterKey = plc + "|" + db + "|" + rule + "|" + search + "|" +
                                       (RunningFilter.IsChecked == true ? _lastRunningKey : "*") + "|" +
                                       SelectedAnalysisSampleLimit();
            if (IsProcessAnalysisTab && engineVersion == _lastAnalysisEngineVersion &&
                string.Equals(analysisFilterKey, _lastAnalysisFilterKey, StringComparison.Ordinal)) return;
            var running = RunningFilter.IsChecked == true
                ? new HashSet<int>(_snapshot.Where(r => r.Active).Select(r => r.PlcId).Distinct()
                    .Where(PlcVirtualServerService.Instance.IsPlcRunning)) : null;
            _processFiltered = engine.Snapshot(IsProcessAnalysisTab, r =>
                    (plc == "" || r.PlcId.ToString(CultureInfo.InvariantCulture) == plc) &&
                    (db == "" || DbKey(r.PlcId, r.DbNumber, r.StationInstance) == db) && (rule == "" || r.RuleId == rule) &&
                    (running == null || (r.Active && running.Contains(r.PlcId))) &&
                    (search.Length == 0 ||
                     $"{r.PlcName} {r.PlcId} {r.BlockName} DB{r.DbNumber} {r.RuleName}".IndexOf(search,
                         StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(r => r.PlcId).ThenBy(r => r.DbNumber).ThenBy(r => r.RuleName).ToList();
            if (IsProcessAnalysisTab)
            {
                _lastAnalysisEngineVersion = engineVersion;
                _lastAnalysisFilterKey = analysisFilterKey;
            }

            var wanted = new HashSet<string>(_processFiltered.Select(r => r.Key));
            foreach (var key in _processMap.Keys.Where(k => !wanted.Contains(k)).ToList())
            {
                _processRows.Remove(_processMap[key]);
                _processMap.Remove(key);
            }

            foreach (var row in _processFiltered)
            {
                if (!_processMap.TryGetValue(row.Key, out var view))
                {
                    view = new ProcessViewRow(row);
                    _processMap.Add(row.Key, view);
                    _processRows.Add(view);
                }
                else view.Update(row);
            }

            FooterText.Text =
                $"显示 {_processFiltered.Count:N0} 条流程 · 完成 {_processFiltered.Sum(r => r.Completed):N0} 次 · 重叠 {_processFiltered.Sum(r => r.OverlapCount):N0} 次 · 取消 {_processFiltered.Sum(r => r.CancelledCount):N0} 次 · 剔除 {_processFiltered.Sum(r => r.Discarded):N0} 次 · 仅完整样本参与平均" +
                (string.IsNullOrWhiteSpace(engine.StorageError) ? " · 每10秒保存" : " · " + engine.StorageError);
            if (IsProcessAnalysisTab) RefreshProcessAnalysis();
        }
        finally
        {
            _processUpdating = false;
        }
    }

    private int SelectedAnalysisSampleLimit()
    {
        var item = AnalysisSampleWindow.SelectedItem as ComboBoxItem;
        return int.TryParse(item?.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
               value > 0
            ? value
            : 1000;
    }

    private List<AnalysisSampleRecord> GetAnalysisSamples()
    {
        // Merge per-station windows newest first; the selected global limit bounds allocations.
        var cursors = _processFiltered.Select(r => r.RecentSamples.NewestFirst().GetEnumerator()).ToList();
        var heads = new SortedSet<(long Sequence, long UtcTicks, int Station)>();
        void Advance(int station)
        {
            var cursor = cursors[station];
            if (cursor.MoveNext()) heads.Add((cursor.Current.Sequence, cursor.Current.EndUtc.Ticks, station));
        }
        var samples = new List<AnalysisSampleRecord>();
        try
        {
            for (int i = 0; i < cursors.Count; i++) Advance(i);
            int limit = SelectedAnalysisSampleLimit();
            while (heads.Count > 0 && samples.Count < limit)
            {
                var head = heads.Max;
                heads.Remove(head);
                var row = _processFiltered[head.Station];
                var sample = cursors[head.Station].Current;
                samples.Add(new AnalysisSampleRecord
                {
                    PlcId = row.PlcId, PlcName = row.PlcName, DbNumber = row.DbNumber, BlockName = row.BlockName,
                    RuleName = row.RuleName, Match = row.MatchText, Seconds = sample.Seconds, EndUtc = sample.EndUtc
                });
                Advance(head.Station);
            }
        }
        finally { foreach (var cursor in cursors) cursor.Dispose(); }
        samples.Reverse();
        return samples;
    }

    private void RefreshProcessAnalysis()
    {
        if (!IsProcessAnalysisTab) return;
        var ruleIds = _processFiltered.Select(r => r.RuleId).Distinct().ToList();
        var cacheKey = SelectedAnalysisSampleLimit().ToString(CultureInfo.InvariantCulture) + "|" +
                       string.Join(";", _processFiltered.Select(r => r.Key + ":" + r.RuleName + ":" + r.MatchText + ":" + r.Completed + ":" +
                                                                     r.DistributionSampleCount + ":" +
                                                                     r.RecentSamples.Count + ":" +
                                                                     (r.LastEndUtc.HasValue
                                                                         ? r.LastEndUtc.Value.Ticks.ToString(CultureInfo
                                                                             .InvariantCulture)
                                                                         : "0")));
        if (string.Equals(cacheKey, _analysisCacheKey, StringComparison.Ordinal)) return;
        _analysisCacheKey = cacheKey;

        if (ruleIds.Count > 1)
        {
            _analysisSamples.Clear();
            _analysisStatistics = null;
            AnalysisScopeText.Text = "当前筛选包含多个流程规则";
            SetAnalysisMetricValues(null);
            AnalysisInterpretationText.Text = "不同流程规则代表不同的开始/结束条件，耗时含义不同。请在上方选择一个具体流程规则，再进行分布分析。";
            DrawDistributionChart();
            return;
        }

        _analysisSamples = GetAnalysisSamples();
        if (_analysisSamples.Count == 0)
        {
            _analysisStatistics = null;
            long completed = _processFiltered.Sum(r => r.Completed);
            long collected = _processFiltered.Sum(r => r.DistributionSampleCount);
            int stationCount = _processFiltered.Select(r => DbKey(r.PlcId, r.DbNumber, r.StationInstance)).Distinct().Count();
            AnalysisScopeText.Text = $"筛选范围 {stationCount:N0} 个工站 · 当前窗口 0 条样本";
            SetAnalysisMetricValues(null);
            AnalysisInterpretationText.Text = completed > 0 && collected == 0
                ? $"已有历史完成 {completed:N0} 次，但旧版本没有保存逐次耗时样本，无法还原历史分布。升级后开始采集；目前累计新样本 {collected:N0} 条。"
                : "尚未采集到完整流程样本。只有成功匹配开始沿和结束沿、且未被重叠规则剔除的流程，才会进入耗时分布。";
            DrawDistributionChart();
            return;
        }

        _analysisStatistics = CalculateAnalysisStatistics(_analysisSamples);
        SetAnalysisMetricValues(_analysisStatistics);
        int stations = _processFiltered.Select(r => DbKey(r.PlcId, r.DbNumber, r.StationInstance)).Distinct().Count();
        string ruleName = _processFiltered.Select(r => r.RuleName).FirstOrDefault() ?? "流程";
        AnalysisScopeText.Text = $"{ruleName} · {_processFiltered.FirstOrDefault()?.MatchText} · 合并 {stations:N0} 个工站 · 最近 {_analysisSamples.Count:N0} 条样本";
        var cumulative = CombineLifetimeMoments(_processFiltered);
        string cumulativeText = cumulative.Count > 0
            ? $"升级后累计采集 {cumulative.Count:N0} 次，累计均值 {cumulative.Mean:F2}s，累计标准差 {(cumulative.Count > 1 ? Math.Sqrt(cumulative.M2 / (cumulative.Count - 1)).ToString("F2", CultureInfo.InvariantCulture) : "—")}s。"
            : "升级后累计样本尚未形成。";
        string multiStationText = stations > 1
            ? " 当前合并了多个工站，工站间节拍差异可能造成多峰分布；建议逐个选择 PLC/DB 比较。"
            : " 当前为单工站样本。";
        AnalysisInterpretationText.Text =
            $"最小 {_analysisStatistics.Min:F2}s · 最大 {_analysisStatistics.Max:F2}s · 偏度 {(_analysisStatistics.Skewness.HasValue ? _analysisStatistics.Skewness.Value.ToString("F3", CultureInfo.InvariantCulture) : "—")}。{_analysisStatistics.NormalityText} {cumulativeText}{multiStationText}正态曲线仅作拟合参考，不代表流程耗时必然服从正态分布。";
        DrawDistributionChart();
    }

    private static (long Count, double Mean, double M2) CombineLifetimeMoments(
        IEnumerable<PlcProcessStatisticsRow> rows)
    {
        long count = 0;
        double mean = 0;
        double m2 = 0;
        foreach (var row in rows)
        {
            long n = row.DistributionSampleCount;
            if (n <= 0) continue;
            if (count == 0)
            {
                count = n;
                mean = row.DistributionMeanSeconds;
                m2 = row.DistributionM2Seconds;
                continue;
            }

            long combined = count + n;
            double delta = row.DistributionMeanSeconds - mean;
            m2 += row.DistributionM2Seconds + delta * delta * count * n / combined;
            mean += delta * n / combined;
            count = combined;
        }

        return (count, mean, m2);
    }

    private static AnalysisStatistics CalculateAnalysisStatistics(List<AnalysisSampleRecord> records)
    {
        var values = records.Select(r => r.Seconds).Where(v => !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0)
            .OrderBy(v => v).ToArray();
        int n = values.Length;
        if (n == 0) return null;
        double mean = values.Average();
        double sumSquares = values.Sum(v => (v - mean) * (v - mean));
        double? standardDeviation = n > 1 ? (double?)Math.Sqrt(sumSquares / (n - 1)) : null;
        double? cv = standardDeviation.HasValue && Math.Abs(mean) > 1e-12
            ? (double?)(standardDeviation.Value / Math.Abs(mean) * 100.0)
            : null;
        double? skewness = null;
        double? jbPValue = null;
        string normality;
        if (n >= 3 && sumSquares > 1e-18)
        {
            double m2 = sumSquares / n;
            double m3 = values.Sum(v => Math.Pow(v - mean, 3)) / n;
            double m4 = values.Sum(v => Math.Pow(v - mean, 4)) / n;
            double skew = m3 / Math.Pow(m2, 1.5);
            double excessKurtosis = m4 / (m2 * m2) - 3.0;
            skewness = skew;
            double jb = n / 6.0 * (skew * skew + excessKurtosis * excessKurtosis / 4.0);
            jbPValue = Math.Exp(-jb / 2.0); // chi-square(2) 的渐近右尾概率
            normality = $"JB 渐近参考 p={jbPValue.Value:F3}（n={n}）。此窗口仅描述公共事件样本的形状，小样本或相关周期不作显著性判定。";
        }
        else normality = n < 30 ? "样本不足 30 条，暂不进行正态性判断。" : "样本波动过小，无法进行有效正态拟合。";

        return new AnalysisStatistics
        {
            Count = n, Mean = mean, StandardDeviation = standardDeviation, CoefficientOfVariation = cv,
            Min = values[0], Max = values[n - 1], P50 = Percentile(values, 0.50),
            P90 = Percentile(values, 0.90), P95 = Percentile(values, 0.95), P99 = Percentile(values, 0.99),
            Skewness = skewness, JarqueBeraPValue = jbPValue, NormalityText = normality
        };
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted == null || sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        double position = (sorted.Length - 1) * percentile;
        int lower = (int)Math.Floor(position);
        int upper = (int)Math.Ceiling(position);
        if (lower == upper) return sorted[lower];
        double fraction = position - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
    }

    private void SetAnalysisMetricValues(AnalysisStatistics stats)
    {
        AnalysisSampleCountText.Text = stats?.Count.ToString("N0") ?? "0";
        AnalysisMeanText.Text = stats?.Mean.ToString("F2") ?? "—";
        AnalysisStdDevText.Text = stats?.StandardDeviation?.ToString("F2") ?? "—";
        AnalysisCvText.Text = stats != null && stats.CoefficientOfVariation.HasValue
            ? stats.CoefficientOfVariation.Value.ToString("F2") + "%"
            : "—";
        AnalysisP50Text.Text = stats?.P50.ToString("F2") ?? "—";
        AnalysisP90Text.Text = stats?.P90.ToString("F2") ?? "—";
        AnalysisP95Text.Text = stats?.P95.ToString("F2") ?? "—";
        AnalysisP99Text.Text = stats?.P99.ToString("F2") ?? "—";
    }

    private void AnalysisSampleWindow_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && IsProcessAnalysisTab)
        {
            _analysisCacheKey = null;
            RefreshProcesses();
        }
    }

    private void DistributionChart_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawDistributionChart();
    }

    private static void AddChartText(Canvas canvas, string text, double x, double y, double fontSize, Brush brush,
        TextAlignment alignment = TextAlignment.Left)
    {
        var label = new TextBlock { Text = text, FontSize = fontSize, Foreground = brush, TextAlignment = alignment };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        canvas.Children.Add(label);
    }

    private static void AddChartLine(Canvas canvas, double x1, double y1, double x2, double y2, Brush brush,
        double thickness = 1, DoubleCollection dash = null)
    {
        var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = thickness };
        if (dash != null) line.StrokeDashArray = dash;
        canvas.Children.Add(line);
    }

    // Standard normal CDF (Abramowitz & Stegun 26.2.17).
    private static double NormalCdf(double z)
    {
        double t = 1 / (1 + 0.2316419 * Math.Abs(z));
        double polynomial = t * (0.319381530 + t * (-0.356563782 +
            t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
        double tail = Math.Exp(-0.5 * z * z) * polynomial / Math.Sqrt(2 * Math.PI);
        return z < 0 ? tail : 1 - tail;
    }

    private void DrawDistributionChart()
    {
        if (DistributionChart == null) return;
        DistributionChart.Children.Clear();
        double width = DistributionChart.ActualWidth;
        double height = DistributionChart.ActualHeight;
        if (width < 220 || height < 140) return;
        if (_analysisStatistics == null || _analysisSamples.Count == 0)
        {
            AddChartText(DistributionChart, "暂无可分析的完整流程样本", Math.Max(12, width / 2 - 90), height / 2 - 8, 13,
                Brushes.SlateGray);
            return;
        }

        var stats = _analysisStatistics;
        double left = 52, right = 18, top = 18, bottom = 42;
        double plotWidth = width - left - right;
        double plotHeight = height - top - bottom;
        if (plotWidth <= 20 || plotHeight <= 20) return;
        double min = stats.Min, max = stats.Max;
        if (max - min < 1e-9)
        {
            min -= 0.5;
            max += 0.5;
        }
        else
        {
            double pad = (max - min) * 0.04;
            min -= pad;
            max += pad;
        }

        int binCount = Math.Max(6, Math.Min(20, (int)Math.Ceiling(1 + 3.322 * Math.Log10(stats.Count))));
        double binWidth = (max - min) / binCount;
        var counts = new int[binCount];
        foreach (var sample in _analysisSamples)
        {
            int index = (int)((sample.Seconds - min) / binWidth);
            if (index < 0) index = 0;
            if (index >= binCount) index = binCount - 1;
            counts[index]++;
        }

        double sigma = stats.StandardDeviation ?? 0;
        var expectedCounts = new double[binCount];
        if (sigma > 1e-12)
            for (int i = 0; i < binCount; i++)
            {
                double lower = (min + i * binWidth - stats.Mean) / sigma;
                double upper = (min + (i + 1) * binWidth - stats.Mean) / sigma;
                expectedCounts[i] = stats.Count * Math.Max(0, NormalCdf(upper) - NormalCdf(lower));
            }
        double maxY = Math.Max(counts.Max(), expectedCounts.Max()) * 1.18;
        if (maxY < 1) maxY = 1;

        // 横向网格与纵轴刻度。
        for (int i = 0; i <= 4; i++)
        {
            double value = maxY * i / 4.0;
            double y = top + plotHeight - value / maxY * plotHeight;
            AddChartLine(DistributionChart, left, y, left + plotWidth, y,
                new SolidColorBrush(Color.FromRgb(232, 237, 244)), 1);
            AddChartText(DistributionChart, Math.Round(value).ToString("0"), 7, y - 8, 10, Brushes.SlateGray);
        }

        // 直方图柱。
        double slotWidth = plotWidth / binCount;
        for (int i = 0; i < binCount; i++)
        {
            double barHeight = counts[i] / maxY * plotHeight;
            var bar = new Rectangle
            {
                Width = Math.Max(1, slotWidth - 2), Height = Math.Max(0, barHeight),
                Fill = new SolidColorBrush(Color.FromRgb(202, 222, 246)),
                Stroke = new SolidColorBrush(Color.FromRgb(128, 169, 219)), StrokeThickness = 0.8
            };
            Canvas.SetLeft(bar, left + i * slotWidth + 1);
            Canvas.SetTop(bar, top + plotHeight - barHeight);
            DistributionChart.Children.Add(bar);
        }

        // 正态分布拟合曲线（期望频数尺度）。
        if (sigma > 1e-12 && stats.Count > 1)
        {
            var curve = new Polyline
                { Stroke = new SolidColorBrush(Color.FromRgb(226, 119, 55)), StrokeThickness = 2.2 };
            for (int i = 0; i < binCount; i++)
            {
                double px = left + (i + 0.5) * slotWidth;
                double py = top + plotHeight - expectedCounts[i] / maxY * plotHeight;
                curve.Points.Add(new Point(px, py));
            }

            DistributionChart.Children.Add(curve);
        }

        // 均值与中位数参考线。
        double meanX = left + (stats.Mean - min) / (max - min) * plotWidth;
        AddChartLine(DistributionChart, meanX, top, meanX, top + plotHeight,
            new SolidColorBrush(Color.FromRgb(37, 99, 190)), 1.5, new DoubleCollection { 4, 3 });
        double medianX = left + (stats.P50 - min) / (max - min) * plotWidth;
        AddChartLine(DistributionChart, medianX, top, medianX, top + plotHeight,
            new SolidColorBrush(Color.FromRgb(22, 163, 74)), 1.2, new DoubleCollection { 2, 3 });

        AddChartLine(DistributionChart, left, top + plotHeight, left + plotWidth, top + plotHeight, Brushes.Gray, 1.1);
        AddChartLine(DistributionChart, left, top, left, top + plotHeight, Brushes.Gray, 1.1);
        for (int i = 0; i <= 4; i++)
        {
            double x = min + (max - min) * i / 4.0;
            double px = left + plotWidth * i / 4.0;
            AddChartText(DistributionChart, x.ToString("0.##", CultureInfo.InvariantCulture), px - 18,
                top + plotHeight + 7, 10, Brushes.SlateGray);
        }

        AddChartText(DistributionChart, "频数", 8, 1, 10, Brushes.SlateGray);
        AddChartText(DistributionChart, "耗时（秒）", left + plotWidth / 2 - 25, height - 17, 10, Brushes.SlateGray);
    }

    private void ExportProcessAnalysisSamples()
    {
        var samples = _analysisSamples;
        if (samples.Count == 0)
        {
            MessageBox.Show(this, "当前筛选范围没有可导出的完整流程样本。", "提示");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = $"PLC流程耗时样本_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            AddExtension = true,
            DefaultExt = ".csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var lines = new List<string> { "PLC ID,PLC名称,DB编号,DB块名称,流程规则,匹配口径,结束时间,耗时秒" };
            foreach (var sample in samples)
                lines.Add(string.Join(",", new[]
                {
                    sample.PlcId.ToString(CultureInfo.InvariantCulture), Csv(sample.PlcName),
                    sample.DbNumber.ToString(CultureInfo.InvariantCulture), Csv(sample.BlockName), Csv(sample.RuleName), Csv(sample.Match),
                    Csv(FormatFullTime(sample.EndUtc)), sample.Seconds.ToString("F6", CultureInfo.InvariantCulture)
                }));
            System.IO.File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
            MessageBox.Show(this, $"已导出 {samples.Count:N0} 条耗时样本。", "导出成功");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "样本导出失败：" + ex.Message, "异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ProcessFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) RefreshProcesses();
    }

    private void ResetProcessRows(IEnumerable<string> keys, string scope)
    {
        var selected = keys?.Distinct().ToList();
        if (selected != null && selected.Count == 0)
        {
            MessageBox.Show(this, "没有可清零的流程。", "提示");
            return;
        }

        if (MessageBox.Show(this, $"清零{scope}的流程统计并取消正在计时的流程？建议在工站空闲时操作。不修改PLC信号，也不清除单信号统计。", "确认清零",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _service.Processes.Reset(selected);
        RefreshProcesses();
    }

    private void ExportProcesses()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "CSV 文件 (*.csv)|*.csv", FileName = $"PLC流程统计_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            AddExtension = true, DefaultExt = ".csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var definitions = _service.Processes.Rules(includeArchived: true).ToDictionary(r => r.Id);
            string F(double? value) => value?.ToString("F3", CultureInfo.InvariantCulture) ?? "";
            var lines = new List<string>
            {
                "PLC ID,PLC名称,DB编号,DB块名称,规则,开始条件,结束条件,匹配方式,超时阈值秒,完成次数,升级后分布样本数,升级后样本均值秒,升级后样本标准差秒,历史平均秒,最短秒,最长秒,最近秒,累计秒,当前秒,待完成数,超时完成数,重叠开始数,取消计时数,剔除数,无开始结束数,状态,最近完成,等待超时,同时命中"
            };
            foreach (var r in _processFiltered)
            {
                if (!definitions.TryGetValue(r.RuleId, out var rule)) continue;
                lines.Add(string.Join(",",
                    new[]
                    {
                        r.PlcId.ToString(), Csv(r.PlcName), r.DbNumber.ToString(), Csv(r.BlockName), Csv(r.RuleName),
                        Csv(rule.StartText), Csv(rule.EndText), Csv(rule.MatchText), F(rule.TimeoutSeconds),
                        r.Completed.ToString(), r.DistributionSampleCount.ToString(),
                        F(r.DistributionSampleCount > 0 ? (double?)r.DistributionMeanSeconds : null),
                        F(r.DistributionSampleCount > 1
                            ? (double?)Math.Sqrt(r.DistributionM2Seconds / (r.DistributionSampleCount - 1))
                            : null),
                        F(r.AverageSeconds), F(r.MinSeconds), F(r.MaxSeconds), F(r.LastSeconds), F(r.TotalSeconds),
                        F(r.CurrentSeconds), r.PendingCount.ToString(), r.TimeoutCount.ToString(),
                        r.OverlapCount.ToString(), r.CancelledCount.ToString(), r.Discarded.ToString(),
                        r.UnmatchedEnds.ToString(), Csv(r.Status), Csv(FormatFullTime(r.LastEndUtc)), r.ExpiredCount.ToString(), r.SimultaneousCount.ToString()
                    }));
            }

            System.IO.File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
            MessageBox.Show(this, $"已导出 {lines.Count - 1} 条流程。", "导出成功");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "流程导出失败：" + ex.Message, "异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public sealed class ProcessViewRow : INotifyPropertyChanged
    {
        private PlcProcessStatisticsRow _row;

        public ProcessViewRow(PlcProcessStatisticsRow row)
        {
            _row = row;
        }

        public string Key => _row.Key;
        public string PlcName => NameOr(_row.PlcName, "PLC-" + _row.PlcId);
        public string BlockName => NameOr(_row.BlockName, "DB" + _row.DbNumber);
        public string DbLabel => $"DB{_row.DbNumber}";
        public string RuleName => _row.RuleName;
        public long Completed => _row.Completed;
        public long DistributionSampleCount => _row.DistributionSampleCount;
        public double? AverageSeconds => _row.AverageSeconds;
        public double? MinSeconds => _row.MinSeconds;
        public double? MaxSeconds => _row.MaxSeconds;
        public double? LastSeconds => _row.LastSeconds;
        public double? CurrentSeconds => _row.CurrentSeconds;
        public string AverageText => FormatSeconds(AverageSeconds);
        public string MinText => FormatSeconds(MinSeconds);
        public string MaxText => FormatSeconds(MaxSeconds);
        public string LastText => FormatSeconds(LastSeconds);
        public string CurrentText => FormatSeconds(CurrentSeconds);
        public long TimeoutCount => _row.TimeoutCount;
        public long ExpiredCount => _row.ExpiredCount;
        public long OverlapCount => _row.OverlapCount;
        public long CancelledCount => _row.CancelledCount;
        public long Discarded => _row.Discarded;
        public string AnomalyText => $"同时 {_row.SimultaneousCount} / 超时完成 {_row.TimeoutCount} / 重叠 {_row.OverlapCount} / 取消 {_row.CancelledCount} / 剔除 {_row.Discarded}";
        public long UnmatchedEnds => _row.UnmatchedEnds;
        public int PendingCount => _row.PendingCount;
        public string Status => _row.Status;
        public DateTime? LastEndUtc => _row.LastEndUtc;
        public string LastEndText => FormatTime(LastEndUtc);
        public event PropertyChangedEventHandler PropertyChanged;

        internal void Update(PlcProcessStatisticsRow row)
        {
            bool changed = _row.Completed != row.Completed ||
                           _row.DistributionSampleCount != row.DistributionSampleCount ||
                           _row.SimultaneousCount != row.SimultaneousCount || _row.ExpiredCount != row.ExpiredCount ||
                           _row.TimeoutCount != row.TimeoutCount || _row.OverlapCount != row.OverlapCount ||
                           _row.CancelledCount != row.CancelledCount || _row.Discarded != row.Discarded ||
                           _row.UnmatchedEnds != row.UnmatchedEnds || _row.PendingCount != row.PendingCount ||
                           _row.Status != row.Status || _row.RuleName != row.RuleName || _row.PlcName != row.PlcName ||
                           _row.BlockName != row.BlockName || _row.LastEndUtc != row.LastEndUtc ||
                           _row.CurrentSeconds != row.CurrentSeconds || _row.TotalSeconds != row.TotalSeconds ||
                           _row.MinSeconds != row.MinSeconds || _row.MaxSeconds != row.MaxSeconds ||
                           _row.LastSeconds != row.LastSeconds;
            _row = row;
            if (changed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    private readonly ObservableCollection<RuleDraft> _ruleDrafts = new();
    private readonly Dictionary<string, ScopePoints> _scopes = new(StringComparer.Ordinal);
    private List<PlcSignalStatisticsRow> _observedPoints = new();
    private ICollectionView _ruleView;
    private string _loadedRuleDefinitions;
    private bool _rulesDirty, _loadingRules, _allowRuleClose;

    private sealed class ScopePoints
    {
        internal int Length;
        internal Func<List<Choice>> Build;
        internal List<Choice> Choices;
        internal HashSet<string> Disabled = new(StringComparer.Ordinal);
    }

    private abstract class RuleField : INotifyPropertyChanged
    {
        protected RuleField(Action changed) => Changed = changed;
        protected Action Changed { get; }
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Notify([System.Runtime.CompilerServices.CallerMemberName] string property = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

        protected bool Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string property = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            Notify(property);
            Changed();
            return true;
        }
    }

    private sealed class BitDraft : RuleField
    {
        private readonly Func<string, Choice> _lookup;
        private bool _expected;
        public BitDraft(Choice point, bool expected, Func<string, Choice> lookup, Action changed) : base(changed)
        { Point = point; _expected = expected; _lookup = lookup; }

        internal Choice Point { get; private set; }
        internal void UpdateLabel(Choice point) => Point = point;
        public string Address
        {
            get => Point.Key;
            set
            {
                if (value == null || value == Address) return;
                Point = _lookup(value) ?? Choice.Signal(value, null, null);
                Notify();
                Changed();
            }
        }
        public bool Expected { get => _expected; set => Set(ref _expected, value); }
    }

    private sealed class GroupDraft : RuleField
    {
        private string _mode, _customAddress = "";
        public GroupDraft(string title, Brush accent, string mode, IEnumerable<PlcProcessStatisticsCondition> source, Action changed) : base(changed)
        {
            Title = title;
            Accent = accent;
            _mode = mode;
            foreach (var c in source)
                Conditions.Add(new BitDraft(Choice.Signal(c.Address, c.SignalCode, c.SignalName), c.ExpectedValue, Lookup, changed));
        }
        public string Title { get; }
        public Brush Accent { get; }
        public string Mode { get => _mode; set { if (value != null) Set(ref _mode, value); } }
        public string CustomAddress
        {
            get => _customAddress;
            set { _customAddress = value; Notify(); }
        }
        public ObservableCollection<BitDraft> Conditions { get; } = new();
        public IReadOnlyList<Choice> Points { get; private set; }
        private Choice Lookup(string address) => Points?.FirstOrDefault(p => p.Key == address);
        internal void SetPoints(IReadOnlyList<Choice> points)
        {
            Points = points;
            foreach (var bit in Conditions)
                if (Lookup(bit.Address) is Choice choice) bit.UpdateLabel(choice);
            Notify(nameof(Points));
        }
        internal string Summary => string.Join(Mode == "OR" ? " 或 " : " 且 ",
            Conditions.Select(c => $"{c.Point.Label} = {(c.Expected ? 1 : 0)}"));
        internal void Add(string address)
        {
            Conditions.Add(new BitDraft(Lookup(address) ?? Choice.Signal(address, null, null), true, Lookup, Changed));
            Changed();
        }
        internal void Remove(BitDraft bit) { if (Conditions.Remove(bit)) Changed(); }
        internal List<PlcProcessStatisticsCondition> Read()
        {
            if (Conditions.Count == 0 || Conditions.Count > 16)
                throw new InvalidOperationException(Title + "需要 1 至 16 个条件。");
            var result = new List<PlcProcessStatisticsCondition>();
            var seen = new HashSet<(int, int)>();
            foreach (var bit in Conditions)
            {
                if (!TryParseRelativeBoolAddress(bit.Address, out int offset, out int index))
                    throw new InvalidOperationException(Title + "包含无效的 DBX 地址。");
                if (!seen.Add((offset, index))) throw new InvalidOperationException(Title + "中重复使用了 " + bit.Address + "。");
                result.Add(new PlcProcessStatisticsCondition { ByteOffset = offset, BitOffset = index, ExpectedValue = bit.Expected,
                    SignalCode = bit.Point.SignalCode, SignalName = bit.Point.SignalName });
            }
            return result;
        }
    }

    private sealed class RuleDraft : RuleField
    {
        private readonly Action<RuleDraft> _scopeChanged;
        private string _name, _scope, _match, _timeout;
        private bool _enabled, _expire;
        public RuleDraft(PlcProcessStatisticsRule source, Action changed, Action<RuleDraft> scopeChanged) : base(changed)
        {
            source.NormalizeLegacy();
            Id = source.Id;
            _scopeChanged = scopeChanged;
            _name = source.Name;
            _scope = source.StationBinding ?? "";
            _match = source.Fifo ? "fifo" : "strict";
            _enabled = source.Enabled;
            _expire = source.ExpireOnTimeout;
            _timeout = source.TimeoutSeconds.ToString("R", CultureInfo.InvariantCulture);
            Start = new GroupDraft("开始条件", Brushes.Teal, source.StartMatchMode, source.StartConditions, ConditionsChanged);
            End = new GroupDraft("停止条件", Brushes.DarkGoldenrod, source.EndMatchMode, source.EndConditions, ConditionsChanged);
        }
        public string Id { get; }
        private void ConditionsChanged()
        {
            RefreshSummary();
            Changed();
        }
        internal void RefreshSummary() => Notify(nameof(ConditionSummary));
        public string ConditionSummary => $"{Start.Summary} → {End.Summary}";
        public GroupDraft Start { get; }
        public GroupDraft End { get; }
        public string Name { get => _name; set { if (Set(ref _name, value)) Notify(nameof(DisplayName)); } }
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "未命名规则" : Name;
        public bool Enabled { get => _enabled; set { if (Set(ref _enabled, value)) Notify(nameof(ListDetail)); } }
        public string Scope
        {
            get => _scope;
            set
            {
                if (value == null || !Set(ref _scope, value)) return;
                Notify(nameof(ListDetail));
                _scopeChanged(this);
            }
        }
        public string Match { get => _match; set { if (value != null) Set(ref _match, value); } }
        public string Timeout { get => _timeout; set => Set(ref _timeout, value); }
        public bool Expire { get => _expire; set => Set(ref _expire, value); }
        public string ListDetail
        {
            get
            {
                var parts = Scope.Split('/');
                string scope = parts.Length < 2 ? "全部兼容工站" : $"PLC {parts[0]} / DB{parts[1]}";
                return (Enabled ? "启用" : "停用") + " · " + scope;
            }
        }
        internal PlcProcessStatisticsRule Read(Dictionary<string, ScopePoints> scopes)
        {
            if (string.IsNullOrWhiteSpace(Name)) throw new InvalidOperationException("请输入规则名称。");
            if (!double.TryParse(Timeout, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
                throw new InvalidOperationException("超时阈值须为非负的秒数。");
            var rule = new PlcProcessStatisticsRule
            {
                Id = Id, Name = Name.Trim(), Enabled = Enabled, StationBinding = Scope,
                TimeoutSeconds = seconds, ExpireOnTimeout = Expire, Fifo = Match == "fifo",
                StartMatchMode = Start.Mode, EndMatchMode = End.Mode,
                StartConditions = Start.Read(), EndConditions = End.Read()
            };
            if (Enabled && Scope.Length > 0)
            {
                if (!scopes.TryGetValue(Scope, out var target)) throw new InvalidOperationException("绑定的 PLC / DB 已不可用。");
                target.Choices ??= target.Build();
                foreach (var c in rule.StartConditions.Concat(rule.EndConditions))
                    if (c.ByteOffset >= target.Length || target.Disabled.Contains(c.Address))
                        throw new InvalidOperationException(c.Address + " 超出绑定 DB 范围或已停用。");
            }
            rule.NormalizeLegacy();
            PlcProcessStatisticsEngine.ValidateRules(new List<PlcProcessStatisticsRule> { rule });
            return rule;
        }
    }

    private void BuildScopeChoices(IEnumerable<PlcProcessStatisticsRule> rules)
    {
        _scopes.Clear();
        var available = new List<Choice> { new Choice("", "所有兼容 PLC / DB") };
        _observedPoints = _service.Snapshot(out _);
        foreach (var plc in PlcStoreService.Instance.GetSnapshotList())
        foreach (var block in PlcDbBlockService.Instance.GetEffectiveDbBlocks(plc))
        {
            string key = PlcProcessStatisticsRule.BindingKey(plc.PlcId, block.DbNumber, plc.StatisticsStation(block.DbNumber));
            string dbLabel = $"DB{block.DbNumber}";
            if (!string.IsNullOrWhiteSpace(block.BlockName) && block.BlockName != dbLabel)
                dbLabel += " · " + block.BlockName;
            available.Add(new Choice(key, $"{plc.PlcName} · PLC {plc.PlcId} / {dbLabel}"));
            var scope = new ScopePoints { Length = block.Length };
            _scopes[key] = scope;
            scope.Build = () =>
            {
                var options = new List<Choice>();
                var local = plc.DbBlocks?.FirstOrDefault(b => b.IsEnabled && b.DbNumber == block.DbNumber);
                foreach (var item in PlcProtocolTemplate.Basic.GetEffectiveItems(block, local?.ProtocolItems))
                {
                    if (!string.Equals(item.DataType?.Trim(), "Bool", StringComparison.OrdinalIgnoreCase) ||
                        !PlcDbBlockService.Instance.TryParseDbAddressOrTemplate(item.OffsetAddress, block.DbNumber,
                            out int actual, out int offset, out int? bit) || actual != block.DbNumber ||
                        !bit.HasValue || offset >= block.Length) continue;
                    string address = $"DBX{offset}.{bit}";
                    if (item.IsEnabled) options.Add(Choice.Signal(address, item.SignalName, item.Remark));
                    else scope.Disabled.Add(address);
                }
                scope.Disabled.ExceptWith(options.Select(c => c.Key));
                return options;
            };
        }
        foreach (var key in rules.Select(r => r.StationBinding).Where(k => !string.IsNullOrEmpty(k)).Distinct())
            if (!_scopes.ContainsKey(key)) available.Add(new Choice(key, "原绑定工站不可用 · " + key));
        RuleScope.ItemsSource = available;
    }

    private void RefreshRulePoints(RuleDraft draft, bool scopeChanged = false)
    {
        var choices = new List<Choice>();
        _scopes.TryGetValue(draft.Scope, out var target);
        if (target != null) choices.AddRange(target.Choices ??= target.Build());
        else if (draft.Scope.Length == 0)
            choices.AddRange(PlcProtocolTemplate.Basic.Signals.Where(s => s.Bit.HasValue)
                .Select(s => Choice.Signal($"DBX{s.ByteOffset}.{s.Bit}", s.Name, s.Remark)));

        var observed = _observedPoints.Where(p => p.SignalCode != "ProcessRule" && (draft.Scope.Length == 0 ||
            PlcProcessStatisticsRule.BindingKey(p.PlcId, p.DbNumber, p.StationInstance) == draft.Scope));
        foreach (var group in observed.GroupBy(p => (p.ByteOffset, p.BitOffset)))
        {
            var names = group.Select(p => (p.SignalCode, p.SignalName)).Distinct().ToList();
            if (names.Count == 1)
                choices.Add(Choice.Signal($"DBX{group.Key.ByteOffset}.{group.Key.BitOffset}", names[0].SignalCode, names[0].SignalName));
        }
        choices.RemoveAll(c => target?.Disabled.Contains(c.Key) == true);
        foreach (var bit in draft.Start.Conditions.Concat(draft.End.Conditions))
            choices.Add(scopeChanged ? Choice.Signal(bit.Address, null, null) : bit.Point);
        var options = choices.GroupBy(c => c.Key).Select(g => g.First()).ToList();
        draft.Start.SetPoints(options);
        draft.End.SetPoints(options);
        draft.RefreshSummary();
    }

    private void OpenRulePage()
    {
        if (_rulesDirty) return;
        try { LoadRuleDrafts((RuleList.SelectedItem as RuleDraft)?.Id); }
        catch (Exception ex) { Notice("无法加载规则：" + ex.GetBaseException().Message, true); }
    }

    private void LoadRuleDrafts(string selectedId)
    {
        _loadingRules = true;
        try
        {
            var rules = _service.Processes.Rules();
            _loadedRuleDefinitions = JsonConvert.SerializeObject(rules);
            RuleForm.DataContext = null;
            BuildScopeChoices(rules);
            _ruleDrafts.Clear();
            foreach (var rule in rules) _ruleDrafts.Add(new RuleDraft(rule, MarkRulesChanged, d => RefreshRulePoints(d, scopeChanged: true)));
            if (_ruleView == null)
            {
                _ruleView = CollectionViewSource.GetDefaultView(_ruleDrafts);
                _ruleView.Filter = item => ((RuleDraft)item).DisplayName.IndexOf(RuleSearch.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;
                RuleList.ItemsSource = _ruleView;
            }
            RuleList.SelectedItem = RuleList.Items.Cast<RuleDraft>().FirstOrDefault(r => r.Id == selectedId)
                ?? RuleList.Items.Cast<RuleDraft>().FirstOrDefault();
            ShowSelectedRule();
            if (RuleList.SelectedItem != null) RuleList.ScrollIntoView(RuleList.SelectedItem);
            SetRuleDirty(false);
            Notice("");
        }
        finally { _loadingRules = false; }
    }

    private void ShowSelectedRule()
    {
        var draft = RuleList.SelectedItem as RuleDraft;
        if (draft != null) RefreshRulePoints(draft);
        RuleForm.DataContext = draft;
        RuleEditorScroll.Visibility = draft != null ? Visibility.Visible : Visibility.Collapsed;
        EmptyRuleEditor.Visibility = draft == null ? Visibility.Visible : Visibility.Collapsed;
        RemoveRuleButton.IsEnabled = draft != null;
        RuleListEmpty.Visibility = RuleList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RuleCountText.Text = _ruleDrafts.Count.ToString(CultureInfo.CurrentCulture);
        RuleEditorScroll.ScrollToTop();
    }

    private void RuleList_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingRules && e.OriginalSource == RuleList) ShowSelectedRule();
    }

    private void RuleSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_ruleView == null) return;
        _ruleView.Refresh();
        if (RuleList.SelectedItem == null && RuleList.Items.Count > 0) RuleList.SelectedIndex = 0;
        ShowSelectedRule();
    }

    private void MarkRulesChanged()
    {
        if (_loadingRules) return;
        SetRuleDirty(true);
        Notice("有尚未应用的更改");
    }

    private void SetRuleDirty(bool dirty)
    {
        _rulesDirty = dirty;
        ApplyRulesButton.IsEnabled = DiscardRulesButton.IsEnabled = dirty;
        DiscardCloseRules.Visibility = Visibility.Collapsed;
    }

    private void Notice(string message, bool error = false)
    {
        RuleNotice.Text = message;
        RuleNotice.Foreground = error ? Brushes.Firebrick : Brushes.SlateGray;
    }

    private void NewRule_Click(object sender, RoutedEventArgs e)
    {
        RuleSearch.Clear();
        var source = new PlcProcessStatisticsRule { Name = "新流程", StartByte = 0, StartBit = 6, EndByte = 1, EndBit = 0, EndRising = false };
        var draft = new RuleDraft(source, MarkRulesChanged, d => RefreshRulePoints(d, scopeChanged: true));
        _ruleDrafts.Add(draft);
        RuleList.SelectedItem = draft;
        RuleList.ScrollIntoView(draft);
        MarkRulesChanged();
        RuleNameInput.Focus();
        RuleNameInput.SelectAll();
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (RuleList.SelectedItem is not RuleDraft draft) return;
        int index = RuleList.SelectedIndex;
        _ruleDrafts.Remove(draft);
        if (RuleList.Items.Count > 0) RuleList.SelectedIndex = Math.Min(index, RuleList.Items.Count - 1);
        ShowSelectedRule();
        MarkRulesChanged();
        Notice("已从草稿移除。保存后归档其历史。");
    }

    private void DiscardRules_Click(object sender, RoutedEventArgs e)
    {
        try { LoadRuleDrafts((RuleList.SelectedItem as RuleDraft)?.Id); }
        catch (Exception ex) { Notice(ex.GetBaseException().Message, true); }
    }

    private void ApplyRules_Click(object sender, RoutedEventArgs e)
    {
        RuleDraft validating = null;
        try
        {
            if (_loadedRuleDefinitions != JsonConvert.SerializeObject(_service.Processes.Rules()))
                throw new InvalidOperationException("运行中的规则已有更新。请撤销草稿以重新载入。");
            var rules = new List<PlcProcessStatisticsRule>();
            foreach (var draft in _ruleDrafts)
            {
                validating = draft;
                rules.Add(draft.Read(_scopes));
            }
            validating = null;
            try { PlcVirtualServerService.Instance.ApplySignalStatisticsRules(rules); }
            catch (IOException)
            {
                // Runtime publication precedes disk persistence. Keep this draft available for retry.
                string current = JsonConvert.SerializeObject(_service.Processes.Rules());
                if (current == JsonConvert.SerializeObject(rules)) _loadedRuleDefinitions = current;
                throw;
            }
            var selected = (RuleList.SelectedItem as RuleDraft)?.Id;
            LoadRuleDrafts(selected);
            Notice("规则已保存并应用");
        }
        catch (Exception ex)
        {
            if (validating != null)
            {
                RuleSearch.Clear();
                RuleList.SelectedItem = validating;
                RuleList.ScrollIntoView(validating);
            }
            Notice(ex.Message, true);
        }
    }

    private void AddRuleCondition_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GroupDraft group) return;
        if (group.Conditions.Count >= 16) { Notice("每组最多 16 个条件。", true); return; }
        var point = group.Points.FirstOrDefault(p => group.Conditions.All(c => c.Address != p.Key));
        if (point == null) { Notice("请添加自定义 DBX 地址。", true); return; }
        group.Add(point.Key);
    }

    private void RemoveRuleCondition_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement item || item.DataContext is not BitDraft bit ||
            RuleForm.DataContext is not RuleDraft draft) return;
        (draft.Start.Conditions.Contains(bit) ? draft.Start : draft.End).Remove(bit);
    }

    private void AddRuleAddress_Click(object sender, RoutedEventArgs e) =>
        AddRuleAddress((sender as FrameworkElement)?.DataContext as GroupDraft);

    private void RuleAddress_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddRuleAddress((sender as FrameworkElement)?.DataContext as GroupDraft);
    }

    private void AddRuleAddress(GroupDraft group)
    {
        if (group == null || RuleForm.DataContext is not RuleDraft draft) return;
        if (!TryParseRelativeBoolAddress(group.CustomAddress, out int offset, out int bit))
        { Notice("请输入相对 BOOL 地址，例如 DBX12.3。", true); return; }
        string address = $"DBX{offset}.{bit}";
        if (group.Conditions.Count >= 16 || group.Conditions.Any(c => c.Address == address))
        { Notice("每组最多 16 个不同地址，请检查重复项。", true); return; }
        if (_scopes.TryGetValue(draft.Scope, out var scope) && (offset >= scope.Length || scope.Disabled.Contains(address)))
        { Notice(address + " 超出绑定 DB 范围或已停用。", true); return; }
        group.Add(address);
        RefreshRulePoints(draft);
        group.CustomAddress = "";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_rulesDirty && !_allowRuleClose)
        {
            e.Cancel = true;
            RulesTab.IsChecked = true;
            DiscardCloseRules.Visibility = Visibility.Visible;
            Notice("规则尚未保存。", true);
        }
        base.OnClosing(e);
    }

    private void DiscardCloseRules_Click(object sender, RoutedEventArgs e)
    {
        _allowRuleClose = true;
        Close();
    }


    private static bool TryParseRelativeBoolAddress(string text, out int byteOffset, out int bitOffset)
    {
        byteOffset = 0;
        bitOffset = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string address = text.Trim().TrimStart('%');
        int typeSuffix = address.IndexOf(':');
        if (typeSuffix >= 0)
        {
            if (!address.Substring(typeSuffix + 1).Equals("BOOL", StringComparison.OrdinalIgnoreCase)) return false;
            address = address.Substring(0, typeSuffix);
        }
        if (address.StartsWith("DBX", StringComparison.OrdinalIgnoreCase))
            address = address.Substring(3);
        else if (address.StartsWith("DB", StringComparison.OrdinalIgnoreCase))
            return false;

        address = address.Trim();
        string[] parts = address.Split('.');
        return parts.Length == 2 &&
               int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byteOffset) &&
               int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out bitOffset) &&
               byteOffset >= 0 && byteOffset < (1 << 21) && bitOffset >= 0 && bitOffset <= 7;
    }

    private static string Csv(string value)
    {
        value ??= "";
        if (value.Length > 0 && "=+-@\t\r\n".IndexOf(value[0]) >= 0) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static string FormatFullTime(DateTime? time) =>
        time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "";

    private static string FormatTime(DateTime? time) => time.HasValue
        ? time.Value.ToLocalTime()
            .ToString(time.Value.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss.fff" : "MM-dd HH:mm:ss")
        : "—";

    private static string FormatSeconds(double? seconds) => seconds?.ToString("F2") ?? "—";

    public sealed class Choice
    {
        public string Key { get; }
        public string Label { get; }

        internal string SignalCode { get; private set; }
        internal string SignalName { get; private set; }
        internal static Choice Signal(string address, string code, string name) =>
            new Choice(address, PlcProcessStatisticsCondition.PointLabel(address, code, name))
            {
                SignalCode = string.IsNullOrWhiteSpace(code) ? null : code.Trim(),
                SignalName = string.IsNullOrWhiteSpace(name) ? null : name.Trim()
            };

        public Choice(string key, string label)
        {
            Key = key;
            Label = label;
        }
    }

    public sealed class StationRow : INotifyPropertyChanged
    {
        private PlcSignalStatisticsRow _row;
        private bool _running, _lowDuration;

        private static readonly Brush HighBrush = Brushes.SeaGreen,
            LowBrush = Brushes.SlateGray,
            UnknownBrush = Brushes.LightGray;

        public StationRow(PlcSignalStatisticsRow row, bool running, int rank, bool lowDuration)
        {
            _row = row;
            _running = running;
            Rank = rank;
            _lowDuration = lowDuration;
        }

        public string Key => _row.Key;
        public int PlcId => _row.PlcId;
        public int DbNumber => _row.DbNumber;
        public int ByteOffset => _row.ByteOffset;
        public int BitOffset => _row.BitOffset;
        public string PlcName => NameOr(_row.PlcName, "PLC-" + PlcId);
        public string BlockName => NameOr(_row.BlockName, "DB" + DbNumber);
        public string DbLabel => $"DB{DbNumber}";
        public string SignalName => _row.SignalName;
        public string Address => _row.Address;
        public long RisingCount => _row.RisingCount;
        public long FallingCount => _row.FallingCount;
        public bool? CurrentValue => _running && _row.Active ? _row.CurrentValue : null;
        public string CurrentText => CurrentValue.HasValue ? (CurrentValue.Value ? "1" : "0") : "—";
        public Brush ValueBrush => CurrentValue.HasValue ? (CurrentValue.Value ? HighBrush : LowBrush) : UnknownBrush;
        public DateTime? LastRiseUtc => _row.LastRiseUtc;
        public string LastRiseText => FormatTime(LastRiseUtc);
        public double? AverageIntervalSeconds => _row.AverageIntervalSeconds;
        public double? MinIntervalSeconds => _row.MinIntervalSeconds;
        public double? MaxIntervalSeconds => _row.MaxIntervalSeconds;
        public string AverageText => FormatSeconds(AverageIntervalSeconds);
        public string MinText => FormatSeconds(MinIntervalSeconds);
        public string MaxText => FormatSeconds(MaxIntervalSeconds);

        public double? DurationAverageSeconds =>
            _lowDuration ? _row.AverageLowDurationSeconds : _row.AverageHighDurationSeconds;

        public double? DurationMinSeconds => _lowDuration ? _row.MinLowDurationSeconds : _row.MinHighDurationSeconds;
        public double? DurationMaxSeconds => _lowDuration ? _row.MaxLowDurationSeconds : _row.MaxHighDurationSeconds;
        public double? DurationLastSeconds => _lowDuration ? _row.LastLowDurationSeconds : _row.LastHighDurationSeconds;
        public double? DurationCurrentSeconds => CurrentValue.HasValue ? _row.CurrentDurationSeconds : null;
        public string DurationAverageText => FormatSeconds(DurationAverageSeconds);
        public string DurationMinText => FormatSeconds(DurationMinSeconds);
        public string DurationMaxText => FormatSeconds(DurationMaxSeconds);
        public string DurationLastText => FormatSeconds(DurationLastSeconds);

        public string DurationCurrentText => DurationCurrentSeconds.HasValue
            ? (_row.CurrentDurationIsPartial ? "≥" : "") + FormatSeconds(DurationCurrentSeconds)
            : "—";

        internal void RefreshCurrentDuration()
        {
            if (!CurrentValue.HasValue) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DurationCurrentText)));
        }

        public int Rank { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;

        internal bool Update(PlcSignalStatisticsRow row, bool running, int rank, bool lowDuration)
        {
            bool changed = _lowDuration != lowDuration || _row.HighDurationCount != row.HighDurationCount ||
                           _row.LowDurationCount != row.LowDurationCount ||
                           _row.HighDurationSumSeconds != row.HighDurationSumSeconds ||
                           _row.LowDurationSumSeconds != row.LowDurationSumSeconds ||
                           _row.LevelStartTick != row.LevelStartTick || _row.LevelStartIsEdge != row.LevelStartIsEdge ||
                           Rank != rank || _running != running || _row.Active != row.Active ||
                           _row.CurrentValue != row.CurrentValue || _row.RisingCount != row.RisingCount ||
                           _row.FallingCount != row.FallingCount || _row.LastRiseUtc != row.LastRiseUtc ||
                           _row.LastFallUtc != row.LastFallUtc ||
                           _row.AverageIntervalSeconds != row.AverageIntervalSeconds ||
                           _row.MinIntervalSeconds != row.MinIntervalSeconds ||
                           _row.MaxIntervalSeconds != row.MaxIntervalSeconds || _row.PlcName != row.PlcName ||
                           _row.BlockName != row.BlockName || _row.SignalName != row.SignalName;
            _row = row;
            _running = running;
            Rank = rank;
            _lowDuration = lowDuration;
            if (changed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
            return changed;
        }
    }

    public sealed class SummaryRow : INotifyPropertyChanged
    {
        public SummaryRow(string key)
        {
            Key = key;
        }

        public string Key { get; }
        public string Name { get; private set; }
        public int PointCount { get; private set; }
        public long RisingCount { get; private set; }
        public long FallingCount { get; private set; }
        public int HighCount { get; private set; }
        public DateTime? LastRiseUtc { get; private set; }
        public string LastRiseText => FormatTime(LastRiseUtc);
        public event PropertyChangedEventHandler PropertyChanged;
        public long DurationSamples { get; private set; }
        public double? DurationAverageSeconds { get; private set; }
        public double? DurationMinSeconds { get; private set; }
        public double? DurationMaxSeconds { get; private set; }
        public string DurationAverageText => FormatSeconds(DurationAverageSeconds);
        public string DurationMinText => FormatSeconds(DurationMinSeconds);
        public string DurationMaxText => FormatSeconds(DurationMaxSeconds);

        internal bool Update(List<PlcSignalStatisticsRow> rows, HashSet<int> runningIds, bool lowDuration)
        {
            string name = GroupName(rows[0]);
            int count = rows.Count;
            long up = rows.Sum(r => r.RisingCount), down = rows.Sum(r => r.FallingCount);
            int high = rows.Count(r => r.Active && runningIds.Contains(r.PlcId) && r.CurrentValue == true);
            var last = rows.Max(r => r.LastRiseUtc);
            long samples = rows.Sum(r => lowDuration ? r.LowDurationCount : r.HighDurationCount);
            double? average = samples == 0
                ? (double?)null
                : rows.Sum(r => lowDuration ? r.LowDurationSumSeconds : r.HighDurationSumSeconds) / samples;
            double? min = rows.Min(r => lowDuration ? r.MinLowDurationSeconds : r.MinHighDurationSeconds);
            double? max = rows.Max(r => lowDuration ? r.MaxLowDurationSeconds : r.MaxHighDurationSeconds);
            bool changed = DurationSamples != samples || DurationAverageSeconds != average ||
                           DurationMinSeconds != min || DurationMaxSeconds != max || Name != name ||
                           PointCount != count || RisingCount != up || FallingCount != down || HighCount != high ||
                           LastRiseUtc != last;
            DurationSamples = samples;
            DurationAverageSeconds = average;
            DurationMinSeconds = min;
            DurationMaxSeconds = max;
            Name = name;
            PointCount = count;
            RisingCount = up;
            FallingCount = down;
            HighCount = high;
            LastRiseUtc = last;
            if (changed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
            return changed;
        }
    }
}