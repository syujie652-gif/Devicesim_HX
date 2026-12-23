#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using IoFile = System.IO.File;

namespace Vda5050AgvSimulator.Services.Plc;

/// <summary>统计的唯一键为 PLC + DB + 字节 + 位；历史统计与运行时信号状态分开。</summary>
public sealed class PlcSignalStatisticsRow
{
    public int PlcId { get; set; }
    public int DbNumber { get; set; }
    public int ByteOffset { get; set; }
    public int BitOffset { get; set; }
    public string PlcName { get; set; }
    public string BlockName { get; set; }
    public string SignalCode { get; set; }
    public string SignalName { get; set; }
    public long RisingCount { get; set; }
    public long FallingCount { get; set; }
    public DateTime? LastRiseUtc { get; set; }
    public DateTime? LastFallUtc { get; set; }
    public long IntervalCount { get; set; }
    public double IntervalSumSeconds { get; set; }
    public double? MinIntervalSeconds { get; set; }
    public double? MaxIntervalSeconds { get; set; }
    // Only completed levels with an observed starting edge are included.
    public long HighDurationCount { get; set; }
    public double HighDurationSumSeconds { get; set; }
    public double? MinHighDurationSeconds { get; set; }
    public double? MaxHighDurationSeconds { get; set; }
    public double? LastHighDurationSeconds { get; set; }
    public long LowDurationCount { get; set; }
    public double LowDurationSumSeconds { get; set; }
    public double? MinLowDurationSeconds { get; set; }
    public double? MaxLowDurationSeconds { get; set; }
    public double? LastLowDurationSeconds { get; set; }
    [JsonIgnore] internal long? LevelStartTick { get; set; }
    [JsonIgnore] internal bool LevelStartIsEdge { get; set; }
    [JsonIgnore] public double? AverageHighDurationSeconds => HighDurationCount == 0 ? (double?)null : HighDurationSumSeconds / HighDurationCount;
    [JsonIgnore] public double? AverageLowDurationSeconds => LowDurationCount == 0 ? (double?)null : LowDurationSumSeconds / LowDurationCount;
    [JsonIgnore] public double? CurrentDurationSeconds => Active && CurrentValue.HasValue && LevelStartTick.HasValue
        ? Math.Max(0d, (Stopwatch.GetTimestamp() - LevelStartTick.Value) / (double)Stopwatch.Frequency) : (double?)null;
    [JsonIgnore] public bool CurrentDurationIsPartial => !LevelStartIsEdge;
    [JsonIgnore] public bool? CurrentValue { get; internal set; }
    [JsonIgnore] internal object Owner { get; set; }
    [JsonIgnore] internal long? SessionRiseTick { get; set; }
    [JsonIgnore] public bool Active => Owner != null;
    public string StationInstance { get; set; } = "";
    [JsonIgnore] public string Key => $"{PlcId}/{DbNumber}/{ByteOffset}/{BitOffset}" +
        (string.IsNullOrEmpty(StationInstance) ? "" : "/" + StationInstance);
    [JsonIgnore] public string Address => $"DB{DbNumber}.DBX{ByteOffset}.{BitOffset}";
    [JsonIgnore] public string Direction => ByteOffset < 200 ? "AGV → PLC" : "PLC → AGV";
    [JsonIgnore] public double? AverageIntervalSeconds => IntervalCount == 0 ? (double?)null : IntervalSumSeconds / IntervalCount;
    internal PlcSignalStatisticsRow Copy() => (PlcSignalStatisticsRow)MemberwiseClone();
}

/// <summary>只在真实成功写入时记录边沿；窗口只读快照，磁盘写入与 PLC 写入线程分离。</summary>
public sealed class PlcSignalStatisticsService
{
    public static PlcSignalStatisticsService Instance { get; } = new();
    private readonly object _sync = new();
    private readonly object _saveLock = new();
    private readonly Dictionary<string, PlcSignalStatisticsRow> _rows = new(StringComparer.Ordinal);
    private readonly Timer _saveTimer;
    private int _saving;
    private readonly PlcProcessStatisticsEngine _process = new();
    internal PlcProcessStatisticsEngine Processes => _process;
    private readonly string _path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "plc_signal_statistics.json");
    private long _version, _savedVersion;
    private bool _loadFailed;
    private string _storageError = "";
    public string StorageError { get { lock (_sync) return _storageError; } }
    public long Version { get { lock (_sync) return _version; } }

    private PlcSignalStatisticsService()
    {
        Load();
        _saveTimer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref _saving, 1) != 0) return;
            try { _process.ExpireWaiting(); Save(); _process.Save(); }
            finally { Volatile.Write(ref _saving, 0); }
        }, null, 10000, 10000);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { Save(); _process.Save(); };
    }

    private List<PlcSignalStatisticsRow> ReadFile(string path)
    {
        var rows = JsonConvert.DeserializeObject<List<PlcSignalStatisticsRow>>(IoFile.ReadAllText(path));
        if (rows == null || rows.Any(r => r == null || r.PlcId <= 0 || r.DbNumber <= 0 || r.ByteOffset < 0 || r.BitOffset < 0 || r.BitOffset > 7 || r.RisingCount < 0 || r.FallingCount < 0 || r.IntervalCount < 0 || r.HighDurationCount < 0 || r.LowDurationCount < 0))
            throw new InvalidDataException("无效的信号统计文件。");
        if (rows.Select(r => r.Key).Distinct().Count() != rows.Count)
            throw new InvalidDataException("统计文件含重复点位。");
        return rows;
    }

    private void Load()
    {
        if (!IoFile.Exists(_path) && !IoFile.Exists(_path + ".bak")) return;
        List<PlcSignalStatisticsRow> rows;
        try { rows = ReadFile(_path); }
        catch (Exception ex)
        {
            try
            {
                rows = ReadFile(_path + ".bak");
                // 保留损坏主文件，不用它覆盖有效备份。
                if (IoFile.Exists(_path)) IoFile.Move(_path, _path + ".corrupt." + Guid.NewGuid().ToString("N"));
                _version++;
                _storageError = "已从备份恢复统计数据";
            }
            catch (Exception backupEx)
            {
                _loadFailed = true;
                _storageError = "历史统计读取失败，暂不覆盖原文件：" + ex.Message + " / " + backupEx.Message;
                return;
            }
        }
        foreach (var row in rows) _rows.Add(row.Key, row);
    }

    internal PlcSignalStatisticsRow Register(object owner, PlcSignalStatisticsRow definition, bool? initialValue, bool activateRules = true)
    {
        lock (_sync)
        {
            if (!_rows.TryGetValue(definition.Key, out var row)) _rows.Add(definition.Key, row = definition);
            row.PlcName = definition.PlcName;
            row.BlockName = definition.BlockName;
            row.SignalCode = definition.SignalCode;
            row.SignalName = definition.SignalName;
            row.Owner = owner;
            row.CurrentValue = initialValue;
            row.SessionRiseTick = null; // 不把停机、重载时间计入节拍
            row.LevelStartTick = initialValue.HasValue ? (long?)Stopwatch.GetTimestamp() : null;
            row.LevelStartIsEdge = false; // 初始状态可能已经持续了一段时间，不参与完整样本
            _version++;
            _process.Register(owner, row, initialValue, activateRules);
            return row;
        }
    }

    // Signal snapshots, process snapshots and writes see the same publication boundary.
    internal void PublishRules(List<PlcProcessStatisticsRule> rules, Action installPoints)
    {
        lock (_sync) _process.PublishRules(rules, installPoints);
    }

    internal void Unregister(object owner)
    {
        lock (_sync)
        {
            _process.Unregister(owner);
            foreach (var row in _rows.Values.Where(r => ReferenceEquals(r.Owner, owner)))
            {
                row.Owner = null;
                row.CurrentValue = null;
                row.SessionRiseTick = null;
                row.LevelStartTick = null;
                row.LevelStartIsEdge = false;
                _version++;
            }
        }
    }

    internal void ObserveBatch(object owner, Dictionary<PlcSignalStatisticsRow, bool> updates,
        long tick, DateTime now, bool maintenance)
    {
        lock (_sync)
        {
            var changed = new List<PlcSignalStatisticsRow>();
            foreach (var update in updates)
            {
                var row = update.Key;
                if (!ReferenceEquals(row.Owner, owner)) continue;
                if (row.CurrentValue != update.Value)
                {
                    ObserveLevel(row, update.Value, tick, now);
                    changed.Add(row);
                }
                else if (maintenance) changed.Add(row);
            }
            if (changed.Count > 0) _process.ObserveBatch(owner, changed, tick, now, maintenance);
        }
    }

    private void ObserveLevel(PlcSignalStatisticsRow row, bool value, long tick, DateTime now)
    {
        bool? before = row.CurrentValue;
        row.CurrentValue = value;
        _version++;
        if (before.HasValue && row.LevelStartIsEdge && row.LevelStartTick.HasValue)
        {
            double duration = (tick - row.LevelStartTick.Value) / (double)Stopwatch.Frequency;
            if (duration >= 0)
            {
                if (before.Value)
                {
                    row.HighDurationCount++;
                    row.HighDurationSumSeconds += duration;
                    row.MinHighDurationSeconds = Math.Min(row.MinHighDurationSeconds ?? duration, duration);
                    row.MaxHighDurationSeconds = Math.Max(row.MaxHighDurationSeconds ?? duration, duration);
                    row.LastHighDurationSeconds = duration;
                }
                else
                {
                    row.LowDurationCount++;
                    row.LowDurationSumSeconds += duration;
                    row.MinLowDurationSeconds = Math.Min(row.MinLowDurationSeconds ?? duration, duration);
                    row.MaxLowDurationSeconds = Math.Max(row.MaxLowDurationSeconds ?? duration, duration);
                    row.LastLowDurationSeconds = duration;
                }
            }
        }
        row.LevelStartTick = tick;
        row.LevelStartIsEdge = before.HasValue;
        if (!before.HasValue)
        {
            // 首次写入只建立基线；流程引擎也必须同步未知值到已知值，避免漏掉下一次真实边沿。
            return;
        }
        if (value)
        {
            row.RisingCount++;
            row.LastRiseUtc = now;
            if (row.SessionRiseTick.HasValue)
            {
                double seconds = (tick - row.SessionRiseTick.Value) / (double)Stopwatch.Frequency;
                if (seconds >= 0)
                {
                    row.IntervalCount++;
                    row.IntervalSumSeconds += seconds;
                    row.MinIntervalSeconds = Math.Min(row.MinIntervalSeconds ?? seconds, seconds);
                    row.MaxIntervalSeconds = Math.Max(row.MaxIntervalSeconds ?? seconds, seconds);
                }
            }
            row.SessionRiseTick = tick;
        }
        else { row.FallingCount++; row.LastFallUtc = now; }
    }

    public List<PlcSignalStatisticsRow> Snapshot(out long version)
    {
        lock (_sync)
        {
            version = _version;
            return _rows.Values.Select(r => r.Copy()).ToList();
        }
    }

    /// <summary>只清统计，不写 PLC，不改变当前信号状态。</summary>
    public void Reset(IEnumerable<string> keys)
    {
        var selected = keys == null ? null : new HashSet<string>(keys, StringComparer.Ordinal);
        lock (_sync)
        {
            foreach (var row in _rows.Values)
            {
                if (selected != null && !selected.Contains(row.Key)) continue;
                row.RisingCount = row.FallingCount = row.IntervalCount = 0;
                row.IntervalSumSeconds = 0;
                row.MinIntervalSeconds = row.MaxIntervalSeconds = null;
                row.LastRiseUtc = row.LastFallUtc = null;
                row.SessionRiseTick = null;
                row.HighDurationCount = row.LowDurationCount = 0;
                row.HighDurationSumSeconds = row.LowDurationSumSeconds = 0;
                row.MinHighDurationSeconds = row.MaxHighDurationSeconds = row.LastHighDurationSeconds = null;
                row.MinLowDurationSeconds = row.MaxLowDurationSeconds = row.LastLowDurationSeconds = null;
                row.LevelStartTick = row.Active && row.CurrentValue.HasValue ? (long?)Stopwatch.GetTimestamp() : null;
                row.LevelStartIsEdge = false; // 清零时已有的状态不是完整周期
                _version++;
            }
        }
        ThreadPool.QueueUserWorkItem(_ => Save());
    }

    public void Save()
    {
        lock (_saveLock)
        {
            List<PlcSignalStatisticsRow> snapshot;
            long version;
            lock (_sync)
            {
                if (_loadFailed || _savedVersion == _version) return;
                version = _version;
                snapshot = _rows.Values.Select(r => r.Copy()).ToList();
            }
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path));
                IoFile.WriteAllText(temp, JsonConvert.SerializeObject(snapshot, Formatting.None));
                if (IoFile.Exists(_path)) IoFile.Replace(temp, _path, _path + ".bak");
                else IoFile.Move(temp, _path);
                lock (_sync) { _savedVersion = version; _storageError = ""; }
            }
            catch (Exception ex) { lock (_sync) _storageError = "统计保存失败：" + ex.Message; }
            finally { try { if (IoFile.Exists(temp)) IoFile.Delete(temp); } catch { } }
        }
    }
}


/// <summary>流程规则中的一个 BOOL 状态条件。地址为当前 DB 块内的相对字节/位偏移。</summary>
public sealed class PlcProcessStatisticsCondition
{
    public int ByteOffset { get; set; }
    public int BitOffset { get; set; }
    public bool ExpectedValue { get; set; } = true;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string SignalCode { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string SignalName { get; set; }

    internal static string PointLabel(string address, string code, string name)
    {
        string title = string.IsNullOrWhiteSpace(name) ? code : name;
        return string.IsNullOrWhiteSpace(title) || title.Trim() == address ? address : $"{title.Trim()} · {address}";
    }

    [JsonIgnore] public string Address => $"DBX{ByteOffset}.{BitOffset}";
    [JsonIgnore] public string DisplayText => $"{PointLabel(Address, SignalCode, SignalName)} = {(ExpectedValue ? "1" : "0")}";

    internal PlcProcessStatisticsCondition Copy() => new()
    {
        ByteOffset = ByteOffset,
        BitOffset = BitOffset,
        ExpectedValue = ExpectedValue, SignalCode = SignalCode, SignalName = SignalName
    };
}

/// <summary>全局流程规则。相对 DB 位地址，所有匹配工站独立运行。</summary>
public sealed class PlcProcessStatisticsRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; }
    public bool Enabled { get; set; } = true;

    // 以下六个旧字段保留用于兼容旧版 JSON。新规则以条件组为准。
    public int StartByte { get; set; }
    public int StartBit { get; set; }
    public bool StartRising { get; set; } = true;
    public int EndByte { get; set; }
    public int EndBit { get; set; }
    public bool EndRising { get; set; } = true;

    public string StartMatchMode { get; set; } = "AND";
    public string EndMatchMode { get; set; } = "AND";
    public List<PlcProcessStatisticsCondition> StartConditions { get; set; } = new();
    public List<PlcProcessStatisticsCondition> EndConditions { get; set; } = new();

    // 0 表示一直等待。截止后剔除在途样本，并等待对应的结束沿排空。
    public double TimeoutSeconds { get; set; }
    public bool ExpireOnTimeout { get; set; } = true;
    // 默认保守模式；明确保证按开始顺序结束的工站才可启用 FIFO。
    public bool Fifo { get; set; }
    // Empty binding preserves the legacy all-stations scope.
    public string StationBinding { get; set; } = "";
    public static string BindingKey(int plc, int db, string instance) => $"{plc}/{db}/{instance}";
    internal bool AppliesTo(int plc, int db, string instance) =>
        string.IsNullOrEmpty(StationBinding) || StationBinding == BindingKey(plc, db, instance);

    [JsonIgnore] public string StartText => FormatGroup(StartConditions, StartMatchMode, StartByte, StartBit, StartRising);
    [JsonIgnore] public string EndText => FormatGroup(EndConditions, EndMatchMode, EndByte, EndBit, EndRising);
    [JsonIgnore] public string MatchText => Fifo ? "FIFO 公共事件间隔" : "重叠剔除";

    private static string FormatGroup(List<PlcProcessStatisticsCondition> conditions, string mode,
        int legacyByte, int legacyBit, bool legacyValue)
    {
        if (conditions == null || conditions.Count == 0)
            return $"DBX{legacyByte}.{legacyBit}={(legacyValue ? "1" : "0")}";
        if (conditions.Count == 1) return conditions[0].DisplayText;
        string separator = string.Equals(mode, "OR", StringComparison.OrdinalIgnoreCase) ? " | " : " & ";
        return $"{(string.Equals(mode, "OR", StringComparison.OrdinalIgnoreCase) ? "OR" : "AND")}({string.Join(separator, conditions.Select(c => c.DisplayText))})";
    }

    /// <summary>旧版规则只有一个开始/结束边沿；迁移为单条件组，语义保持不变。</summary>
    internal void NormalizeLegacy()
    {
        StationBinding ??= "";
        StartConditions ??= new List<PlcProcessStatisticsCondition>();
        EndConditions ??= new List<PlcProcessStatisticsCondition>();
        if (StartConditions.Count == 0)
            StartConditions.Add(new PlcProcessStatisticsCondition { ByteOffset = StartByte, BitOffset = StartBit, ExpectedValue = StartRising });
        if (EndConditions.Count == 0)
            EndConditions.Add(new PlcProcessStatisticsCondition { ByteOffset = EndByte, BitOffset = EndBit, ExpectedValue = EndRising });

        StartMatchMode = string.Equals(StartMatchMode, "OR", StringComparison.OrdinalIgnoreCase) ? "OR" : "AND";
        EndMatchMode = string.Equals(EndMatchMode, "OR", StringComparison.OrdinalIgnoreCase) ? "OR" : "AND";

        // 同步旧字段，避免旧版代码/配置工具读取到过时的首条件。
        StartByte = StartConditions[0].ByteOffset;
        StartBit = StartConditions[0].BitOffset;
        StartRising = StartConditions[0].ExpectedValue;
        EndByte = EndConditions[0].ByteOffset;
        EndBit = EndConditions[0].BitOffset;
        EndRising = EndConditions[0].ExpectedValue;
    }

    internal PlcProcessStatisticsRule Copy()
    {
        var copy = (PlcProcessStatisticsRule)MemberwiseClone();
        copy.StartConditions = (StartConditions ?? new List<PlcProcessStatisticsCondition>()).Select(c => c.Copy()).ToList();
        copy.EndConditions = (EndConditions ?? new List<PlcProcessStatisticsCondition>()).Select(c => c.Copy()).ToList();
        return copy;
    }

    internal static string ConditionSignature(IEnumerable<PlcProcessStatisticsCondition> conditions) =>
        string.Join(";", (conditions ?? Enumerable.Empty<PlcProcessStatisticsCondition>())
            .Select(c => $"{c.ByteOffset}.{c.BitOffset}:{(c.ExpectedValue ? 1 : 0)}")
            .OrderBy(value => value, StringComparer.Ordinal));

    internal bool SameDefinition(PlcProcessStatisticsRule other) =>
        other != null &&
        (StartConditions.Count == 1 || StartMatchMode == other.StartMatchMode) &&
        (EndConditions.Count == 1 || EndMatchMode == other.EndMatchMode) &&
        ConditionSignature(StartConditions) == ConditionSignature(other.StartConditions) &&
        ConditionSignature(EndConditions) == ConditionSignature(other.EndConditions) &&
        StationBinding == other.StationBinding && Fifo == other.Fifo &&
        TimeoutSeconds == other.TimeoutSeconds && ExpireOnTimeout == other.ExpireOnTimeout;
}

public sealed class PlcProcessDurationSample
{
    [JsonConstructor]
    public PlcProcessDurationSample(double seconds, DateTime endUtc, long sequence = 0)
    {
        Seconds = seconds;
        EndUtc = endUtc;
        Sequence = sequence;
    }
    public long Sequence { get; }
    public double Seconds { get; }
    public DateTime EndUtc { get; }
}

/// <summary>Bounded, append-only pages. A snapshot references only already published slots.</summary>
[JsonArray]
public sealed class PlcDurationWindow : IReadOnlyCollection<PlcProcessDurationSample>
{
    private const int PageSize = 32;
    private Queue<PlcProcessDurationSample[]> _pages = new();
    private PlcProcessDurationSample[] _tail;
    private int _headOffset, _tailOffset;
    public int Count { get; private set; }

    public PlcDurationWindow() { }

    [JsonConstructor]
    public PlcDurationWindow(IEnumerable<PlcProcessDurationSample> items)
    {
        foreach (var item in items)
        {
            if (Count >= PlcProcessStatisticsEngine.MaxRecentSamples)
                throw new InvalidDataException("近期样本窗口过长。");
            Append(item);
        }
    }

    internal void Append(PlcProcessDurationSample sample)
    {
        if (Count == PlcProcessStatisticsEngine.MaxRecentSamples)
        {
            Count--;
            if (++_headOffset == PageSize) { _pages.Dequeue(); _headOffset = 0; }
        }
        if (_tail == null || _tailOffset == PageSize)
        {
            _tail = new PlcProcessDurationSample[PageSize];
            _pages.Enqueue(_tail);
            _tailOffset = 0;
        }
        _tail[_tailOffset++] = sample;
        Count++;
    }

    internal PlcDurationWindow Snapshot()
    {
        var copy = (PlcDurationWindow)MemberwiseClone();
        copy._pages = new Queue<PlcProcessDurationSample[]>(_pages);
        return copy;
    }

    internal IEnumerable<PlcProcessDurationSample> NewestFirst()
    {
        var pages = _pages.ToArray();
        for (int page = pages.Length - 1; page >= 0; page--)
        {
            int first = page == 0 ? _headOffset : 0;
            int end = page == pages.Length - 1 ? _tailOffset : PageSize;
            for (int i = end - 1; i >= first; i--) yield return pages[page][i];
        }
    }

    public IEnumerator<PlcProcessDurationSample> GetEnumerator()
    {
        int remaining = Count, start = _headOffset;
        foreach (var page in _pages)
        {
            int take = Math.Min(PageSize - start, remaining);
            for (int i = 0; i < take; i++) yield return page[start + i];
            remaining -= take;
            start = 0;
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class PlcProcessStatisticsRow
{
    public string RuleId { get; set; }
    public int PlcId { get; set; }
    public int DbNumber { get; set; }
    public string PlcName { get; set; }
    public string BlockName { get; set; }
    public long Completed { get; set; }
    public double TotalSeconds { get; set; }
    public double? MinSeconds { get; set; }
    public double? MaxSeconds { get; set; }
    public double? LastSeconds { get; set; }
    public DateTime? LastEndUtc { get; set; }
    public long TimeoutCount { get; set; }
    public long ExpiredCount { get; set; }
    public long SimultaneousCount { get; set; }
    public long OverlapCount { get; set; }
    public long CancelledCount { get; set; }
    public long Discarded { get; set; }
    public long UnmatchedEnds { get; set; }
    // 升级后采集的完整流程样本。旧版 Completed/TotalSeconds 保留，但不伪造历史样本。
    public long DistributionSampleCount { get; set; }
    public double DistributionMeanSeconds { get; set; }
    public double DistributionM2Seconds { get; set; }
    public PlcDurationWindow RecentSamples { get; set; } = new();
    public string StationInstance { get; set; } = "";
    [JsonIgnore] public string Key => $"{RuleId}/{PlcId}/{DbNumber}/{StationInstance}";
    [JsonIgnore] internal long DrainRemaining { get; set; }
    [JsonIgnore] public string RuleName { get; internal set; }
    [JsonIgnore] public string MatchText { get; internal set; }
    [JsonIgnore] public double? AverageSeconds => Completed > 0 ? TotalSeconds / Completed : (double?)null;
    [JsonIgnore] public bool Active { get; internal set; }
    [JsonIgnore] internal Queue<long> Pending { get; set; } = new();
    [JsonIgnore] public int PendingCount { get; internal set; }
    [JsonIgnore] public double? CurrentSeconds { get; internal set; }
    [JsonIgnore] public string Status { get; internal set; }
    internal PlcProcessStatisticsRow Copy(bool includeSamples = true)
    {
        var copy = (PlcProcessStatisticsRow)MemberwiseClone();
        // Published samples are immutable within the engine; snapshots own the collection.
        copy.RecentSamples = includeSamples ? RecentSamples.Snapshot() : new();
        copy.Pending = new Queue<long>();
        return copy;
    }
}

/// <summary>与信号边沿同步更新，不读 PLC、不增加扫描线程。</summary>
internal sealed class PlcProcessStatisticsEngine
{
    private const int MaxPending = 1024;
    internal const int MaxRecentSamples = 1000;
    private readonly object _sync = new();
    private readonly object _saveLock = new();
    private readonly string _path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "plc_process_statistics.json");
    private readonly Dictionary<string, PlcProcessStatisticsRow> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Station> _stations = new(StringComparer.Ordinal);
    private List<PlcProcessStatisticsRule> _rules;
    private List<PlcProcessStatisticsRule> _archives = new();
    private long _sequence;
    private readonly Dictionary<PlcProcessStatisticsRow, PlcProcessStatisticsRule> _waiting = new();
    private long _version, _savedVersion;
    private bool _loadFailed;
    private string _error = "";
    private string _recoveryNotice = "";
    internal string StorageError { get { lock (_sync) return string.IsNullOrEmpty(_error) ? _recoveryNotice : _error; } }
    private sealed class Station
    {
        public object Owner;
        public int PlcId, DbNumber;
        public string PlcName, BlockName, Instance;
        public HashSet<string> IndexedRules = new(StringComparer.Ordinal);
        public Dictionary<(int, int), List<PlcProcessStatisticsRule>> Subscribers = new();
        public HashSet<(int, int)> Points = new();
        public Dictionary<(int, int), bool?> Values = new();
        public Dictionary<string, RuleRuntime> RuleStates = new(StringComparer.Ordinal);
    }
    private sealed class RuleRuntime
    {
        public bool? StartSatisfied;
        public bool? EndSatisfied;
    }
    private sealed class SavedState
    {
        public int SchemaVersion { get; set; }
        public List<PlcProcessStatisticsRule> Archives { get; set; } = new();
        public List<PlcProcessStatisticsRule> Rules { get; set; }
        public List<PlcProcessStatisticsRow> Rows { get; set; }
    }
    private static string StationKey(int plc, int db) => $"{plc}/{db}";
    private static string RowKey(string rule, Station station) => $"{rule}/{station.PlcId}/{station.DbNumber}/{station.Instance}";
    internal PlcProcessStatisticsEngine()
    {
        _rules = new();
        if (!IoFile.Exists(_path) && !IoFile.Exists(_path + ".bak")) { _version++; return; }
        SavedState saved;
        try { saved = Read(_path); }
        catch (Exception ex)
        {
            try
            {
                saved = Read(_path + ".bak");
                if (IoFile.Exists(_path)) IoFile.Move(_path, _path + ".corrupt." + Guid.NewGuid().ToString("N"));
                _version++; _error = "流程统计已从备份恢复";
            }
            catch (Exception backupEx)
            {
                _loadFailed = true; _error = "流程历史读取失败，原文件未覆盖：" + ex.Message + " / " + backupEx.Message; return;
            }
        }
        _archives = saved.Archives;
        _sequence = saved.Rows.SelectMany(r => r.RecentSamples).Select(s => s.Sequence).DefaultIfEmpty().Max();
        _rules = saved.Rules;
        foreach (var rule in _rules) rule.NormalizeLegacy();
        ValidateRules(_rules);
        foreach (var row in saved.Rows) _rows.Add(row.Key, row);
    }
    private static bool ValidPoint(int b, int bit) => b >= 0 && b < (1 << 21) && bit >= 0 && bit < 8;
    private static bool ValidConditionGroup(List<PlcProcessStatisticsCondition> conditions)
    {
        return conditions != null && conditions.Count >= 1 && conditions.Count <= 16 &&
               conditions.All(c => c != null && ValidPoint(c.ByteOffset, c.BitOffset)) &&
               conditions.Select(c => (c.ByteOffset, c.BitOffset)).Distinct().Count() == conditions.Count;
    }

    private static bool SameConditionGroup(PlcProcessStatisticsRule rule)
    {
        if (PlcProcessStatisticsRule.ConditionSignature(rule.StartConditions) !=
            PlcProcessStatisticsRule.ConditionSignature(rule.EndConditions))
            return false;
        return rule.StartConditions.Count == 1 ||
               string.Equals(rule.StartMatchMode, rule.EndMatchMode, StringComparison.OrdinalIgnoreCase);
    }

    internal static void ValidateRules(List<PlcProcessStatisticsRule> rules)
    {
        if (rules == null ||
            rules.Any(r => r == null || string.IsNullOrWhiteSpace(r.Id) || r.Id.Contains("/") ||
                string.IsNullOrWhiteSpace(r.Name) ||
                !ValidConditionGroup(r.StartConditions) || !ValidConditionGroup(r.EndConditions) ||
                !(string.Equals(r.StartMatchMode, "AND", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(r.StartMatchMode, "OR", StringComparison.OrdinalIgnoreCase)) ||
                !(string.Equals(r.EndMatchMode, "AND", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(r.EndMatchMode, "OR", StringComparison.OrdinalIgnoreCase)) ||
                SameConditionGroup(r) ||
                double.IsNaN(r.TimeoutSeconds) || double.IsInfinity(r.TimeoutSeconds) || r.TimeoutSeconds < 0))
            throw new InvalidDataException("流程规则无效：开始/结束条件组各需 1–16 个不同 BOOL 点位，不能配置完全相同的开始和结束条件组，组合方式只能为 AND/OR，超时必须为非负数。");
        if (rules.Select(r => r.Id).Distinct().Count() != rules.Count) throw new InvalidDataException("规则 ID 重复。");
    }
    private static PlcProcessStatisticsRule ReadRule(JToken token, int schema)
    {
        if (token is not JObject obj || string.IsNullOrWhiteSpace((string)obj["Id"]))
            throw new InvalidDataException("规则缺少 ID。");
        foreach (string side in new[] { "Start", "End" })
        {
            var group = obj[side + "Conditions"];
            if (group == null && schema < 2 && obj[side + "Byte"] != null && obj[side + "Bit"] != null) continue;
            if (group is not JArray list || list.Count == 0 || list.Any(c => c is not JObject))
                throw new InvalidDataException($"{side} 条件无效。");
            string mode = (string)obj[side + "MatchMode"] ?? "AND";
            if (!mode.Equals("AND", StringComparison.OrdinalIgnoreCase) && !mode.Equals("OR", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{side} 组合方式无效。");
        }
        var rule = obj.ToObject<PlcProcessStatisticsRule>();
        if (schema < 2 && obj["ExpireOnTimeout"] == null) rule.ExpireOnTimeout = false;
        rule.NormalizeLegacy();
        ValidateRules(new List<PlcProcessStatisticsRule> { rule });
        return rule;
    }

    private static bool ValidDuration(double value) => value >= 0 && !double.IsInfinity(value);

    private static bool ValidRow(PlcProcessStatisticsRow r)
    {
        return r != null && r.PlcId > 0 && r.DbNumber > 0 && r.Completed >= 0 && r.Discarded >= 0 &&
            r.UnmatchedEnds >= 0 && r.TimeoutCount >= 0 && r.OverlapCount >= 0 && r.CancelledCount >= 0 &&
            r.ExpiredCount >= 0 && r.SimultaneousCount >= 0 && r.DistributionSampleCount >= 0 &&
            r.DistributionSampleCount <= r.Completed && ValidDuration(r.TotalSeconds) &&
            ValidDuration(r.DistributionMeanSeconds) && ValidDuration(r.DistributionM2Seconds) &&
            new[] { r.MinSeconds, r.MaxSeconds, r.LastSeconds }.All(x => !x.HasValue || ValidDuration(x.Value)) &&
            (!r.MinSeconds.HasValue || !r.MaxSeconds.HasValue || r.MinSeconds <= r.MaxSeconds) &&
            (r.RecentSamples == null || (r.DistributionSampleCount >= r.RecentSamples.Count &&
             r.RecentSamples.All(s => s != null && ValidDuration(s.Seconds) && s.Sequence >= 0)));
    }

    private SavedState Read(string path)
    {
        var document = JObject.Parse(IoFile.ReadAllText(path));
        int schema = (int?)document["SchemaVersion"] ?? 0;
        if (schema < 0 || schema > 2 || document["Rules"] is not JArray rules || document["Rows"] is not JArray rows)
            throw new InvalidDataException("流程统计文件格式无效。");
        var saved = new SavedState { SchemaVersion = schema, Rules = new(), Rows = new() };
        var issues = new List<string>();
        var ids = new HashSet<string>();
        void ReadDefinitions(JArray source, List<PlcProcessStatisticsRule> target)
        {
            foreach (var token in source)
            {
                PlcProcessStatisticsRule rule;
                try { rule = ReadRule(token, schema); }
                catch (Exception ex)
                {
                    string name = (token as JObject)?["Name"]?.ToString() ?? "未知";
                    issues.Add($"规则 {name}：{ex.Message}");
                    continue;
                }
                if (!ids.Add(rule.Id)) throw new InvalidDataException("流程规则 ID 重复：" + rule.Id);
                target.Add(rule);
            }
        }
        ReadDefinitions(rules, saved.Rules);
        if (document["Archives"] is JArray archives) ReadDefinitions(archives, saved.Archives);
        else if (document["Archives"] != null) throw new InvalidDataException("归档格式无效。");
        var keys = new HashSet<string>();
        foreach (var token in rows)
        {
            try
            {
                var row = token.ToObject<PlcProcessStatisticsRow>();
                if (!ValidRow(row) || !ids.Contains(row.RuleId) || !keys.Add(row.Key))
                    throw new InvalidDataException("行数据或关联规则无效。");
                row.RecentSamples ??= new PlcDurationWindow();
                saved.Rows.Add(row);
            }
            catch (Exception ex) { issues.Add("统计行：" + ex.Message); }
        }
        if (issues.Count > 0)
        {
            if (ids.Count == 0 || (rows.Count > 0 && saved.Rows.Count == 0))
                throw new InvalidDataException(issues[0]);
            string preserved = path + ".quarantine." + Guid.NewGuid().ToString("N") + ".json";
            IoFile.Copy(path, preserved);
            _recoveryNotice = $"已隔离 {issues.Count} 项，{issues[0]} 原件：{System.IO.Path.GetFileName(preserved)}";
            _version++;
        }
        return saved;
    }
    internal List<PlcProcessStatisticsRule> Rules(bool includeArchived = false)
    {
        lock (_sync) return (includeArchived ? _rules.Concat(_archives) : _rules).Select(r => r.Copy()).ToList();
    }
    internal static List<PlcProcessStatisticsRule> PrepareRules(IEnumerable<PlcProcessStatisticsRule> definitions)
    {
        var rules = (definitions ?? Enumerable.Empty<PlcProcessStatisticsRule>())
            .Select(r =>
            {
                if (r == null) return null;
                var copy = r.Copy();
                copy.NormalizeLegacy();
                return copy;
            }).ToList();
        ValidateRules(rules);
        return rules;
    }

    internal void ApplyRules(IEnumerable<PlcProcessStatisticsRule> definitions)
    {
        PublishRules(PrepareRules(definitions), null);
        Save(reportFailure: true);
    }

    internal void PublishRules(List<PlcProcessStatisticsRule> rules, Action installPoints)
    {
        lock (_sync)
        {
            if (_loadFailed) throw new InvalidOperationException(_error);
            var next = rules.ToDictionary(r => r.Id);
            if (_archives.Any(archive => next.ContainsKey(archive.Id)))
                throw new InvalidDataException("规则 ID 与历史归档重复。");
            // All recoverable validation and baseline reads finish before any point becomes visible.
            installPoints?.Invoke();
            var old = _rules.ToDictionary(r => r.Id);
            var resetRuntimeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var previous in old.Values)
            {
                bool replaced = !next.TryGetValue(previous.Id, out var rule) || !previous.SameDefinition(rule);
                if (replaced)
                {
                    var rows = _rows.Values.Where(r => r.RuleId == previous.Id).ToList();
                    if (rows.Count > 0)
                    {
                        var archive = previous.Copy();
                        archive.Id = Guid.NewGuid().ToString("N");
                        archive.Name += "（归档 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "）";
                        archive.Enabled = false;
                        _archives.Add(archive);
                        foreach (var row in rows)
                        {
                            _rows.Remove(row.Key);
                            Deactivate(row);
                            row.RuleId = archive.Id;
                            _rows.Add(row.Key, row);
                        }
                    }
                    resetRuntimeIds.Add(previous.Id);
                }
                else if (previous.Enabled != rule.Enabled)
                {
                    resetRuntimeIds.Add(previous.Id);
                    if (!rule.Enabled)
                        foreach (var row in _rows.Values.Where(r => r.RuleId == rule.Id)) Deactivate(row);
                }
            }
            foreach (var row in _waiting.Keys.ToList()) _waiting[row] = next[row.RuleId];
            _rules = rules;
            foreach (var station in _stations.Values)
            {
                foreach (var ruleId in resetRuntimeIds) station.RuleStates.Remove(ruleId);
                station.IndexedRules.Clear();
                station.Subscribers.Clear();
                Activate(station);
            }
            _version++;
        }
    }
    private void Deactivate(PlcProcessStatisticsRow row)
    {
        if (_waiting.TryGetValue(row, out var rule))
        {
            Expire(row, rule, Stopwatch.GetTimestamp());
            _waiting.Remove(row);
        }
        row.CancelledCount += row.Pending.Count;
        row.Discarded += row.Pending.Count;
        row.Pending.Clear();
        row.DrainRemaining = 0;
        row.Active = false;
    }
    private static bool ContainsGroup(Station station, List<PlcProcessStatisticsCondition> conditions) =>
        conditions.All(c => station.Points.Contains((c.ByteOffset, c.BitOffset)));

    private static bool? EvaluateGroup(Station station, List<PlcProcessStatisticsCondition> conditions, string mode)
    {
        bool anyMatch = false;
        bool anyMismatch = false;
        bool hasUnknown = false;
        foreach (var condition in conditions)
        {
            if (!station.Values.TryGetValue((condition.ByteOffset, condition.BitOffset), out var value) || !value.HasValue)
            {
                hasUnknown = true;
                continue;
            }
            if (value.Value == condition.ExpectedValue) anyMatch = true;
            else anyMismatch = true;
        }

        if (string.Equals(mode, "OR", StringComparison.OrdinalIgnoreCase))
        {
            if (anyMatch) return true;
            return hasUnknown ? (bool?)null : false;
        }

        if (anyMismatch) return false;
        return hasUnknown ? (bool?)null : true;
    }

    private void Activate(Station station)
    {
        foreach (var rule in _rules)
        {
            if (!rule.Enabled || !rule.AppliesTo(station.PlcId, station.DbNumber, station.Instance) || !ContainsGroup(station, rule.StartConditions) || !ContainsGroup(station, rule.EndConditions))
                continue;

            string key = RowKey(rule.Id, station);
            if (!_rows.TryGetValue(key, out var row))
                _rows.Add(key, row = new PlcProcessStatisticsRow { RuleId = rule.Id, PlcId = station.PlcId, DbNumber = station.DbNumber, StationInstance = station.Instance });

            row.Active = true;
            row.PlcName = station.PlcName;
            row.BlockName = station.BlockName;

            if (station.IndexedRules.Add(rule.Id))
            {
                foreach (var address in rule.StartConditions.Concat(rule.EndConditions)
                             .Select(c => (c.ByteOffset, c.BitOffset)).Distinct())
                {
                    if (!station.Subscribers.TryGetValue(address, out var list))
                        station.Subscribers[address] = list = new();
                    list.Add(rule);
                }
            }

            // 仅在规则首次具备全部点位时建立基线。热注册其他点位时不能重置正在运行规则的边沿状态。
            if (!station.RuleStates.ContainsKey(rule.Id))
            {
                station.RuleStates[rule.Id] = new RuleRuntime
                {
                    StartSatisfied = EvaluateGroup(station, rule.StartConditions, rule.StartMatchMode),
                    EndSatisfied = EvaluateGroup(station, rule.EndConditions, rule.EndMatchMode)
                };
            }
        }
    }

    internal void Register(object owner, PlcSignalStatisticsRow point, bool? initialValue, bool activateRules)
    {
        lock (_sync)
        {
            string key = StationKey(point.PlcId, point.DbNumber);
            if (!_stations.TryGetValue(key, out var station) || !ReferenceEquals(station.Owner, owner))
            {
                foreach (var row in _rows.Values.Where(r => r.PlcId == point.PlcId && r.DbNumber == point.DbNumber))
                    Deactivate(row);
                _stations[key] = station = new Station { Owner = owner, PlcId = point.PlcId, DbNumber = point.DbNumber, Instance = point.StationInstance };
            }

            station.PlcName = point.PlcName;
            station.BlockName = point.BlockName;
            station.Points.Add((point.ByteOffset, point.BitOffset));
            station.Values[(point.ByteOffset, point.BitOffset)] = initialValue;
            if (activateRules) Activate(station);
            _version++;
        }
    }
    internal void Unregister(object owner)
    {
        lock (_sync)
        {
            foreach (var key in _stations.Where(p => ReferenceEquals(p.Value.Owner, owner)).Select(p => p.Key).ToList())
            {
                var station = _stations[key];
                foreach (var row in _rows.Values.Where(r => r.PlcId == station.PlcId && r.DbNumber == station.DbNumber)) Deactivate(row);
                _stations.Remove(key); _version++;
            }
        }
    }
    internal void CancelSession(object owner)
    {
        lock (_sync)
        {
            foreach (var station in _stations.Values.Where(s => ReferenceEquals(s.Owner, owner)))
                Rebaseline(station);
            _version++;
        }
    }

    private void Rebaseline(Station station)
    {
        foreach (var id in station.RuleStates.Keys)
            Deactivate(_rows[RowKey(id, station)]);
        station.RuleStates.Clear();
        Activate(station);
    }

    internal void ObserveBatch(object owner, List<PlcSignalStatisticsRow> points, long tick, DateTime now, bool maintenance)
    {
        lock (_sync)
        {
            foreach (var group in points.GroupBy(p => (p.PlcId, p.DbNumber)))
            {
                if (!_stations.TryGetValue(StationKey(group.Key.PlcId, group.Key.DbNumber), out var station) ||
                    !ReferenceEquals(station.Owner, owner)) continue;
                var affected = new HashSet<PlcProcessStatisticsRule>();
                foreach (var point in group)
                {
                    var address = (point.ByteOffset, point.BitOffset);
                    station.Values[address] = point.CurrentValue;
                    if (station.Subscribers.TryGetValue(address, out var rules)) affected.UnionWith(rules);
                }
                if (maintenance) { Rebaseline(station); _version++; continue; }
                foreach (var rule in affected)
                {
                    var state = station.RuleStates[rule.Id];
                    var start = EvaluateGroup(station, rule.StartConditions, rule.StartMatchMode);
                    var end = EvaluateGroup(station, rule.EndConditions, rule.EndMatchMode);
                    bool begin = state.StartSatisfied == false && start == true;
                    bool finish = state.EndSatisfied == false && end == true;
                    state.StartSatisfied = start;
                    state.EndSatisfied = end;
                    if (!begin && !finish) continue;
                    var row = _rows[RowKey(rule.Id, station)];
                    Expire(row, rule, tick);
                    HandleEdges(row, rule, begin, finish, tick, now);
                    if (row.Pending.Count > 0) _waiting[row] = rule;
                    else _waiting.Remove(row);
                    _version++;
                }
            }
        }
    }

    // Discard all ambiguous starts and consume their observed end edges before accepting another pair.
    private static void Drain(PlcProcessStatisticsRow row)
    {
        row.DrainRemaining += row.Pending.Count;
        row.Discarded += row.Pending.Count;
        row.Pending.Clear();
    }

    private bool Expire(PlcProcessStatisticsRow row, PlcProcessStatisticsRule rule, long tick)
    {
        double seconds = rule.TimeoutSeconds;
        if (!rule.ExpireOnTimeout || seconds <= 0 || row.Pending.Count == 0 ||
            (tick - row.Pending.Peek()) / (double)Stopwatch.Frequency <= seconds) return false;
        while (row.Pending.Count > 0 && (tick - row.Pending.Peek()) / (double)Stopwatch.Frequency > seconds)
        {
            row.ExpiredCount++;
            row.Discarded++;
            row.DrainRemaining++;
            row.Pending.Dequeue();
        }
        // Later FIFO starts must drain as well, since a late end carries no identity.
        Drain(row);
        _version++;
        return true;
    }

    internal void ExpireWaiting()
    {
        // A write may already have a commit timestamp but still be delivering its batch.
        // Enter the same server lock before finalising an idle deadline.
        IGrouping<object, PlcProcessStatisticsRow>[] groups;
        lock (_sync)
            groups = _waiting.Keys.GroupBy(row => _stations[StationKey(row.PlcId, row.DbNumber)].Owner).ToArray();
        foreach (var group in groups)
        {
            bool Sweep()
            {
                lock (_sync)
                {
                    long tick = Stopwatch.GetTimestamp();
                    foreach (var row in group)
                        if (_waiting.TryGetValue(row, out var rule) &&
                            ReferenceEquals(_stations[StationKey(row.PlcId, row.DbNumber)].Owner, group.Key) &&
                            Expire(row, rule, tick)) _waiting.Remove(row);
                    return true;
                }
            }
            if (group.Key is Rcs4SiemensS7Server server) server.WithMemoryLock(Sweep);
            else Sweep();
        }
    }

    private void HandleEdges(PlcProcessStatisticsRow row, PlcProcessStatisticsRule rule,
        bool begin, bool finish, long tick, DateTime now)
    {
        if (begin && finish)
        {
            row.SimultaneousCount++;
            row.Discarded++;
            Drain(row);
            return;
        }
        if (begin)
        {
            if (row.DrainRemaining > 0 || (!rule.Fifo && row.Pending.Count > 0) || row.Pending.Count >= MaxPending)
            {
                row.OverlapCount++;
                Drain(row);
                row.Discarded++;
                row.DrainRemaining++;
                return;
            }
            row.Pending.Enqueue(tick);
            return;
        }
        if (row.DrainRemaining > 0) { row.DrainRemaining--; return; }
        if (row.Pending.Count == 0) { row.UnmatchedEnds++; return; }
        double elapsed = (tick - row.Pending.Dequeue()) / (double)Stopwatch.Frequency;
        if (!rule.ExpireOnTimeout && rule.TimeoutSeconds > 0 && elapsed > rule.TimeoutSeconds)
            row.TimeoutCount++;
        row.Completed++;
        row.TotalSeconds += elapsed;
        row.LastSeconds = elapsed;
        row.LastEndUtc = now;
        row.MinSeconds = Math.Min(row.MinSeconds ?? elapsed, elapsed);
        row.MaxSeconds = Math.Max(row.MaxSeconds ?? elapsed, elapsed);
        RecordDurationSample(row, elapsed, now);
    }

    private void RecordDurationSample(PlcProcessStatisticsRow row, double elapsed, DateTime endUtc)
    {
        // Welford 在线算法：长期均值/方差不受 1000 条滚动样本窗口影响。
        row.DistributionSampleCount++;
        double delta = elapsed - row.DistributionMeanSeconds;
        row.DistributionMeanSeconds += delta / row.DistributionSampleCount;
        double deltaAfterMean = elapsed - row.DistributionMeanSeconds;
        row.DistributionM2Seconds += delta * deltaAfterMean;

        row.RecentSamples ??= new PlcDurationWindow();
        row.RecentSamples.Append(new PlcProcessDurationSample(elapsed, endUtc, ++_sequence));
    }

    internal long Version { get { lock (_sync) return _version; } }

    internal List<PlcProcessStatisticsRow> Snapshot(bool includeSamples = false, Func<PlcProcessStatisticsRow, bool> filter = null)
    {
        lock (_sync)
        {
            var rules = _rules.Concat(_archives).ToDictionary(r => r.Id); long tick = Stopwatch.GetTimestamp();
            return _rows.Values.Where(r => rules.ContainsKey(r.RuleId)).Select(row =>
            {
                var rule = rules[row.RuleId];
                row.RuleName = rule.Name;
                row.MatchText = rule.MatchText;
                if (filter != null && !filter(row)) return null;
                var copy = row.Copy(includeSamples); copy.RuleName = rule.Name; copy.PendingCount = row.Pending.Count;
                copy.CurrentSeconds = row.Active && row.Pending.Count > 0 ? Math.Max(0, (tick - row.Pending.Peek()) / (double)Stopwatch.Frequency) : (double?)null;
                copy.Status = !rule.Enabled ? "规则停用" : !row.Active ? "未运行" : row.DrainRemaining > 0 ? $"等待排空 {row.DrainRemaining} 个结束沿" : row.Pending.Count == 0 ? "等待开始" : rule.TimeoutSeconds > 0 && copy.CurrentSeconds > rule.TimeoutSeconds ? "计时超时" : "计时中";
                copy.Pending = new Queue<long>(); return copy;
            }).Where(row => row != null).ToList();
        }
    }
    internal void Reset(IEnumerable<string> keys)
    {
        var selected = keys == null ? null : new HashSet<string>(keys);
        lock (_sync)
        {
            foreach (var row in _rows.Values)
            {
                if (selected != null && !selected.Contains(row.Key)) continue;
                row.Completed = row.Discarded = row.UnmatchedEnds = row.TimeoutCount = row.OverlapCount = row.CancelledCount = 0; row.TotalSeconds = 0; row.MinSeconds = row.MaxSeconds = row.LastSeconds = null; row.LastEndUtc = null;
                row.DistributionSampleCount = 0; row.DistributionMeanSeconds = 0; row.DistributionM2Seconds = 0; row.RecentSamples = new();
                _waiting.Remove(row);
                row.Pending.Clear(); row.DrainRemaining = row.ExpiredCount = row.SimultaneousCount = 0; _version++;
            }
        }
        ThreadPool.QueueUserWorkItem(_ => Save());
    }
    internal void Save(bool reportFailure = false)
    {
        lock (_saveLock)
        {
            SavedState snapshot; long version;
            lock (_sync)
            {
                if (_loadFailed || _savedVersion == _version) return;
                version = _version; snapshot = new SavedState { SchemaVersion = 2, Archives = _archives.Select(r => r.Copy()).ToList(), Rules = _rules.Select(r => r.Copy()).ToList(), Rows = _rows.Values.Select(r => r.Copy()).ToList() };
            }
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)); IoFile.WriteAllText(temp, JsonConvert.SerializeObject(snapshot, Formatting.None));
                if (IoFile.Exists(_path)) IoFile.Replace(temp, _path, _path + ".bak"); else IoFile.Move(temp, _path);
                lock (_sync) { _savedVersion = version; _error = ""; }
            }
            catch (Exception ex)
            {
                lock (_sync) _error = "流程统计保存失败：" + ex.Message;
                if (reportFailure) throw new IOException("规则已在内存生效，保存失败：" + ex.Message, ex);
            }
            finally { try { if (IoFile.Exists(temp)) IoFile.Delete(temp); } catch { } }
        }
    }
}
