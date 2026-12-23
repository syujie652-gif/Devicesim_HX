using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vda5050AgvSimulator.Helpers;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Models.Mqtt;
using Vda5050AgvSimulator.Models.Vda;

namespace Vda5050AgvSimulator.Services.Agv;

public class Vda5050Service
{
    private readonly MqttService _mqttService;

    private readonly AgvSimulationService _agvSimulationService;

    internal bool TrySetManualLift(AgvModel agv, bool raised, out string reason) =>
        _agvSimulationService.TrySetManualLift(agv, raised, out reason);

    internal bool TryStopManualOrder(AgvModel agv, out string reason) =>
        _agvSimulationService.TryStopManualOrder(agv, out reason);

    internal bool HasManualResumeWork(AgvModel agv) => _agvSimulationService.HasSimulationWork(agv);

    private readonly AgvStoreService _agvStoreService;

    private volatile PublishSession? _publishSession;
    private Task _publishSessionTask = Task.CompletedTask;
    private bool _publishRequested;
    private long _publishRequestRevision;
    private volatile bool _explicitlyStopped;
    private const int MaxHandoverCommands = 2000;

    private readonly Queue<(AgvModel Agv, string Topic, string Payload, bool IsOrder, long Received)>
        _handoverCommands = new();

    private int _uiNotifyPending;

    /// <summary>
    /// 发布循环生命周期锁，防止连接状态连续变化时重复启动多个循环。
    /// </summary>
    private readonly object _publishLifecycleLock = new();

    private const int MaxCatchUpSteps = 20;

    private sealed class AgvReferenceComparer : IEqualityComparer<AgvModel>
    {
        public static readonly AgvReferenceComparer Instance = new();
        public bool Equals(AgvModel? x, AgvModel? y) => ReferenceEquals(x, y);
        public int GetHashCode(AgvModel agv) => RuntimeHelpers.GetHashCode(agv);
    }

    // 管理仿真会话；单车线程按需生成快照，JSON构建和发送交由独立通讯工作单元。
    private sealed class PublishSession : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly object _cancelGate = new();
        private volatile Task? _cancelTask;
        private readonly Vda5050Service _owner;
        public IndividualSimulationWorkers Workers { get; }
        public CancellationToken Token { get; }
        public long RequestRevision { get; }

        public bool IsStopping => _cancelTask != null;

        // 交接队列完全转移后才开放正常快路径。
        public volatile bool DirectDispatchReady;

        public PublishSession(Vda5050Service owner, MqttConfigModel config, long revision)
        {
            _owner = owner;
            Token = _cancellation.Token;
            RequestRevision = revision;
            Workers = new IndividualSimulationWorkers(owner, this);
        }

        public Task CancelAsync()
        {
            lock (_cancelGate)
            {
                DirectDispatchReady = false;
                return _cancelTask ??= Task.Run(() => _cancellation.Cancel());
            }
        }

        public void EnqueueState(AgvModel agv)
        {
            if (!IsStopping) _owner._mqttService.RequestState(agv, critical: true);
        }

        public void Dispose() => _cancellation.Dispose();
    }

    private const int SimulationTickIntervalMs = 10;

    /// <summary>
    /// 初始化VDA5050协议服务。
    /// </summary>
    public Vda5050Service(
        MqttService mqttService,
        AgvSimulationService agvSimulationService)
    {
        _mqttService = mqttService;

        _agvSimulationService = agvSimulationService;

        _agvStoreService = AgvStoreService.Instance;

        _agvStoreService.EnsureLoadedFromConfig();
        _mqttService.CommandReceived += DispatchCommand;
    }

    /// <summary>
    /// 启动VDA5050周期发布循环。
    /// 配置统一从 ConfigStoreService 获取。
    /// 运行中读取最新配置，保存倍率和发布周期后无需重连。
    /// </summary>
    public void StartPublishLoop()
    {
        lock (_publishLifecycleLock)
        {
            _explicitlyStopped = false;
            _mqttService.SetPublishing(true);
            if (!_publishRequested || _publishSession is { IsStopping: true })
            {
                _publishRequested = true;
                _publishRequestRevision++;
            }

            if (_publishSession == null)
            {
                StartPublishSession();
            }
        }
    }

    // 在生命周期锁内调用。由旧会话退出后接手重连，确保仿真轮次不会重叠。
    private void StartPublishSession()
    {
        var session = new PublishSession(this, ConfigStoreService.Instance.MqttConfig, _publishRequestRevision);
        _publishSession = session;
        // 生命周期锁内先转交重连期间的指令，再允许新消息进入，保持同车 FIFO。
        while (_handoverCommands.Count != 0)
        {
            var command = _handoverCommands.Dequeue();
            try
            {
                if (!session.Workers.TryEnqueue(command.Agv, command.Topic, command.Payload, command.IsOrder,
                        command.Received))
                    FreezeDiagnosticService.WriteRateLimited($"VDA_HANDOVER_{command.Agv.DeviceID}",
                        "重连指令未入队：车辆删除或队列已满。");
            }
            catch (Exception ex)
            {
                FreezeDiagnosticService.WriteRateLimited("VDA_HANDOVER_ERROR", "重连指令分发异常：" + ex);
            }
        }

        session.DirectDispatchReady = true;
        _publishSessionTask = Task.Run(() => RunPublishSessionAsync(session));
    }

    private async Task RunPublishSessionAsync(PublishSession session)
    {
        var token = session.Token;

        try
        {
            // 独立运动线程不依赖 MQTT 消费者或线程池的异步延时续体。
            await Task.Factory.StartNew(() => PublishLoop(session, token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.Write("VDA发布循环外层异常：" + ex);
        }
        finally
        {
            try
            {
                await session.CancelAsync().ConfigureAwait(false);
                session.Workers.Dispose();
            }
            catch (Exception ex)
            {
                FreezeDiagnosticService.Write("VDA发布取消异常：" + ex);
            }

            lock (_publishLifecycleLock)
            {
                _publishSession = null;
                session.Dispose();
                if (_publishRequested &&
                    (_publishRequestRevision != session.RequestRevision || _handoverCommands.Count != 0))
                    StartPublishSession();
                else
                {
                    _handoverCommands.Clear();
                    _mqttService.SetPublishing(false);
                }
            }
        }
    }

    /// <summary>
    /// 停止仿真与发布，取消当前 MQTT 发送。
    /// </summary>
    public void StopPublishLoop()
    {
        lock (_publishLifecycleLock)
        {
            _publishRequested = false;
            _explicitlyStopped = true;
            _mqttService.SetPublishing(false);
            _handoverCommands.Clear();
            if (_publishSession is { } session)
            {
                _ = session.CancelAsync();
            }
        }
    }

    /// <summary>停止并等待所有独立运动线程完成退出，不阻塞调用方的 UI 线程。</summary>
    public Task StopPublishLoopAsync()
    {
        lock (_publishLifecycleLock)
        {
            StopPublishLoop();
            return _publishSessionTask;
        }
    }

    // 一车一线程、一车一 FIFO；公共调度仅维护生命周期和发布时钟。
    private sealed class IndividualSimulationWorkers : IDisposable
    {
        private readonly Vda5050Service _owner;
        private readonly PublishSession _session;
        private readonly object _gate = new();
        private readonly ConcurrentDictionary<AgvModel, AgvRuntimeWorker> _workers = new(AgvReferenceComparer.Instance);
        private readonly List<AgvRuntimeWorker> _retired = [];
        private readonly HashSet<AgvModel> _membership = [with(AgvReferenceComparer.Instance)];
        private bool _closed;
        private int _uiDirty;

        public int Count
        {
            get
            {
                lock (_gate) return _workers.Count;
            }
        }

        public IndividualSimulationWorkers(Vda5050Service owner, PublishSession session)
        {
            _owner = owner;
            _session = session;
        }

        private AgvRuntimeWorker? GetOrCreateLocked(AgvModel agv)
        {
            if (_closed || _session.IsStopping || _session.Token.IsCancellationRequested ||
                agv.IsRemovedFromStore || agv.OnlineStatus != 1)
                return null;
            if (_workers.TryGetValue(agv, out var existing))
            {
                if (existing.IsAlive) return existing;
                _workers.TryRemove(agv, out _);
                existing.Dispose();
            }

            // 同一模型的旧线程退出之前，绝不创建第二个执行者。
            if (_retired.Any(w => ReferenceEquals(w.Agv, agv))) return null;
            var worker = new AgvRuntimeWorker(this, agv);
            // 先启动，再发布到并发索引；创建仍由注册锁串行保护。
            try
            {
                worker.Start();
                _workers[agv] = worker;
            }
            catch
            {
                _workers.TryRemove(agv, out _);
                worker.Dispose();
                throw;
            }

            return worker;
        }

        // 正常接收仅查并发索引并获取本车 FIFO 锁。返回 true 表示已找到执行者，
        // accepted=false 表示该执行者拒绝；不能因队列满而重复入队或创建第二个线程。
        public bool TryEnqueueExisting(AgvModel agv, string topic, string payload, bool isOrder,
            long received, out bool accepted)
        {
            accepted = false;
            if (!_workers.TryGetValue(agv, out var worker) || !worker.IsAlive) return false;
            accepted = worker.TryEnqueue(topic, payload, isOrder, received, requireDirectReady: true);
            return true;
        }

        public bool TryEnqueue(AgvModel agv, string topic, string payload, bool isOrder, long received)
        {
            lock (_gate)
            {
                return GetOrCreateLocked(agv)?.TryEnqueue(topic, payload, isOrder, received) == true;
            }
        }

        public void RefreshMembership(List<AgvModel> vehicles)
        {
            lock (_gate)
            {
                if (_closed) return;
                // 在同一注册锁下取得快照，避免刚收到订单创建的线程被旧快照误删除。
                _owner._agvStoreService.CopySnapshotTo(vehicles);
                _membership.Clear();
                // 只为在线车辆创建专用仿真线程；离线车辆不接收 MQTT 指令，也不需要空转线程。
                foreach (var agv in vehicles)
                    if (agv != null && !agv.IsRemovedFromStore && agv.OnlineStatus == 1)
                        _membership.Add(agv);
                foreach (var agv in _workers.Keys.ToArray())
                {
                    if (_membership.Contains(agv) && _workers[agv].IsAlive) continue;
                    var worker = _workers[agv];
                    worker.RequestStop();
                    _workers.TryRemove(agv, out _);
                    _retired.Add(worker);
                }

                for (var index = _retired.Count - 1; index >= 0; index--)
                {
                    if (_retired[index].IsAlive) continue;
                    _retired[index].Dispose();
                    _retired.RemoveAt(index);
                }

                foreach (var agv in _membership) GetOrCreateLocked(agv);
            }
        }

        private static readonly int[] TimingBoundsMs = [1, 2, 5, 10, 15, 20, 30, 50, 100, 200, 500, 1000];

        private static void ObserveTiming(long[] buckets, double milliseconds)
        {
            var i = 0;
            while (i < TimingBoundsMs.Length && milliseconds > TimingBoundsMs[i]) i++;
            Interlocked.Increment(ref buckets[i]);
        }

        private static int? ApproximateP95Bound(long[] buckets)
        {
            long total = 0;
            foreach (var count in buckets) total += count;
            if (total == 0) return null;
            var target = (long)Math.Ceiling(total * 0.95);
            long sum = 0;
            for (var i = 0; i < buckets.Length; i++)
            {
                sum += buckets[i];
                if (sum >= target) return i < TimingBoundsMs.Length ? TimingBoundsMs[i] : 1001;
            }

            return null;
        }

        private static string ApproximateP95(long[] buckets)
        {
            var bound = ApproximateP95Bound(buckets);
            return !bound.HasValue ? "无样本" : bound.Value > 1000 ? ">1000ms" : $"≤{bound.Value}ms";
        }

        public void LogTimingMetrics()
        {
            AgvRuntimeWorker[] workers;
            lock (_gate) workers = [.. _workers.Values];
            var interval = new long[TimingBoundsMs.Length + 1];
            var step = new long[interval.Length];
            var command = new long[interval.Length];
            var oneInterval = new long[interval.Length];
            var oneStep = new long[interval.Length];
            var oneCommand = new long[interval.Length];
            long parsedOrders = 0, duplicateHits = 0;
            var rows = new List<AgvPerformanceMetrics.SimulationRow>(workers.Length);
            foreach (var worker in workers)
            {
                Array.Clear(oneInterval, 0, oneInterval.Length);
                Array.Clear(oneStep, 0, oneStep.Length);
                Array.Clear(oneCommand, 0, oneCommand.Length);
                // 每份原始统计只清空一次，同时用于全局与单车统计。
                worker.DrainTimings(oneInterval, oneStep, oneCommand);
                var orderCounts = worker.DrainOrderCounts();
                parsedOrders += orderCounts.Parsed;
                duplicateHits += orderCounts.Hits;
                for (var i = 0; i < interval.Length; i++)
                {
                    interval[i] += oneInterval[i];
                    step[i] += oneStep[i];
                    command[i] += oneCommand[i];
                }

                rows.Add(new AgvPerformanceMetrics.SimulationRow(worker.Agv, worker.PendingCommands,
                    oneInterval.Sum(), oneCommand.Sum(), ApproximateP95Bound(oneInterval),
                    ApproximateP95Bound(oneStep), ApproximateP95Bound(oneCommand)));
            }

            var motionCount = interval.Sum();
            var commandCount = command.Sum();
            var message = $"AGV仿真性能(约5s窗口)：运动采样={motionCount}，指令采样={commandCount}，" +
                          $"实际仿真间隔P95={ApproximateP95(interval)}，推进耗时P95={ApproximateP95(step)}，指令接收到处理P95={ApproximateP95(command)}（分桶近似）";
            message += $"，Order完整解析={parsedOrders}，完全相同重发快路径={duplicateHits}";
            AgvPerformanceMetrics.PublishSimulation(message, workers.Length, motionCount, commandCount,
                ApproximateP95Bound(interval), ApproximateP95Bound(step), ApproximateP95Bound(command), [.. rows]);
            FreezeDiagnosticService.Write(message);
        }

        public bool TakeUiDirty() => Interlocked.Exchange(ref _uiDirty, 0) != 0;
        private void MarkUiDirty() => Interlocked.Exchange(ref _uiDirty, 1);

        public void Dispose()
        {
            AgvRuntimeWorker[] workers;
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                workers = [.. _workers.Values, .. _retired];
                foreach (var worker in workers) worker.RequestStop();
                _workers.Clear();
                _retired.Clear();
                _membership.Clear();
            }

            // 不持有注册锁或车锁等待线程退出。
            foreach (var worker in workers) worker.Dispose();
        }

        private sealed class AgvRuntimeWorker : IDisposable
        {
            private const int IdleProbeMs = 100;
            private const int MaxCommandsPerTurn = 16;
            private const int MaxPendingCommands = 2048;
            private readonly IndividualSimulationWorkers _manager;
            private readonly object _commandGate = new();
            private readonly Queue<(string Topic, string Payload, bool IsOrder, long Received)> _commands = new();
            private readonly AutoResetEvent _wake = new(false);
            private readonly Thread _thread;
            private readonly long[] _intervalTiming = new long[TimingBoundsMs.Length + 1];
            private readonly long[] _stepTiming = new long[TimingBoundsMs.Length + 1];

            private readonly long[] _commandTiming = new long[TimingBoundsMs.Length + 1];

            // 缓存归属当前仿真线程；车辆/会话退出时随工作单元释放。
            private readonly AcceptedOrderCache _acceptedOrder = new();
            public (long Parsed, long Hits) DrainOrderCounts() => _acceptedOrder.DrainCounts();

            public void DrainTimings(long[] interval, long[] step, long[] command)
            {
                for (var i = 0; i < interval.Length; i++)
                {
                    interval[i] += Interlocked.Exchange(ref _intervalTiming[i], 0);
                    step[i] += Interlocked.Exchange(ref _stepTiming[i], 0);
                    command[i] += Interlocked.Exchange(ref _commandTiming[i], 0);
                }
            }

            private int _stopRequested;
            private volatile bool _started;
            public AgvModel Agv { get; }
            public bool IsAlive => _started && _thread.IsAlive;

            public AgvRuntimeWorker(IndividualSimulationWorkers manager, AgvModel agv)
            {
                _manager = manager;
                Agv = agv;
                _thread = new Thread(RunGuarded)
                {
                    IsBackground = true,
                    Name = $"VDA-AGV-{agv.DeviceID}",
                    Priority = ThreadPriority.Normal
                };
            }

            public void Start()
            {
                _thread.Start();
                _started = true;
            }

            private bool Stopping => Volatile.Read(ref _stopRequested) != 0 ||
                                     _manager._session.Token.IsCancellationRequested || Agv.IsRemovedFromStore;

            public bool TryEnqueue(string topic, string payload, bool isOrder, long received,
                bool requireDirectReady = false)
            {
                lock (_commandGate)
                {
                    if (Stopping || _manager._session.IsStopping || !_manager._owner._mqttService.IsPublishing ||
                        (requireDirectReady && !_manager._session.DirectDispatchReady)) return false;
                    if (_commands.Count >= MaxPendingCommands) return false;
                    _commands.Enqueue((topic, payload, isOrder, received));
                    _wake.Set();
                    return true;
                }
            }

            public void RequestStop()
            {
                lock (_commandGate)
                {
                    if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
                    _commands.Clear();
                    _wake.Set();
                }
            }

            public int PendingCommands
            {
                get
                {
                    lock (_commandGate) return _commands.Count;
                }
            }

            private bool HasCommands()
            {
                lock (_commandGate) return _commands.Count != 0;
            }

            private bool TryTake(out (string Topic, string Payload, bool IsOrder, long Received) command)
            {
                lock (_commandGate)
                {
                    if (Stopping || _commands.Count == 0)
                    {
                        command = default;
                        return false;
                    }

                    command = _commands.Dequeue();
                    return true;
                }
            }

            private bool HasActiveMotion()
            {
                lock (Agv.SimulationStateLock)
                    return _manager._owner._mqttService.IsConnected && IsAgvOnline(Agv) && !Agv.VdaPaused &&
                           _manager._owner._agvSimulationService.HasSimulationWork(Agv);
            }

            private void RunGuarded()
            {
                try
                {
                    Run();
                }
                catch (Exception ex)
                {
                    FreezeDiagnosticService.WriteRateLimited($"VDA_AGV_THREAD_EXIT_{Agv.DeviceID}", "单车线程退出异常：" + ex);
                }
                finally
                {
                    RequestStop();
                } // 退出后禁止快路径再向旧执行者入队。
            }

            private void Run()
            {
                var owner = _manager._owner;
                var session = _manager._session;
                var token = session.Token;
                var clock = Stopwatch.StartNew();
                using var waiter = new SimulationTickWaiter();
                var idleWait = new WaitHandle[] { token.WaitHandle, _wake };
                var active = false;
                var lastStep = clock.ElapsedTicks;
                var nextStepMs = clock.ElapsedMilliseconds;
                try
                {
                    while (!Stopping)
                    {
                        try
                        {
                            var wasActive = active;
                            active = HasActiveMotion();
                            var now = clock.ElapsedTicks;
                            if (active && !wasActive)
                            {
                                // 空闲/暂停后重新起步，不补偿空闲期间的时间。
                                lastStep = now;
                                nextStepMs = clock.ElapsedMilliseconds + SimulationTickIntervalMs;
                            }
                            else if (active && clock.ElapsedMilliseconds >= nextStepMs)
                            {
                                var elapsed = (now - lastStep) / (double)Stopwatch.Frequency;
                                ObserveTiming(_intervalTiming, elapsed * 1000.0);
                                var delta = Math.Min(elapsed, AgvSimulationService.MaxDeltaSeconds * MaxCatchUpSteps);
                                lastStep = now;
                                var started = clock.ElapsedMilliseconds;
                                var stepStarted = Stopwatch.GetTimestamp();
                                if (delta > 0 && owner.StepAgvSafe(session, Agv, delta, out _)) _manager.MarkUiDirty();
                                ObserveTiming(_stepTiming,
                                    (Stopwatch.GetTimestamp() - stepStarted) * 1000.0 / Stopwatch.Frequency);
                                var finished = clock.ElapsedMilliseconds;
                                // 按原节拍跳过已错过的截止时间；真实 delta 补偿仍由原运动算法处理。
                                nextStepMs = AgvCommunicationWorker.AdvanceDeadline(nextStepMs, finished,
                                    SimulationTickIntervalMs);
                                if (finished - started >= SimulationTickIntervalMs)
                                    FreezeDiagnosticService.WriteRateLimited($"VDA_AGV_SLOW_{Agv.DeviceID}",
                                        $"VDA单车仿真：AGV[{Agv.DeviceID}] 耗时={finished - started}ms，目标={SimulationTickIntervalMs}ms");
                            }
                            else if (!active && wasActive && IsAgvOnline(Agv) && Agv.VdaPaused)
                            {
                                // UI 直接暂停也要清理上一轮运动速度；不会推进位置。
                                if (owner.StepAgvSafe(session, Agv, 0.001, out _)) _manager.MarkUiDirty();
                            }

                            // 同车订单、即时动作和运动状态在此线程顺序执行。
                            // 每批最多16条或约2ms，防止大量重发挤占运动节拍。
                            var commandStart = Stopwatch.GetTimestamp();
                            for (var i = 0; i < MaxCommandsPerTurn && !Stopping && TryTake(out var command); i++)
                            {
                                var lagMs = (Stopwatch.GetTimestamp() - command.Received) * 1000.0 /
                                            Stopwatch.Frequency;
                                ObserveTiming(_commandTiming, lagMs);
                                if (lagMs >= 100)
                                    FreezeDiagnosticService.WriteRateLimited($"VDA_AGV_COMMAND_LAG_{Agv.DeviceID}",
                                        $"AGV[{Agv.DeviceID}] 指令接收到处理={lagMs:F0}ms");
                                if (command.IsOrder)
                                    owner.HandleOrder(command.Topic, command.Payload, session, Agv, command.Received,
                                        _acceptedOrder);
                                else
                                {
                                    // 即时动作可能取消、暂停或改变路线；保守失效，继续原有动作逻辑。
                                    _acceptedOrder.Clear();
                                    owner.HandleInstantActions(command.Topic, command.Payload, session, Agv);
                                }

                                if ((Stopwatch.GetTimestamp() - commandStart) * 1000.0 / Stopwatch.Frequency >= 2)
                                    break;
                            }

                            if (Stopping) break;
                            // 快照仅按通讯周期或关键事件采样，非每10ms复制完整State。
                            var sampleWait = owner._mqttService.SampleOnSimulationThread(Agv);
                            if (HasCommands()) continue;
                            // 命令可能刚创建路线，立即重新判断，不等待空闲探测周期。
                            var activeAfterCommands = HasActiveMotion();
                            if (activeAfterCommands != active) continue;
                            if (active) waiter.WaitUntil(clock, nextStepMs, token, _wake);
                            else WaitHandle.WaitAny(idleWait, Math.Min(IdleProbeMs, sampleWait));
                        }
                        catch (Exception ex)
                        {
                            FreezeDiagnosticService.WriteRateLimited($"VDA_AGV_WORKER_{Agv.DeviceID}",
                                "单车工作线程异常：" + ex);
                            if (!Stopping) WaitHandle.WaitAny(idleWait, IdleProbeMs);
                        }
                    }
                }
                finally
                {
                    _manager.MarkUiDirty();
                }
            }

            public void Dispose()
            {
                RequestStop();
                if (_started && !_thread.Join(3000))
                {
                    FreezeDiagnosticService.WriteRateLimited($"VDA_JOIN_SLOW_{Agv.DeviceID}",
                        $"AGV[{Agv.DeviceID}] 仿真线程退出超过3秒，继续等待安全退出。");
                    _thread.Join();
                }

                _wake.Dispose();
            }
        }
    }

    private void PublishLoop(PublishSession session, CancellationToken token)
    {
        AgvPerformanceMetrics.ResetSimulation();
        var agvs = new List<AgvModel>();
        var workers = session.Workers;
        var clock = Stopwatch.StartNew();
        var nextMembership = 0L;
        var nextUi = 0L;
        var nextMetrics = 5000L;
        var nextAutoSave = 30000L;
        Task? autoSave = null;
        var uiDirty = false;
        var previousCount = -1;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var now = clock.ElapsedMilliseconds;
                    FreezeDiagnosticService.Heartbeat("VDA_LOOP");
                    if (now >= nextMembership)
                    {
                        nextMembership = now + 100;
                        workers.RefreshMembership(agvs);
                        if (workers.Count != previousCount)
                        {
                            previousCount = workers.Count;
                            FreezeDiagnosticService.Write(
                                $"VDA在线车辆仿真线程：数量={previousCount}，目标周期={SimulationTickIntervalMs}ms");
                        }
                    }

                    if (now >= nextMetrics)
                    {
                        nextMetrics = now + 5000;
                        workers.LogTimingMetrics();
                    }

                    // 低频位置检查点；绝不等待磁盘或堆积周期保存请求。
                    if (now >= nextAutoSave)
                    {
                        nextAutoSave = now + 30000;
                        if (autoSave == null || autoSave.IsCompleted)
                        {
                            autoSave = _agvStoreService.SaveToConfigAsync();
                            _ = autoSave.ContinueWith(t =>
                                    FreezeDiagnosticService.WriteRateLimited("AGV_AUTOSAVE",
                                        "AGV自动保存失败：" + t.Exception),
                                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        }
                    }

                    uiDirty |= workers.TakeUiDirty();
                    if (uiDirty && now >= nextUi)
                    {
                        nextUi = now + Math.Max(20,
                            Math.Min(200, ConfigStoreService.Instance.MqttConfig.SimulationUiRefreshIntervalMs));
                        if (TryQueueUiNotification()) uiDirty = false;
                    }
                }
                catch (Exception ex)
                {
                    FreezeDiagnosticService.WriteRateLimited("VDA_TICK_ERROR", "VDA仿真生命周期异常：" + ex);
                }

                if (token.WaitHandle.WaitOne(10)) break;
            }
        }
        finally
        {
            workers.Dispose();
            AgvPerformanceMetrics.ResetSimulation();
        }
    }

    private bool TryQueueUiNotification()
    {
        if (_agvStoreService.IsUiRefreshSuspended) return true;
        if (Interlocked.CompareExchange(ref _uiNotifyPending, 1, 0) != 0)
            return false;

        void Notify()
        {
            try
            {
                _agvStoreService.NotifyAgvStateUpdated();
            }
            catch (Exception ex)
            {
                FreezeDiagnosticService.WriteRateLimited("VDA_UI_NOTIFY", "AGV界面通知异常：" + ex);
            }
            finally
            {
                Interlocked.Exchange(ref _uiNotifyPending, 0);
            }
        }

        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                {
                    Interlocked.Exchange(ref _uiNotifyPending, 0);
                    return false;
                }

                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Notify));
            }
            else
            {
                _ = Task.Run(Notify);
            }

            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _uiNotifyPending, 0);
            FreezeDiagnosticService.WriteRateLimited("VDA_UI_QUEUE", "AGV界面通知入队异常：" + ex);
            return false;
        }
    }

    // Windows 高精度可等待计时器，仅作用于本仿真线程；不修改全系统计时精度。
    // 不支持高精度计时器时自动回退至可取消的普通等待。
    private sealed class SimulationTickWaiter : IDisposable
    {
        private const uint CreateWaitableTimerHighResolution = 0x00000002;
        private const uint TimerAllAccess = 0x001F0003;
        private readonly EventWaitHandle? _timer;
        private WaitHandle[]? _waitHandles;
        private WaitHandle[]? _fallbackHandles;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, string? name,
            uint flags, uint desiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime,
            int period, IntPtr completionRoutine, IntPtr argument, bool resume);

        public SimulationTickWaiter()
        {
            try
            {
                var handle =
                    CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    return;
                }

                _timer = new EventWaitHandle(false, EventResetMode.AutoReset);
                var originalHandle = _timer.SafeWaitHandle;
                _timer.SafeWaitHandle = handle;
                originalHandle.Dispose();
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        public void WaitUntil(Stopwatch clock, long deadlineMs, CancellationToken token, WaitHandle? wake = null)
        {
            while (!token.IsCancellationRequested)
            {
                var remaining = deadlineMs - clock.Elapsed.TotalMilliseconds;
                if (remaining <= 0) return;
                if (_timer != null)
                {
                    // 负数为相对等待时间，单位100ns。每次重新按绝对节拍计算剩余量。
                    var dueTime = -Math.Max(1L, (long)Math.Ceiling(remaining * 10000.0));
                    if (SetWaitableTimer(_timer.SafeWaitHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                    {
                        _waitHandles ??= wake == null
                            ? [token.WaitHandle, _timer]
                            : [token.WaitHandle, _timer, wake];
                        if (WaitHandle.WaitAny(_waitHandles) != 1) return;
                        continue;
                    }
                }

                var timeout = Math.Max(1, (int)Math.Ceiling(remaining));
                if (wake == null)
                {
                    if (token.WaitHandle.WaitOne(timeout)) return;
                }
                else
                {
                    _fallbackHandles ??= [token.WaitHandle, wake];
                    if (WaitHandle.WaitAny(_fallbackHandles, timeout) != WaitHandle.WaitTimeout) return;
                }
            }
        }

        public void Dispose() => _timer?.Dispose();
    }

    private bool StepAgvSafe(PublishSession session, AgvModel agv, double deltaSeconds, out bool stepped)
    {
        stepped = false;
        try
        {
            var changed = false;
            bool progressChanged;
            // 沿用模型原有的 lock 语义；单车线程独占运动推进；仍保留车锁供 UI 和发布快照使用。
            lock (agv.SimulationStateLock)
            {
                stepped = true;
                var previousPosition = agv.PositionID;
                var previousSequence = agv.LastNodeSequenceId;
                var previousOrderId = agv.CurrentOrderId;
                var previousUpdateId = agv.CurrentOrderUpdateId;
                var previousRoute = agv.RouteRuntime;
                var previousTarget = previousRoute?.TargetNodeIndex;
                var previousStatus = agv.RunStatus;
                var previousRotating = previousRoute?.IsRotating;
                var previousActionRevision = agv.ActionStateRevision;
                var previousLift = agv.LiftStatus;

                for (var step = 0; step < MaxCatchUpSteps && deltaSeconds > 0.000001; step++)
                {
                    var slice = Math.Min(deltaSeconds, AgvSimulationService.MaxDeltaSeconds);
                    changed |= _agvSimulationService.StepOnlineAgv(agv, slice);
                    deltaSeconds -= slice;
                }

                progressChanged = previousPosition != agv.PositionID ||
                                  previousSequence != agv.LastNodeSequenceId ||
                                  !string.Equals(previousOrderId, agv.CurrentOrderId, StringComparison.Ordinal) ||
                                  previousUpdateId != agv.CurrentOrderUpdateId ||
                                  !ReferenceEquals(previousRoute, agv.RouteRuntime) ||
                                  previousTarget != agv.RouteRuntime?.TargetNodeIndex ||
                                  previousStatus != agv.RunStatus || previousRotating != agv.RouteRuntime?.IsRotating ||
                                  previousActionRevision != agv.ActionStateRevision || previousLift != agv.LiftStatus;
                if (progressChanged && !session.Token.IsCancellationRequested && _mqttService.IsConnected &&
                    IsAgvOnline(agv))
                {
                    // 同一车锁内捕获该次实际进度，网络及JSON序列化始终在锁外执行。
                    // 仅对确实执行完且未连续衔接的路线段建立延迟观测，不改变运行状态。
                    if (previousRoute is { IsCompleted: true } && agv.RouteRuntime == null)
                        _mqttService.RecordRouteEnd(agv, Stopwatch.GetTimestamp());
                    session.EnqueueState(agv);
                }
            }

            return changed;
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited(
                $"VDA_STEP_{agv.DeviceID}", $"AGV[{agv.DeviceID}] 仿真异常：{ex}");
            // 失败前可能已经改变车体状态，仍将这一轮的变化通知界面。
            return true;
        }
    }

    /// <summary>
    /// 处理MQTT收到的VDA5050消息。
    /// </summary>
    public void HandleMqttMessage(string topic, string payload)
    {
        var received = Stopwatch.GetTimestamp();
        if (string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(payload)) return;
        var isOrder = topic.EndsWith("/order", StringComparison.OrdinalIgnoreCase);
        if (!isOrder && !topic.EndsWith("/instantActions", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var serialNumber = MqttTopicHelper.GetSerialNumber(topic).Trim();
            // 兼容原订单解析器的 payload 车号回退；普通消息只解析 Topic。
            if (isOrder && string.IsNullOrWhiteSpace(serialNumber))
                serialNumber = ((string?)JObject.Parse(payload)["serialNumber"] ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(serialNumber)) return;
            var agv = FindAgv(serialNumber);
            if (agv == null || agv.IsRemovedFromStore) return;

            DispatchCommand(agv, topic, payload, isOrder, received);
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited("VDA_ROUTE_MESSAGE", "VDA指令分发异常：" + ex);
        }
    }

    // MQTT 单车客户端已校验订阅和车号，正常运行不再通过 WPF 或生命周期锁分发。
    private void DispatchCommand(AgvModel agv, string topic, string payload, bool isOrder, long received)
    {
        if (agv.IsRemovedFromStore || string.IsNullOrWhiteSpace(payload) || _explicitlyStopped) return;
        try
        {
            var session = _publishSession;
            if (_mqttService.IsPublishing && session is { DirectDispatchReady: true, IsStopping: false } &&
                session.Workers.TryEnqueueExisting(agv, topic, payload, isOrder, received, out var accepted))
            {
                if (accepted) return;
                // 队列满不重试；只有会话确实正在切换时才走交接路径。
                if (ReferenceEquals(session, _publishSession) && session.DirectDispatchReady && !session.IsStopping)
                {
                    LogRejectedCommand(agv, topic);
                    return;
                }
            }

            lock (_publishLifecycleLock)
            {
                if (!_mqttService.IsConnected || _explicitlyStopped || agv.IsRemovedFromStore) return;
                session = _publishSession;
                if (session == null)
                {
                    StartPublishLoop();
                    session = _publishSession;
                }

                if (session != null && session.IsStopping && _publishRequested)
                {
                    if (_handoverCommands.Count < MaxHandoverCommands)
                    {
                        _handoverCommands.Enqueue((agv, topic, payload, isOrder, received));
                        return;
                    }

                    FreezeDiagnosticService.WriteRateLimited("VDA_HANDOVER_FULL", "重连指令队列已满，新消息未入队。");
                    return;
                }

                if (session == null || !session.Workers.TryEnqueue(agv, topic, payload, isOrder, received))
                    LogRejectedCommand(agv, topic);
            }
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.WriteRateLimited("VDA_ROUTE_MESSAGE", "VDA指令分发异常：" + ex);
        }
    }

    private static void LogRejectedCommand(AgvModel agv, string topic) =>
        FreezeDiagnosticService.WriteRateLimited($"VDA_AGV_COMMAND_REJECT_{agv.DeviceID}",
            $"AGV[{agv.DeviceID}] 指令未入队：会话正在退出、车辆已删除或单车队列已满，topic={topic}");

    // 仅用于识别需要保留有序快照的真实进度。
    private static (string Order, int Update, int Node, int Sequence, AgvRouteRuntimeModel? Route,
        int? Target, bool? Rotating, int Run, long Actions, int Lift, bool Paused, int Charge, int Errors)
        GetCommandProgress(AgvModel agv)
    {
        lock (agv.SimulationStateLock)
            return (agv.CurrentOrderId, agv.CurrentOrderUpdateId, agv.PositionID, agv.LastNodeSequenceId,
                agv.RouteRuntime, agv.RouteRuntime?.TargetNodeIndex, agv.RouteRuntime?.IsRotating,
                agv.RunStatus, agv.ActionStateRevision, agv.LiftStatus, agv.VdaPaused, agv.ChargeStatus,
                agv.VdaErrors.Count);
    }

    // 仅缓存已成功应用、完整坐标、无动作的普通路线报文。
    // 不保存可变的解析模型（路线合并会修改它），不跳过失败订单、头部订单、单节点动作或待执行缓存段。
    private sealed class AcceptedOrderCache
    {
        private const int MaxPayloadChars = 128 * 1024;
        private string? _topic, _payload, _order;
        private int _deviceId, _update;
        private WeakReference<AgvRouteRuntimeModel>? _runtime;
        private long _parsed, _hits;

        public void Clear()
        {
            _topic = _payload = _order = null;
            _runtime = null;
        }

        public void CountParsed() => Interlocked.Increment(ref _parsed);

        public (long Parsed, long Hits) DrainCounts() =>
            (Interlocked.Exchange(ref _parsed, 0), Interlocked.Exchange(ref _hits, 0));

        public bool TryAcknowledge(string topic, string payload, AgvModel agv)
        {
            if (_runtime == null || !_runtime.TryGetTarget(out var runtime) ||
                !string.Equals(_topic, topic, StringComparison.Ordinal) ||
                !string.Equals(_payload, payload, StringComparison.Ordinal)) return false;
            lock (agv.SimulationStateLock)
            {
                // 与 ApplySameOrderUpdate 同版本的无副作用分支对应。
                // 有错误时仍走原路径，以保留 noOrderToCancel 清理等行为。
                if (agv.IsRemovedFromStore || agv.OnlineStatus != 1 || agv.DeviceID != _deviceId ||
                    !ReferenceEquals(agv.RouteRuntime, runtime) || runtime.IsCompleted ||
                    runtime.OrderUpdateId != _update || agv.CurrentOrderUpdateId != _update ||
                    !string.Equals(runtime.OrderId, _order, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(agv.CurrentOrderId, _order, StringComparison.OrdinalIgnoreCase) ||
                    agv.VdaErrors.Count != 0) return false;
            }

            Interlocked.Increment(ref _hits);
            return true;
        }

        public void Remember(string topic, string payload, VdaOrderModel order, AgvModel agv)
        {
            if (payload.Length > MaxPayloadChars || order.nodes.Count < 2 ||
                order.nodes.Any(n => !AgvSimulationService.HasOrderXY(n) || n.actions is { Count: > 0 }) ||
                order.edges.Any(e => e.actions is { Count: > 0 })) return;
            lock (agv.SimulationStateLock)
            {
                var runtime = agv.RouteRuntime;
                if (runtime == null || runtime.IsCompleted || runtime.OrderUpdateId != order.orderUpdateId ||
                    agv.CurrentOrderUpdateId != order.orderUpdateId ||
                    !string.Equals(runtime.OrderId, order.orderId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(agv.CurrentOrderId, order.orderId, StringComparison.OrdinalIgnoreCase)) return;
                _topic = topic;
                _payload = payload;
                _order = order.orderId;
                _deviceId = agv.DeviceID;
                _update = order.orderUpdateId;
                _runtime = new WeakReference<AgvRouteRuntimeModel>(runtime);
            }
        }
    }

    /// <summary>
    /// 处理RCS下发的VDA5050订单。
    /// </summary>
    private void HandleOrder(string topic, string payload, PublishSession session, AgvModel expectedAgv, long received,
        AcceptedOrderCache cache)
    {
        try
        {
            if (session.IsStopping || expectedAgv.IsRemovedFromStore || string.IsNullOrWhiteSpace(payload))
            {
                return;
            }

            if (cache.TryAcknowledge(topic, payload, expectedAgv))
            {
                // 重发仍请求最新普通 State；不重复执行、不生成旧状态、不取消暂停。
                QueueImmediateState(session, expectedAgv);
                return;
            }

            cache.Clear();
            cache.CountParsed();
            var rawOrder = JObject.Parse(payload);
            var order = rawOrder.ToObject<VdaOrderModel>();

            if (order == null)
            {
                return;
            }

            var topicSerialNumber = MqttTopicHelper.GetSerialNumber(topic).Trim();

            var payloadSerialNumber = order.serialNumber?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(topicSerialNumber) &&
                string.IsNullOrWhiteSpace(payloadSerialNumber))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(topicSerialNumber) &&
                !string.IsNullOrWhiteSpace(payloadSerialNumber) &&
                !string.Equals(topicSerialNumber, payloadSerialNumber, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var serialNumber = !string.IsNullOrWhiteSpace(topicSerialNumber)
                ? topicSerialNumber
                : payloadSerialNumber;

            // 入队时已绑定具体模型，此处仅验证报文车号，不再重复查询公共车辆索引。
            var agv = expectedAgv;
            if (!int.TryParse(serialNumber, out var deviceId) || deviceId != agv.DeviceID || agv.IsRemovedFromStore)
            {
                return;
            }

            AgvSimulationService.CaptureRawOrderMotion(order, rawOrder);

            order.nodes = NormalizeReleasedOrderNodes(order.nodes);

            order.edges = NormalizeReleasedOrderEdges(order.edges);

            if (session.IsStopping || agv.IsRemovedFromStore) return;
            var before = GetCommandProgress(agv);
            bool applied;

            if (order.nodes.Count == 0)
            {
                applied = _agvSimulationService.ApplyOrderHeader(
                    agv,
                    order.orderId,
                    order.orderUpdateId);
            }
            else
            {
                applied = _agvSimulationService.ApplyOrderRoute(
                    agv,
                    order.orderId,
                    order.orderUpdateId,
                    order.nodes,
                    order.edges);
            }

            if (applied) cache.Remember(topic, payload, order, agv);

            if (!applied)
            {
                FreezeDiagnosticService.Write(
                    $"订单未应用：AGV[{agv.DeviceID}] orderId={order.orderId} updateId={order.orderUpdateId}");
            }

            if (session != null)
            {
                var after = GetCommandProgress(agv);
                if (applied && before.Route == null && after.Route != null)
                    _mqttService.RecordRouteResume(agv, before.Order, before.Update, before.Node, before.Sequence,
                        after.Order, after.Update, received, Stopwatch.GetTimestamp());
                QueueImmediateState(session, agv, critical: !before.Equals(after));
            }
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.Write("处理订单异常：" + ex);
        }
    }

    /// <summary>
    /// 处理RCS下发的VDA5050即时动作。
    /// </summary>
    private void HandleInstantActions(string topic, string payload, PublishSession session, AgvModel expectedAgv)
    {
        try
        {
            if (session.IsStopping || expectedAgv.IsRemovedFromStore) return;
            var serialNumber = MqttTopicHelper.GetSerialNumber(topic);

            // 入队时已绑定具体模型，此处仅验证报文车号，不再重复查询公共车辆索引。
            var agv = expectedAgv;
            if (!int.TryParse(serialNumber, out var deviceId) || deviceId != agv.DeviceID || agv.IsRemovedFromStore)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(payload))
            {
                return;
            }

            var json = JObject.Parse(payload);

            var actionsToken = json["actions"] ?? json["instantActions"];

            var actions = ParseActions(actionsToken);

            if (session.IsStopping || agv.IsRemovedFromStore) return;
            var before = GetCommandProgress(agv);
            _agvSimulationService.ApplyInstantActions(agv, actions);

            if (session != null)
            {
                var factsheetRequested = actions.Any(action =>
                    action != null && string.Equals(action.actionType, "factsheetRequest",
                        StringComparison.OrdinalIgnoreCase));
                QueueImmediateState(session, agv, factsheetRequested, !before.Equals(GetCommandProgress(agv)));
            }
        }
        catch (Exception ex)
        {
            FreezeDiagnosticService.Write("处理即时动作异常：" + ex);
        }
    }

    /// <summary>
    /// 安全地立即投递一次AGV State。
    /// 不直接 await MQTT，避免 MQTT 慢时阻塞订单处理链路。
    /// </summary>
    private void QueueImmediateState(PublishSession session, AgvModel agv, bool factsheetRequested = false,
        bool critical = false)
    {
        if (session.Token.IsCancellationRequested || !_mqttService.IsConnected || !IsAgvOnline(agv))
        {
            return;
        }

        // 真正进度变化保留当时的快照，重复回执仅触发最新普通State。
        _mqttService.RequestState(agv, factsheetRequested, critical);
    }

    /// <summary>
    /// 过滤并修正已释放的VDA5050订单节点。
    /// </summary>
    private static List<VdaOrderNodeModel> NormalizeReleasedOrderNodes(List<VdaOrderNodeModel>? nodes)
    {
        if (nodes == null || nodes.Count == 0)
        {
            return [];
        }

        var result = new List<VdaOrderNodeModel>(nodes.Count);

        foreach (var node in nodes)
        {
            if (node == null)
            {
                continue;
            }

            if (!node.released)
            {
                continue;
            }

            node.nodePosition ??= new VdaOrderNodePositionModel();

            // 只有 Order 没有完整 XY 才使用本地地图，绝不覆盖真实订单坐标。
            if (!AgvSimulationService.HasOrderXY(node))
            {
                if (MapStoreService.TryGetPoint(node.nodeId, out var mapPoint, out _) && mapPoint != null)
                {
                    node.nodePosition.x = mapPoint.x;
                    node.nodePosition.y = mapPoint.y;
                }
                else
                {
                    throw new FormatException("Order 节点缺少坐标且地图无此点：" + node.nodeId);
                }
            }

            result.Add(node);
        }

        return result;
    }

    /// <summary>
    /// 过滤已释放的VDA5050订单边，交由路线服务统一排序。
    /// </summary>
    private static List<VdaOrderEdgeModel> NormalizeReleasedOrderEdges(List<VdaOrderEdgeModel>? edges)
    {
        if (edges == null || edges.Count == 0)
        {
            return [];
        }

        return edges
            .FindAll(x => x != null && x.released);
    }

    /// <summary>
    /// 解析VDA5050动作列表。
    /// </summary>
    private static List<AgvActionModel> ParseActions(JToken? actionsToken)
    {
        if (actionsToken == null)
        {
            return [];
        }

        try
        {
            var actions = actionsToken.ToObject<List<AgvActionModel>>();

            return actions ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// MQTT单连接按队列顺序发送。周期报文只在出队时抓取车况并生成JSON。
    /// </summary>
    /// <summary>
    /// 根据车辆编号查找AGV。
    /// </summary>
    private AgvModel? FindAgv(string serialNumber)
    {
        return _agvStoreService.FindAgv(serialNumber);
    }

    /// <summary>
    /// 判断AGV是否在线。
    /// </summary>
    private static bool IsAgvOnline(AgvModel agv)
    {
        return !agv.IsRemovedFromStore && agv.OnlineStatus == 1;
    }
}