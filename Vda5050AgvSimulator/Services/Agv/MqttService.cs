using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using Vda5050AgvSimulator.Helpers;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Models.Mqtt;

namespace Vda5050AgvSimulator.Services.Agv;

/// <summary>兼容旧 UI 接口的通讯管理器；每车拥有独立 MQTT 客户端和发布循环。</summary>
public class MqttService
{
    private readonly ConcurrentDictionary<int, AgvCommunicationWorker> _workers = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _managerCancellation;
    private Task? _managerTask;
    private volatile MqttConfigModel? _config;
    private volatile bool _enabled;
    private volatile bool _shutdown;
    private volatile bool _publishing;
    private ObservableCollection<MqttMessageModel> Messages { get; } = [];
    private const bool EnableHighFrequencyMqttUiLog = false;
    private const int MaxMqttMessageCount = 300;
    private const int MaxMqttPayloadLengthForUi = 500;
    private const int MqttMessageUiFlushIntervalMs = 200;
    private const int MaxPendingMqttUiMessageCount = 500;
    private const int MaxMqttUiFlushBatchSize = 100;
    private readonly ConcurrentQueue<MqttMessageModel> _pendingMessages = new();
    private int _pendingMessageCount, _messageFlushScheduled;
    private long _droppedUiMessages;
    private long _lastReceiveHeartbeat;
    private long _lastSendHeartbeat;

    // 兼容原全局连接按钮：表示通讯服务已启用，不代表每辆车均连接成功。
    public bool IsConnected => _enabled;
    public int ConnectedAgvCount => _workers.Values.Count(w => w.IsConnected);
    public bool IsAgvConnected(int deviceId) => _workers.TryGetValue(deviceId, out var w) && w.IsConnected;

    internal bool IsAgvConnected(AgvModel agv) => _enabled && agv.OnlineStatus == 1 &&
                                                  !agv.IsRemovedFromStore &&
                                                  _workers.TryGetValue(agv.DeviceID, out var worker) &&
                                                  ReferenceEquals(worker.Agv, agv) && worker.IsConnected;

    public event Action<bool>? ConnectionChanged;

    // 业务事件与可选日志/观察事件分离，UI 不再负责订单转发。
    internal event Action<AgvModel, string, string, bool, long>? CommandReceived;
    public event Action<string, string, string, string>? MessageReceived;

    public MqttService()
    {
        _config = ConfigStoreService.Instance.MqttConfig;
        ConfigStoreService.Instance.MqttConfigChanged += OnMqttConfigChanged;
    }

    private MqttConfigModel GetCurrentConfig() => _config ?? ConfigStoreService.Instance.MqttConfig;
    internal MqttConfigModel CurrentConfig => GetCurrentConfig();
    internal bool IsPublishing => _enabled && _publishing;
    internal void SetPublishing(bool enabled) => _publishing = enabled;

    public Task ConnectAsync() => ConnectAsync(ConfigStoreService.Instance.MqttConfig);

    public async Task ConnectAsync(MqttConfigModel? config)
    {
        var notify = false;
        var success = false;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_enabled || _shutdown) return;
            notify = true;
            if (config == null) throw new ArgumentNullException(nameof(config));
            _config = config;
            // 短生命周期探测客户端仅验证 Broker/账号，不订阅、不发布，不参与车辆通讯。
            // 无车辆时也能保持旧版连接按钮行为；探测结束立即断开。
            var probeId = "sim_probe_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            await ProbeBrokerAsync(config, probeId).ConfigureAwait(false);
            if (_shutdown) return;
            _managerCancellation = new CancellationTokenSource();
            _enabled = true;
            var token = _managerCancellation.Token;
            _managerTask = Task.Run(() => ManageWorkersAsync(token));
            success = true;
            AddSystemMessage("MQTT服务已启用：每车独立客户端。");
        }
        catch (Exception ex)
        {
            AddSystemMessage("MQTT连接失败：" + ex.Message);
        }
        finally
        {
            _lifecycle.Release();
        }

        if (notify) ConnectionChanged?.Invoke(success);
    }

    public async Task DisconnectAsync()
    {
        var notify = false;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            notify = _enabled;
            _enabled = false;
            _publishing = false;
            if (_managerCancellation != null)
            {
                var cancellation = _managerCancellation;
                try
                {
                    try
                    {
                        cancellation.Cancel();
                    }
                    catch (Exception ex)
                    {
                        FreezeDiagnosticService.Write("MQTT管理器取消异常：" + ex);
                    }

                    if (_managerTask != null) await _managerTask.ConfigureAwait(false);
                }
                finally
                {
                    cancellation.Dispose();
                    _managerCancellation = null;
                    _managerTask = null;
                    AgvPerformanceMetrics.ResetCommunication();
                }
            }

            AddSystemMessage("MQTT服务已断开，所有车辆客户端已释放。");
        }
        catch (Exception ex)
        {
            AddSystemMessage("MQTT断开异常：" + ex.Message);
            FreezeDiagnosticService.Write("MQTT断开异常：" + ex);
            if (_shutdown) throw; // 真正退出时由调用方报告失败，不把异常当作清理成功。
        }
        finally
        {
            _lifecycle.Release();
        }

        if (notify) ConnectionChanged?.Invoke(false);
    }

    // 仅在应用真正退出时调用。普通断开仍保留再次连接能力。
    internal async Task ShutdownAsync()
    {
        _shutdown = true;
        ConfigStoreService.Instance.MqttConfigChanged -= OnMqttConfigChanged;
        await DisconnectAsync().ConfigureAwait(false);
    }

    private void OnMqttConfigChanged(object? sender, MqttConfigModel config)
    {
        if (_shutdown) return;
        _config = config;
        AddSystemMessage("MQTT运行期配置已同步；连接参数变化时逐车重连。");
    }

    private async Task ManageWorkersAsync(CancellationToken token)
    {
        var store = AgvStoreService.Instance;
        var vehicles = new List<AgvModel>();
        var wanted = new Dictionary<int, AgvModel>();
        AgvPerformanceMetrics.ResetCommunication();
        var nextStatistics = 0L;
        var lastStatistics = 0.0;
        var clock = Stopwatch.StartNew();
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    wanted.Clear();
                    if (IsPublishing)
                    {
                        store.CopySnapshotTo(vehicles);
                        foreach (var agv in vehicles)
                            if (!agv.IsRemovedFromStore && agv.OnlineStatus == 1 && !wanted.ContainsKey(agv.DeviceID))
                                wanted.Add(agv.DeviceID, agv);
                    }

                    foreach (var pair in _workers)
                    {
                        var worker = pair.Value;
                        if (!wanted.TryGetValue(pair.Key, out var agv) || !ReferenceEquals(agv, worker.Agv))
                            worker.RequestStop();
                        if (worker.Completion.IsCompleted)
                        {
                            // 旧连接完全退出后才能复用同一车号/ClientId。
                            if (_workers.TryRemove(pair.Key, out var removed))
                                await removed.DisposeAsync().ConfigureAwait(false);
                        }
                    }

                    foreach (var pair in wanted)
                    {
                        if (_workers.ContainsKey(pair.Key)) continue;
                        var worker = new AgvCommunicationWorker(this, pair.Value, token);
                        if (_workers.TryAdd(pair.Key, worker)) worker.Start();
                        else await worker.DisposeAsync().ConfigureAwait(false);
                    }

                    if (clock.ElapsedMilliseconds >= nextStatistics)
                    {
                        nextStatistics = clock.ElapsedMilliseconds + 5000;
                        FreezeDiagnosticService.Write(
                            $"MQTT单车通讯：期望在线={wanted.Count}，客户端={_workers.Count}，真实已连接={ConnectedAgvCount}");
                        var sampleTime = clock.Elapsed.TotalSeconds;
                        LogCommunicationMetrics(sampleTime - lastStatistics);
                        lastStatistics = sampleTime;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    FreezeDiagnosticService.WriteRateLimited("MQTT_AGV_MANAGER", "通讯管理异常：" + ex);
                }

                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            var workers = _workers.Values.ToArray();
            foreach (var worker in workers) worker.RequestStop();
            await Task.WhenAll(workers.Select(w => w.DisposeAsync())).ConfigureAwait(false);
            _workers.Clear();
        }
    }

    internal static async Task ProbeBrokerAsync(MqttConfigModel config, string clientId)
    {
        using var probe = new MqttFactory().CreateMqttClient();
        using var timeout = new CancellationTokenSource(5000);
        await probe.ConnectAsync(BuildOptions(config, clientId), timeout.Token).ConfigureAwait(false);
        if (!probe.IsConnected) throw new InvalidOperationException("Broker 拒绝连接。");
        await probe.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), timeout.Token)
            .ConfigureAwait(false);
    }

    internal static MqttClientOptions BuildOptions(MqttConfigModel config, string clientId)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithClientId(clientId)
            .WithTcpServer(config.ServerIp, config.ServerPort)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(config.KeepAliveSeconds))
            .WithCleanSession();
        if (!string.IsNullOrWhiteSpace(config.Username)) builder.WithCredentials(config.Username, config.Password);
        return builder.Build();
    }

    internal void Receive(AgvCommunicationWorker worker, string topic, string payload, long received)
    {
        if (!IsPublishing || worker.Agv.IsRemovedFromStore || worker.Agv.OnlineStatus != 1 ||
            !_workers.TryGetValue(worker.DeviceId, out var current) || !ReferenceEquals(current, worker)) return;
        var type = MqttTopicHelper.GetMessageType(topic);
        var serial = worker.SerialNumber;
        try
        {
            // 每个 MQTTnet 客户端自身按接收顺序回调；业务仍由单车 FIFO 顺序执行。
            RecordHeartbeat(ref _lastReceiveHeartbeat, "MQTT_RECV");
            var isOrder = topic.EndsWith("/order", StringComparison.OrdinalIgnoreCase);
            if (isOrder || topic.EndsWith("/instantActions", StringComparison.OrdinalIgnoreCase))
                CommandReceived?.Invoke(worker.Agv, topic, payload, isOrder, received);
            // 保留原公开观察事件；业务执行已入队，观察者不得再次转发订单。
            MessageReceived?.Invoke(topic, payload, type, serial);
            AddMessage("收到", topic, payload, type, serial);
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited($"MQTT_RECV_{serial}", "单车接收回调异常：" + ex);
        }
    }

    // 仅由对应仿真线程调用；通讯单元按车型对象引用校验生命周期。
    internal void RecordRouteEnd(AgvModel agv, long reached)
    {
        if (IsPublishing && _workers.TryGetValue(agv.DeviceID, out var worker) && ReferenceEquals(worker.Agv, agv))
            worker.RecordRouteEnd(agv.CurrentOrderId, agv.CurrentOrderUpdateId, agv.PositionID, agv.LastNodeSequenceId,
                reached);
    }

    internal void RecordRouteResume(AgvModel agv, string previousOrder, int previousUpdate, int previousNode,
        int previousSequence, string order, int update, long received, long applied)
    {
        if (IsPublishing && _workers.TryGetValue(agv.DeviceID, out var worker) && ReferenceEquals(worker.Agv, agv))
            worker.RecordRouteResume(previousOrder, previousUpdate, previousNode, previousSequence, order, update,
                received, applied);
    }

    internal void RecordPublished() => RecordHeartbeat(ref _lastSendHeartbeat, "MQTT_PUBLISH");

    private static void RecordHeartbeat(ref long last, string name)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Volatile.Read(ref last);
        if ((previous == 0 || now - previous >= Stopwatch.Frequency) &&
            Interlocked.CompareExchange(ref last, now, previous) == previous)
            FreezeDiagnosticService.Heartbeat(name);
    }

    internal void RequestState(AgvModel agv, bool factsheet = false, bool critical = false)
    {
        if (IsPublishing && _workers.TryGetValue(agv.DeviceID, out var worker) && ReferenceEquals(worker.Agv, agv))
            worker.RequestState(factsheet, critical);
    }

    // 仅由每车自己的仿真线程调用，通讯循环不进入车锁。
    internal int SampleOnSimulationThread(AgvModel agv)
    {
        return IsPublishing && _workers.TryGetValue(agv.DeviceID, out var worker) && ReferenceEquals(worker.Agv, agv)
            ? worker.SampleOnSimulationThread()
            : 100;
    }

    private void LogCommunicationMetrics(double seconds)
    {
        long state = 0,
            vis = 0,
            critical = 0,
            overflow = 0,
            ct = 0,
            cc = 0,
            jt = 0,
            jc = 0,
            st = 0,
            sc = 0,
            wt = 0,
            max = 0;
        double? Mean(long ticks, long count) => count == 0 ? null : ticks * 1000.0 / Stopwatch.Frequency / count;
        var rows = new List<AgvPerformanceMetrics.CommunicationRow>(_workers.Count);
        foreach (var worker in _workers.Values)
        {
            var m = worker.TakeMetrics();
            state += m.State;
            vis += m.Vis;
            critical += m.Critical;
            overflow += m.Overflow;
            ct += m.CaptureTicks;
            cc += m.CaptureCount;
            jt += m.JsonTicks;
            jc += m.JsonCount;
            st += m.SendTicks;
            sc += m.SendCount;
            wt += m.CriticalWaitTicks;
            max = Math.Max(max, m.CriticalMaxTicks);
            rows.Add(new AgvPerformanceMetrics.CommunicationRow(worker.Agv, m.State, m.Vis, m.Critical, m.Overflow,
                Mean(m.CaptureTicks, m.CaptureCount), Mean(m.JsonTicks, m.JsonCount), Mean(m.SendTicks, m.SendCount),
                Mean(m.CriticalWaitTicks, m.Critical), m.Critical == 0 ? null : Mean(m.CriticalMaxTicks, 1)));
        }

        string F(double? value) => value.HasValue ? value.Value.ToString("F3") + "ms" : "无样本";
        var capture = Mean(ct, cc);
        var json = Mean(jt, jc);
        var send = Mean(st, sc);
        var wait = Mean(wt, critical);
        var maximum = critical == 0 ? null : Mean(max, 1);
        var message = $"AGV通讯性能(约5s窗口)：State={state}，Visualization={vis}，关键State={critical}，" +
                      $"溢出丢弃={overflow}，采样均值={F(capture)}，JSON均值={F(json)}，" +
                      $"发送均值={F(send)}，关键等待均值={F(wait)}，最大={F(maximum)}";
        message += $"，UI日志淘汰={Interlocked.Exchange(ref _droppedUiMessages, 0)}";
        AgvPerformanceMetrics.PublishCommunication(message, state, vis, critical, overflow,
            capture, json, send, wait, maximum, seconds, [.. rows]);
        FreezeDiagnosticService.Write(message);
    }

    private Task PublishAsync(string serialNumber, string topic, string payload, int qos, bool retain,
        CancellationToken token)
    {
        if (int.TryParse(serialNumber, out var id) && _workers.TryGetValue(id, out var worker))
            return worker.PublishExternalAsync(topic, payload, qos, retain, token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 发布VDA5050 state状态消息。
    /// </summary>
    public Task PublishStateAsync(string serialNumber, string payload)
    {
        return PublishStateAsync(serialNumber, payload, CancellationToken.None);
    }

    internal Task PublishStateAsync(string serialNumber, string payload, CancellationToken token)
    {
        var config = GetCurrentConfig();

        if (config == null)
        {
            AddSystemMessage("MQTT配置为空，无法发布 state");
            return Task.CompletedTask;
        }

        var topic = MqttTopicHelper.ResolveTopic(config.StatePublishTopic, serialNumber);

        return PublishAsync(serialNumber, topic, payload, config.Qos, config.RetainState, token);
    }

    /// <summary>
    /// 发布VDA5050 visualization可视化消息。
    /// </summary>
    public Task PublishVisualizationAsync(string serialNumber, string payload)
    {
        return PublishVisualizationAsync(serialNumber, payload, CancellationToken.None);
    }

    internal Task PublishVisualizationAsync(string serialNumber, string payload, CancellationToken token)
    {
        var config = GetCurrentConfig();

        if (config == null)
        {
            AddSystemMessage("MQTT配置为空，无法发布 visualization");
            return Task.CompletedTask;
        }

        var topic = MqttTopicHelper.ResolveTopic(config.VisualizationPublishTopic, serialNumber);

        return PublishAsync(serialNumber, topic, payload, config.Qos, config.RetainVisualization, token);
    }

    /// <summary>
    /// 发布VDA5050 connection连接状态消息。
    /// </summary>
    public Task PublishConnectionAsync(string serialNumber, string payload)
    {
        return PublishConnectionAsync(serialNumber, payload, CancellationToken.None);
    }

    internal Task PublishConnectionAsync(string serialNumber, string payload, CancellationToken token)
    {
        var config = GetCurrentConfig();

        if (config == null)
        {
            AddSystemMessage("MQTT配置为空，无法发布 connection");
            return Task.CompletedTask;
        }

        var topic = MqttTopicHelper.ResolveTopic(config.ConnectionPublishTopic, serialNumber);

        return PublishAsync(serialNumber, topic, payload, config.Qos, config.RetainConnection, token);
    }

    /// <summary>
    /// 发布VDA5050 factsheet能力说明消息。
    /// </summary>
    public Task PublishFactSheetAsync(string serialNumber, string payload)
    {
        return PublishFactSheetAsync(serialNumber, payload, CancellationToken.None);
    }

    internal Task PublishFactSheetAsync(string serialNumber, string payload, CancellationToken token)
    {
        var config = GetCurrentConfig();

        if (config == null)
        {
            AddSystemMessage("MQTT配置为空，无法发布 factsheet");
            return Task.CompletedTask;
        }

        var topic = MqttTopicHelper.ResolveTopic(config.FactSheetPublishTopic, serialNumber);

        return PublishAsync(serialNumber, topic, payload, config.Qos, config.RetainFactSheet, token);
    }

    /// <summary>
    /// 添加系统类型MQTT消息。
    /// </summary>
    internal void AddSystemMessage(string message)
    {
        AddMessage("系统", "MQTT", message, "system", string.Empty);
    }

    /// <summary>
    /// 添加MQTT消息记录到消息集合。
    /// 优化点：
    /// 1、高频 state / visualization / connection 默认不进界面日志。
    /// 2、剩余日志先进入内存队列，再每 200ms 批量刷新一次UI。
    /// 3、限制界面最多保留 300 条，避免 ObservableCollection 长期增长。
    /// </summary>
    internal void AddMessage(string direction, string topic, string payload, string messageType, string serialNumber)
    {
        if (!ShouldRecordMqttMessage(direction, messageType))
        {
            return;
        }

        // UI日志是有界观察数据，不参与业务指令或关键State的可靠性。
        // 先预留容量再创建模型，避免满载时仍分配报文字符串。
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)) return;
        if (!TryReserveUiMessage()) return;
        try
        {
            if (!string.IsNullOrEmpty(payload) && payload.Length > MaxMqttPayloadLengthForUi)
                payload = payload.Substring(0, MaxMqttPayloadLengthForUi) + "...";
            var model = new MqttMessageModel
            {
                Time = DateTime.Now, Direction = direction, Topic = topic, Payload = payload,
                MessageType = messageType, SerialNumber = serialNumber
            };
            _pendingMessages.Enqueue(model);
        }
        catch
        {
            Interlocked.Decrement(ref _pendingMessageCount);
            throw;
        }

        ScheduleMessageFlush();
    }

    private bool TryReserveUiMessage()
    {
        // 包括尚未入队的预留槽；CAS 保证容量不突破上限。
        // 满时优先淘汰最旧已入队日志；激烈竞争时允许丢弃本条观察日志。
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var count = Volatile.Read(ref _pendingMessageCount);
            if (count >= MaxPendingMqttUiMessageCount)
            {
                if (_pendingMessages.TryDequeue(out _))
                {
                    Interlocked.Decrement(ref _pendingMessageCount);
                    Interlocked.Increment(ref _droppedUiMessages);
                }
                else break;

                continue;
            }

            if (Interlocked.CompareExchange(ref _pendingMessageCount, count + 1, count) == count) return true;
        }

        Interlocked.Increment(ref _droppedUiMessages);
        return false;
    }

    private void ScheduleMessageFlush()
    {
        if (Interlocked.CompareExchange(ref _messageFlushScheduled, 1, 0) != 0) return;
        _ = ScheduleMessageFlushAsync(Application.Current?.Dispatcher);
    }

    private async Task ScheduleMessageFlushAsync(Dispatcher? dispatcher)
    {
        try
        {
            await Task.Delay(MqttMessageUiFlushIntervalMs).ConfigureAwait(false);
            if (dispatcher == null) FlushPendingMqttMessages();
            else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                await dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)FlushPendingMqttMessages).Task
                    .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited("MQTT_UI_LOG_FLUSH", "MQTT观察日志刷新异常：" + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _messageFlushScheduled, 0);
            // 先清标志再查队列，与生产者入队后调度配对，避免丢失唤醒。
            if (!_pendingMessages.IsEmpty && (dispatcher == null ||
                                              (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)))
                ScheduleMessageFlush();
        }
    }

    /// <summary>
    /// 判断是否需要记录到界面MQTT日志。
    /// </summary>
    private static bool ShouldRecordMqttMessage(string direction, string messageType)
    {
        if (string.Equals(direction, "系统", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(messageType, "system", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(messageType, "subscribe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(messageType, "order", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(messageType, "instantActions", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!EnableHighFrequencyMqttUiLog &&
            (string.Equals(messageType, "state", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(messageType, "visualization", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(messageType, "connection", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(messageType, "factsheet", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 批量刷新待显示的MQTT消息到UI集合。
    /// </summary>
    private void FlushPendingMqttMessages()
    {
        // 一次最多取500条，保留最新100条；不占用生产者的公共锁。
        var pendingMessages = new Queue<MqttMessageModel>(MaxMqttUiFlushBatchSize);
        for (var i = 0; i < MaxPendingMqttUiMessageCount && _pendingMessages.TryDequeue(out var model); i++)
        {
            Interlocked.Decrement(ref _pendingMessageCount);
            if (pendingMessages.Count == MaxMqttUiFlushBatchSize)
            {
                pendingMessages.Dequeue();
                Interlocked.Increment(ref _droppedUiMessages);
            }

            pendingMessages.Enqueue(model);
        }

        // 按时间正序逐条插到顶部，最终最新消息位于第一行。
        foreach (var message in pendingMessages)
        {
            Messages.Insert(0, message);
        }

        while (Messages.Count > MaxMqttMessageCount)
        {
            Messages.RemoveAt(Messages.Count - 1);
        }
    }

    /// <summary>
    /// 将整数QoS转换为MQTTNet使用的QoS枚举。
    /// </summary>
    internal static MqttQualityOfServiceLevel ToMqttQos(int qos)
    {
        return qos switch
        {
            <= 0 => MqttQualityOfServiceLevel.AtMostOnce,
            1 => MqttQualityOfServiceLevel.AtLeastOnce,
            _ => MqttQualityOfServiceLevel.ExactlyOnce
        };
    }
}