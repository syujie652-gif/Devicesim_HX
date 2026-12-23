using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Client;
using Vda5050AgvSimulator.Helpers;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Models.Mqtt;

namespace Vda5050AgvSimulator.Services.Agv;

/// <summary>
/// 单车通讯运行单元。每个实例独占 MQTTnet Client、TCP 连接、发送串行门和定时节拍。
/// 异步网络 I/O 不占用专用仿真线程；车辆之间不共享发布锁和报文队列。
/// </summary>
internal sealed class AgvCommunicationWorker
{
    private readonly MqttService _owner;
    private readonly CancellationTokenSource _stop;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _signalGate = new();
    private bool _disposed;
    private volatile Task? _stopTask;
    private volatile IMqttClient? _client;

    private volatile bool _ready;

    // 仅仿真线程采集；通讯循环只读取已脱离可变 AGV 模型的快照。
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly VdaPayloadBuilder.RouteSnapshotCache _routeCache = new();
    private readonly Queue<StateFrame> _criticalStates = new();
    private StateFrame? _latestState;
    private VdaPayloadBuilder.VisualizationSnapshot? _latestVisualization;
    private long _epoch;
    private long _sampleEpoch = -1;
    private long _sequence;
    private long _nextStateSample;
    private long _nextVisSample;
    private bool _lastMoving;
    private int _refreshState;

    private const int MaxCriticalStates = 128;

    // 只跟踪最近一次已完成且无缓存续段的路线。记录绑定实际State快照，不从网络线程读取车锁。
    private RouteGapTrace? _routeGap;

    private sealed class RouteGapTrace
    {
        internal readonly string Order, Node;
        internal readonly int Update, NodeSequence;
        internal readonly long Reached, Epoch;
        internal long Published;
        internal bool Resumed;

        internal RouteGapTrace(string order, int update, int node, int sequence, long reached, long epoch)
        {
            Order = order;
            Update = update;
            Node = node.ToString();
            NodeSequence = sequence;
            Reached = reached;
            Epoch = epoch;
        }

        internal bool Matches(VdaPayloadBuilder.StateSnapshot snapshot) =>
            snapshot.CapturedAt >= Reached && snapshot.orderId == Order && snapshot.orderUpdateId == Update &&
            snapshot.lastNodeId == Node && snapshot.lastNodeSequenceId == NodeSequence;
    }

    private static double DeltaMs(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    internal void RecordRouteEnd(string order, int update, int node, int sequence, long reached)
    {
        if (string.IsNullOrEmpty(order) || node <= 0 || !IsConnected) return;
        lock (_signalGate)
        {
            if (!CanCommit(Volatile.Read(ref _epoch))) return;
            _routeGap = new RouteGapTrace(order, update, node, sequence, reached, Volatile.Read(ref _epoch));
        }
    }

    internal void RecordRouteResume(string previousOrder, int previousUpdate, int previousNode, int previousSequence,
        string order, int update, long received, long applied)
    {
        RouteGapTrace? trace;
        long published;
        lock (_signalGate)
        {
            trace = _routeGap;
            if (trace == null || trace.Resumed || !CanCommit(trace.Epoch) || applied < trace.Reached) return;
            // 手动改点/取消/订单头变化后不再把旧段结束与无关的新路线强行关联。
            if (trace.Order != previousOrder || trace.Update != previousUpdate ||
                trace.Node != previousNode.ToString() || trace.NodeSequence != previousSequence)
            {
                _routeGap = null;
                return;
            }

            trace.Resumed = true;
            published = trace.Published;
        }

        // 正负值均保留：负值说明下一订单早于该次完成/上报，不能归因RCS响应慢。
        var afterPublish = published == 0 ? "未观测到发布完成" : $"{DeltaMs(published, received):F2}ms";
        FreezeDiagnosticService.WriteRateLimited($"VDA_ROUTE_GAP_RESUME_{DeviceId}",
            $"AGV[{DeviceId}] 路线衔接：{trace.Order}/{trace.Update}@{trace.Node} -> {order}/{update}，trace={trace.Reached}，" +
            $"完成至接收={DeltaMs(trace.Reached, received):F2}ms，接收至应用={DeltaMs(received, applied):F2}ms，" +
            $"完成至应用={DeltaMs(trace.Reached, applied):F2}ms，State发布完成至接收={afterPublish}（非RCS纯处理时间）", 1000);
    }

    private void RecordRouteStatePublished(StateFrame frame, long sendStarted, long published)
    {
        var trace = frame.Gap;
        if (trace == null) return;
        lock (_signalGate)
        {
            if (!CanCommit(trace.Epoch) || trace.Published != 0) return;
            trace.Published = published;
        }

        FreezeDiagnosticService.WriteRateLimited($"VDA_ROUTE_GAP_STATE_{DeviceId}",
            $"AGV[{DeviceId}] 路线完成上报：{trace.Order}/{trace.Update}@{trace.Node}，trace={trace.Reached}，" +
            $"完成至采样={DeltaMs(trace.Reached, frame.Snapshot.CapturedAt):F2}ms，" +
            $"采样至发送调用={DeltaMs(frame.Snapshot.CapturedAt, sendStarted):F2}ms，" +
            $"发送调用至完成={DeltaMs(sendStarted, published):F2}ms，完成至发布完成={DeltaMs(trace.Reached, published):F2}ms", 1000);
    }

    private sealed class StateFrame
    {
        internal readonly long Sequence;
        internal readonly VdaPayloadBuilder.StateSnapshot Snapshot;
        internal readonly bool Critical;
        internal readonly RouteGapTrace? Gap;

        internal StateFrame(long sequence, VdaPayloadBuilder.StateSnapshot snapshot, bool critical, RouteGapTrace? gap)
        {
            Sequence = sequence;
            Snapshot = snapshot;
            Critical = critical;
            Gap = gap;
        }
    }

    // 计数器按车隔离，管理器每5秒汇总；不为每个报文写日志。
    private long _stateCount, _visCount, _criticalCount, _overflowCount;
    private long _captureTicks, _captureCount, _jsonTicks, _jsonCount, _sendTicks, _sendCount, _criticalWaitTicks;
    private long _criticalMaxTicks;

    internal (long State, long Vis, long Critical, long Overflow, long CaptureTicks, long CaptureCount,
        long JsonTicks, long JsonCount, long SendTicks, long SendCount, long CriticalWaitTicks, long CriticalMaxTicks)
        TakeMetrics()
        => (Interlocked.Exchange(ref _stateCount, 0), Interlocked.Exchange(ref _visCount, 0),
            Interlocked.Exchange(ref _criticalCount, 0), Interlocked.Exchange(ref _overflowCount, 0),
            Interlocked.Exchange(ref _captureTicks, 0), Interlocked.Exchange(ref _captureCount, 0),
            Interlocked.Exchange(ref _jsonTicks, 0), Interlocked.Exchange(ref _jsonCount, 0),
            Interlocked.Exchange(ref _sendTicks, 0), Interlocked.Exchange(ref _sendCount, 0),
            Interlocked.Exchange(ref _criticalWaitTicks, 0), Interlocked.Exchange(ref _criticalMaxTicks, 0));

    private static void ObserveMax(ref long target, long value)
    {
        long old;
        do
        {
            old = Volatile.Read(ref target);
            if (value <= old) return;
        } while (Interlocked.CompareExchange(ref target, value, old) != old);
    }

    private int _factsheetRequests;
    private int _stateHeader;
    private int _connectionHeader;
    private int _visualizationHeader;
    private int _factsheetHeader;
    private const int MaxFactsheetRequests = 64;
    private const int SendTimeoutMs = 2000;
    public AgvModel Agv { get; }
    public int DeviceId { get; }
    public string SerialNumber { get; }
    public Task Completion { get; private set; } = Task.CompletedTask;
    public bool IsConnected => _ready && _client is { IsConnected: true };

    public AgvCommunicationWorker(MqttService owner, AgvModel agv, CancellationToken parent)
    {
        _owner = owner;
        Agv = agv;
        DeviceId = agv.DeviceID;
        SerialNumber = DeviceId.ToString();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(parent);
    }

    public void Start() => Completion = Task.Run(RunAsync);

    private bool Eligible => _stopTask == null && _owner.IsPublishing && !Agv.IsRemovedFromStore &&
                             Agv.DeviceID == DeviceId && Agv.OnlineStatus == 1;

    public void RequestState(bool factsheet, bool critical)
    {
        // 此入口由该车的仿真线程调用，关键事件在发生时采样，不延后到网络出队。
        lock (_signalGate)
        {
            if (_disposed || _stopTask != null || _stop.IsCancellationRequested) return;
            if (factsheet)
            {
                if (Volatile.Read(ref _factsheetRequests) < MaxFactsheetRequests)
                    Interlocked.Increment(ref _factsheetRequests);
                else
                    FreezeDiagnosticService.WriteRateLimited($"MQTT_FACTSHEET_FULL_{DeviceId}",
                        $"AGV[{DeviceId}] factsheet 请求积压达到上限。");
            }
        }

        if (critical && IsConnected)
        {
            var epoch = Volatile.Read(ref _epoch);
            CaptureStateOnSimulationThread(_owner.CurrentConfig, epoch, true);
        }
        else Interlocked.Exchange(ref _refreshState, 1);

        lock (_signalGate)
        {
            if (!_disposed) WakeLocked();
        }
    }

    private bool CanCommit(long epoch) => !_disposed && !_stop.IsCancellationRequested &&
                                          Eligible && IsConnected && epoch == Volatile.Read(ref _epoch);

    private void CaptureStateOnSimulationThread(MqttConfigModel config, long epoch, bool critical)
    {
        var started = Stopwatch.GetTimestamp();
        VdaPayloadBuilder.StateSnapshot snapshot;
        lock (Agv.SimulationStateLock)
        {
            // 清理与采样同锁，空闲车辆也会按 State 周期执行；无额外线程/定时器。
            Agv.InstantActions.Prune(Agv);
            snapshot = VdaPayloadBuilder.CaptureStateSnapshot(config, Agv, _routeCache, SerialNumber);
        }

        Interlocked.Add(ref _captureTicks, Stopwatch.GetTimestamp() - started);
        Interlocked.Increment(ref _captureCount);
        var overflow = false;
        lock (_signalGate)
        {
            if (!CanCommit(epoch)) return;
            var gap = _routeGap;
            var frame = new StateFrame(++_sequence, snapshot, critical,
                gap != null && gap.Epoch == epoch && gap.Published == 0 && gap.Matches(snapshot) ? gap : null);
            _latestState = frame;
            if (critical)
            {
                if (_criticalStates.Count >= MaxCriticalStates)
                {
                    // 有界保护：极端阻塞时淘汰最旧历史，保留最近的关键进度并记录丢失。
                    _criticalStates.Dequeue();
                    Interlocked.Increment(ref _overflowCount);
                    overflow = true;
                }

                _criticalStates.Enqueue(frame);
            }

            WakeLocked();
        }

        if (overflow)
            FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_CRITICAL_FULL_{DeviceId}",
                $"AGV[{DeviceId}] 关键State积压达到{MaxCriticalStates}，已淘汰最旧历史帧；检查网络/RCS负载。", 1000);
    }

    // 截止时间按原节拍推进；超期跳过历史帧，不在恢复时突发补发。
    internal static long AdvanceDeadline(long deadline, long now, int interval)
    {
        interval = Math.Max(1, interval);
        if (deadline > now) return deadline;
        return deadline + ((now - deadline) / interval + 1) * interval;
    }

    internal int SampleOnSimulationThread()
    {
        if (!Eligible || !IsConnected) return 100;
        var epoch = Volatile.Read(ref _epoch);
        var config = _owner.CurrentConfig;
        var now = _clock.ElapsedMilliseconds;
        if (_sampleEpoch != epoch)
        {
            _sampleEpoch = epoch;
            _nextStateSample = _nextVisSample = now;
        }

        var stateInterval = Math.Max(50, config.StatePublishIntervalMs);
        var regularVis = Math.Max(50, config.VisualizationPublishIntervalMs);
        // 仅用于选择采样周期，真正的坐标/状态仍由同一仿真线程在车锁内采集。
        var moving = !Agv.VdaPaused && (Agv.RunStatus == 1 || Agv.RouteRuntime is { IsRotating: true } ||
                                        (Agv.RunStatus == 2 && Agv.RouteRuntime != null));
        var visInterval = moving && config.MovingVisualizationPublishIntervalMs > 0
            ? Math.Min(regularVis, Math.Max(20, config.MovingVisualizationPublishIntervalMs))
            : regularVis;
        _nextStateSample = Math.Min(_nextStateSample, now + stateInterval);
        _nextVisSample = Math.Min(_nextVisSample, now + visInterval);
        if (_lastMoving != moving)
        {
            _lastMoving = moving;
            _nextVisSample = now;
        }

        if (Interlocked.Exchange(ref _refreshState, 0) != 0 || now >= _nextStateSample)
        {
            CaptureStateOnSimulationThread(config, epoch, false);
            _nextStateSample = AdvanceDeadline(_nextStateSample, _clock.ElapsedMilliseconds, stateInterval);
        }

        if (now >= _nextVisSample)
        {
            var started = Stopwatch.GetTimestamp();
            var snapshot = VdaPayloadBuilder.CaptureVisualizationSnapshot(config, Agv, SerialNumber);
            Interlocked.Add(ref _captureTicks, Stopwatch.GetTimestamp() - started);
            Interlocked.Increment(ref _captureCount);
            lock (_signalGate)
            {
                if (CanCommit(epoch))
                {
                    _latestVisualization = snapshot;
                    WakeLocked();
                }
            }

            _nextVisSample = AdvanceDeadline(_nextVisSample, _clock.ElapsedMilliseconds, visInterval);
        }

        return (int)Math.Max(1, Math.Min(100, Math.Min(_nextStateSample, _nextVisSample) - _clock.ElapsedMilliseconds));
    }

    private StateFrame? TakeState(long lastSequence)
    {
        lock (_signalGate)
        {
            // 普通帧不能超越尚待发送的关键帧，也不能回退到已经发送过的版本。
            while (_criticalStates.Count > 0)
            {
                var frame = _criticalStates.Dequeue();
                if (frame.Sequence > lastSequence) return frame;
            }

            return _latestState != null && _latestState.Sequence > lastSequence ? _latestState : null;
        }
    }

    private bool HasCriticalState
    {
        get
        {
            lock (_signalGate) return _criticalStates.Count > 0;
        }
    }

    private VdaPayloadBuilder.VisualizationSnapshot? LatestVisualization
    {
        get
        {
            lock (_signalGate) return _latestVisualization;
        }
    }

    private void ResetSamples()
    {
        // 新连接重新同步当前真实状态，不向 RCS 重放已经过时的旧会话状态。
        int discarded;
        lock (_signalGate)
        {
            Interlocked.Increment(ref _epoch);
            discarded = _criticalStates.Count;
            _criticalStates.Clear();
            _latestState = null;
            _latestVisualization = null;
            _routeGap = null;
            Interlocked.Exchange(ref _refreshState, 1);
        }

        if (discarded > 0)
            FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_SESSION_RESET_{DeviceId}",
                $"AGV[{DeviceId}] 连接会话结束，清理{discarded}条未发送历史关键State，新会话重新同步当前状态。", 1000);
    }

    private void WakeLocked()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    public void RequestStop()
    {
        // Cancel 可能触发 MQTTnet 回调，不能在通知锁或车锁内执行。
        lock (_signalGate)
        {
            if (_disposed || _stopTask != null) return;
            // 只发起一次取消；异步执行避免持有通知锁触发外部回调。
            _stopTask = Task.Run(() => _stop.Cancel());
        }
    }

    private static (string, int, string, string, string, int, int, string, string) ConnectionKey(MqttConfigModel c)
        => (c.ServerIp, c.ServerPort, c.Username, c.Password, c.ClientId, c.KeepAliveSeconds, c.Qos,
            c.OrderSubscribeTopic, c.InstantActionsSubscribeTopic);

    private string ResolveSubscription(string template)
    {
        if (string.IsNullOrWhiteSpace(template)) throw new InvalidOperationException("订阅 Topic 为空。");
        var segments = template.Replace("{serialNumber}", SerialNumber).Split('/');
        // HX 的 serialNumber 为第四段，只允许替换这一段的 +，不能订阅其他车辆。
        if (segments.Length != 5) throw new InvalidOperationException("单车订阅要求 VDA/版本/厂商/车号/消息类型 Topic。");
        if (segments[3] == "+") segments[3] = SerialNumber;
        if (segments[3] != SerialNumber || segments.Any(s => s.IndexOf('+') >= 0 || s.IndexOf('#') >= 0))
            throw new InvalidOperationException("订阅 Topic 未限定到当前 AGV。");
        return string.Join("/", segments);
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        var failures = 0;
        // 错峰建立连接，最多分散到约1秒；不限制已经连接车辆的发布并发。
        var stagger = (int)((uint)DeviceId * 2654435761u % 1000u);
        try
        {
            await Task.Delay(stagger, token).ConfigureAwait(false);
            while (!token.IsCancellationRequested && Eligible)
            {
                var config = _owner.CurrentConfig;
                var key = ConnectionKey(config);
                var configurationChanged = false;
                try
                {
                    await OpenAsync(config, token).ConfigureAwait(false);
                    failures = 0;
                    FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_ONLINE_{DeviceId}",
                        $"AGV[{DeviceId}] 独立MQTT连接成功。");
                    await PublishLoopAsync(key, token).ConfigureAwait(false);
                    configurationChanged = !key.Equals(ConnectionKey(_owner.CurrentConfig));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    failures = Math.Min(failures + 1, 6);
                    FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_ERROR_{DeviceId}",
                        $"AGV[{DeviceId}] 通讯异常：{ex.Message}", 5000);
                }
                finally
                {
                    await CloseAsync().ConfigureAwait(false);
                }

                if (!Eligible || token.IsCancellationRequested) break;
                if (configurationChanged || !key.Equals(ConnectionKey(_owner.CurrentConfig))) continue;
                // 关闭自动重连时，保持工作单元但不再次发起连接；开启后或连接配置变化可恢复。
                while (Eligible && !_owner.CurrentConfig.AutoReconnect &&
                       key.Equals(ConnectionKey(_owner.CurrentConfig)))
                    await Task.Delay(500, token).ConfigureAwait(false);
                if (!Eligible || token.IsCancellationRequested) break;
                if (!key.Equals(ConnectionKey(_owner.CurrentConfig))) continue;
                var backoff = Math.Min(15000, 1000 * (1 << Math.Min(failures, 4))) + stagger;
                await Task.Delay(backoff, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_EXIT_{DeviceId}", $"AGV[{DeviceId}] 通讯循环退出：{ex}");
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    private async Task OpenAsync(MqttConfigModel config, CancellationToken token)
    {
        var orderTopic = ResolveSubscription(config.OrderSubscribeTopic);
        var actionsTopic = ResolveSubscription(config.InstantActionsSubscribeTopic);
        var client = new MqttFactory().CreateMqttClient();
        _client = client;
        client.ApplicationMessageReceivedAsync += args =>
        {
            try
            {
                if (!Eligible || token.IsCancellationRequested || !ReferenceEquals(_client, client))
                    return Task.CompletedTask;
                var topic = args.ApplicationMessage.Topic;
                if (!string.Equals(topic, orderTopic, StringComparison.Ordinal) &&
                    !string.Equals(topic, actionsTopic, StringComparison.Ordinal)) return Task.CompletedTask;
                var received = Stopwatch.GetTimestamp();
                var segment = args.ApplicationMessage.PayloadSegment;
                var payload = segment.Count == 0
                    ? string.Empty
                    : Encoding.UTF8.GetString(segment.Array!, segment.Offset, segment.Count);
                _owner.Receive(this, topic, payload, received);
            }
            catch (Exception ex)
            {
                FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_RECV_{DeviceId}",
                    $"AGV[{DeviceId}] 接收异常：{ex.Message}");
            }

            return Task.CompletedTask;
        };
        client.DisconnectedAsync += _ =>
        {
            if (ReferenceEquals(_client, client))
            {
                _ready = false;
                lock (_signalGate)
                {
                    if (!_disposed) WakeLocked();
                }
            }

            return Task.CompletedTask;
        };
        var clientId = (string.IsNullOrWhiteSpace(config.ClientId) ? "Vda5050AgvSimulator" : config.ClientId) +
                       "_AGV_" + SerialNumber;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(5000);
        await client.ConnectAsync(MqttService.BuildOptions(config, clientId), timeout.Token).ConfigureAwait(false);
        if (!client.IsConnected) throw new InvalidOperationException("Broker拒绝单车连接。");
        var subscriptions = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic(orderTopic).WithQualityOfServiceLevel(MqttService.ToMqttQos(config.Qos)))
            .WithTopicFilter(f =>
                f.WithTopic(actionsTopic).WithQualityOfServiceLevel(MqttService.ToMqttQos(config.Qos)))
            .Build();
        var result = await client.SubscribeAsync(subscriptions, timeout.Token).ConfigureAwait(false);
        if (result.Items.Any(item => (int)item.ResultCode >= 128))
            throw new InvalidOperationException("Broker拒绝单车Topic订阅。");
        ResetSamples();
        _ready = client.IsConnected;
        if (!_ready) throw new InvalidOperationException("单车订阅期间连接已断开。");
    }

    private async Task PublishLoopAsync((string, int, string, string, string, int, int, string, string) key,
        CancellationToken token)
    {
        var clock = _clock;
        long nextConnection = clock.ElapsedMilliseconds, lastSequence = 0, lastCriticalCapture = 0;
        var automaticFactsheet = true;
        var factsheetCache = new VdaPayloadBuilder.FactSheetCache();
        VdaPayloadBuilder.VisualizationSnapshot? lastVisualization = null;
        // Topic 缓存只在通讯循环访问，配置变化时重新解析。
        MqttConfigModel? topicConfig = null;
        string stateTopic = "", connectionTopic = "", factsheetTopic = "", visTopic = "";
        while (Eligible && IsConnected && !token.IsCancellationRequested)
        {
            var config = _owner.CurrentConfig;
            if (!key.Equals(ConnectionKey(config))) break;
            if (!ReferenceEquals(topicConfig, config))
            {
                topicConfig = config;
                stateTopic = MqttTopicHelper.ResolveTopic(config.StatePublishTopic, SerialNumber);
                connectionTopic = MqttTopicHelper.ResolveTopic(config.ConnectionPublishTopic, SerialNumber);
                factsheetTopic = MqttTopicHelper.ResolveTopic(config.FactSheetPublishTopic, SerialNumber);
                visTopic = MqttTopicHelper.ResolveTopic(config.VisualizationPublishTopic, SerialNumber);
            }

            var connectionInterval = Math.Max(50, config.ConnectionPublishIntervalMs);
            nextConnection = Math.Min(nextConnection, clock.ElapsedMilliseconds + connectionInterval);
            var frame = TakeState(lastSequence);
            if (frame != null)
            {
                var started = Stopwatch.GetTimestamp();
                var payload =
                    VdaPayloadBuilder.SerializeStateSnapshot(frame.Snapshot, Interlocked.Increment(ref _stateHeader));
                Interlocked.Add(ref _jsonTicks, Stopwatch.GetTimestamp() - started);
                Interlocked.Increment(ref _jsonCount);
                var sendStarted = Stopwatch.GetTimestamp();
                var waiting = sendStarted - frame.Snapshot.CapturedAt;
                await SendAsync(stateTopic, payload, config.Qos, config.RetainState, token).ConfigureAwait(false);
                // 只计入成功返回的 State PublishAsync，不计采样、排队或失败发送。
                frame.Snapshot.MarkInstantActionsPublished();
                RecordRouteStatePublished(frame, sendStarted, Stopwatch.GetTimestamp());
                lastSequence = frame.Sequence;
                Interlocked.Increment(ref _stateCount);
                if (frame.Critical)
                {
                    lastCriticalCapture = frame.Snapshot.CapturedAt;
                    Interlocked.Increment(ref _criticalCount);
                    Interlocked.Add(ref _criticalWaitTicks, waiting);
                    ObserveMax(ref _criticalMaxTicks, waiting);
                    if (waiting * 1000.0 / Stopwatch.Frequency >= 50)
                        FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_CRITICAL_LAG_{DeviceId}",
                            $"AGV[{DeviceId}] 关键State采样到发送等待={waiting * 1000.0 / Stopwatch.Frequency:F1}ms");
                }
            }

            // 初始 State 必须由仿真线程生成；不因缺少快照而从通讯线程访问车锁。
            if (lastSequence == 0)
            {
                await _signal.WaitAsync(100, token).ConfigureAwait(false);
                continue;
            }

            if (clock.ElapsedMilliseconds >= nextConnection)
            {
                await SendAsync(connectionTopic, VdaPayloadBuilder.BuildConnectionPayload(config, Agv, 0,
                        Interlocked.Increment(ref _connectionHeader)), config.Qos, config.RetainConnection, token)
                    .ConfigureAwait(false);
                nextConnection = AdvanceDeadline(nextConnection, clock.ElapsedMilliseconds, connectionInterval);
            }

            if (Volatile.Read(ref _factsheetRequests) > 0 || (automaticFactsheet && config.PublishFactSheetOnOnline))
            {
                var requested = Volatile.Read(ref _factsheetRequests) > 0;
                await SendAsync(factsheetTopic, VdaPayloadBuilder.BuildFactSheetPayload(config, SerialNumber,
                        Interlocked.Increment(ref _factsheetHeader), factsheetCache), config.Qos,
                    config.RetainFactSheet,
                    token).ConfigureAwait(false);
                if (requested) Interlocked.Decrement(ref _factsheetRequests);
                automaticFactsheet = false;
            }

            var vis = LatestVisualization;
            if (vis != null && !ReferenceEquals(vis, lastVisualization) && vis.CapturedAt >= lastCriticalCapture &&
                !HasCriticalState)
            {
                var started = Stopwatch.GetTimestamp();
                var payload =
                    VdaPayloadBuilder.SerializeVisualizationSnapshot(vis,
                        Interlocked.Increment(ref _visualizationHeader));
                Interlocked.Add(ref _jsonTicks, Stopwatch.GetTimestamp() - started);
                Interlocked.Increment(ref _jsonCount);
                var sendStarted = Stopwatch.GetTimestamp();
                await SendAsync(visTopic, payload, config.Qos, config.RetainVisualization, token).ConfigureAwait(false);
                var sendElapsedMs = (Stopwatch.GetTimestamp() - sendStarted) * 1000.0 / Stopwatch.Frequency;
                var frameGapMs = lastVisualization == null
                    ? 0.0
                    : DeltaMs(lastVisualization.CapturedAt, vis.CapturedAt);
                lastVisualization = vis;
                Interlocked.Increment(ref _visCount);

                // 不根据单次发送耗时自动放大采样周期。仿真线程仍按配置周期采样，
                // 通讯拥堵时只保留最新 Visualization 快照，跳过过期中间坐标，避免反馈频率抖动。
                var targetVisIntervalMs = config.MovingVisualizationPublishIntervalMs > 0
                    ? Math.Min(Math.Max(50, config.VisualizationPublishIntervalMs),
                        Math.Max(20, config.MovingVisualizationPublishIntervalMs))
                    : Math.Max(50, config.VisualizationPublishIntervalMs);
                if (sendElapsedMs >= targetVisIntervalMs)
                {
                    FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_VIS_PRESSURE_{DeviceId}",
                        $"AGV[{DeviceId}] Visualization发送耗时={sendElapsedMs:F1}ms，目标采样周期={targetVisIntervalMs}ms，" +
                        $"已发送坐标帧间隔={frameGapMs:F1}ms；保持配置采样周期，不自动降频，拥堵时合并过期坐标。", 1000);
                }
            }

            if (HasCriticalState || Volatile.Read(ref _factsheetRequests) != 0) continue;
            var until = nextConnection - clock.ElapsedMilliseconds;
            await _signal.WaitAsync((int)Math.Max(1, Math.Min(100, until)), token).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(string topic, string payload, int qos, bool retain, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Eligible) throw new OperationCanceledException("单车已停止通讯。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(SendTimeoutMs);
        await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            var client = _client;
            if (!IsConnected || client == null) throw new InvalidOperationException("单车MQTT连接已断开。");
            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
                .WithQualityOfServiceLevel(MqttService.ToMqttQos(qos)).WithRetainFlag(retain).Build();
            var sendStarted = Stopwatch.GetTimestamp();
            var result = await client.PublishAsync(message, timeout.Token).ConfigureAwait(false);
            Interlocked.Add(ref _sendTicks, Stopwatch.GetTimestamp() - sendStarted);
            Interlocked.Increment(ref _sendCount);
            if ((int)result.ReasonCode >= 128) throw new InvalidOperationException("Broker拒绝发布：" + result.ReasonCode);
            _owner.RecordPublished();
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task PublishExternalAsync(string topic, string payload, int qos, bool retain, CancellationToken token)
    {
        // 保留历史公开 API；普通周期发布和动作回执不经过此入口。
        lock (_signalGate)
        {
            if (_disposed || _stopTask != null || _stop.IsCancellationRequested || !IsConnected) return;
        }

        try
        {
            await SendAsync(topic, payload, qos, retain, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_EXTERNAL_{DeviceId}", $"单车外部发布异常：{ex.Message}");
        }
    }

    private async Task CloseAsync()
    {
        _ready = false;
        ResetSamples();
        await _sendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var client = _client;
            _client = null;
            if (client == null) return;
            try
            {
                if (client.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(2000);
                    await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), timeout.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_CLOSE_{DeviceId}", $"单车断开异常：{ex.Message}");
            }
            finally
            {
                client.Dispose();
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task DisposeAsync()
    {
        RequestStop();
        var cancellation = _stopTask;
        if (cancellation != null)
        {
            try
            {
                await cancellation.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_CANCEL_{DeviceId}", "通讯取消异常：" + ex.Message);
            }
        }

        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited($"MQTT_AGV_DISPOSE_{DeviceId}", "通讯退出异常：" + ex.Message);
        }

        lock (_signalGate)
        {
            if (_disposed) return;
            _disposed = true;
            _signal.Dispose();
            _stop.Dispose();
        }
        // 公开 PublishExternalAsync 的调用方可能仍在等待发送门；不主动 Dispose 该门，避免晚到 Release 抛异常。
        // 它不暴露 WaitHandle，随工作单元由 GC 回收。
    }
}