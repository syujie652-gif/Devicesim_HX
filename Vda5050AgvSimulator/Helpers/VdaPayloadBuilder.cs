using System;
using System.Collections.Generic;
using System.Diagnostics;
using Newtonsoft.Json;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Models.Mqtt;
using Vda5050AgvSimulator.Models.Vda;
using Vda5050AgvSimulator.Services.Agv;

namespace Vda5050AgvSimulator.Helpers;

public static class VdaPayloadBuilder
{
    /// <summary>
    /// 构建 VDA5050 state 报文。
    /// </summary>
    public static string BuildStatePayload(MqttConfigModel config, AgvModel agv, int headerId)
    {
        return SerializeStateSnapshot(CaptureStateSnapshot(config, agv), headerId);
    }

    internal static StateSnapshot CaptureStateSnapshot(MqttConfigModel config, AgvModel agv,
        RouteSnapshotCache? cache = null, string? serialNumber = null)
    {
        lock (agv.SimulationStateLock)
        {
            return CaptureState(config, agv, cache, serialNumber);
        }
    }

    internal static string SerializeStateSnapshot(StateSnapshot snapshot, int headerId)
    {
        return JsonConvert.SerializeObject(snapshot.WithHeader(headerId), Formatting.None);
    }

    internal sealed class StateSnapshot
    {
        internal long CapturedAt { get; } = Stopwatch.GetTimestamp();
        [JsonIgnore] internal InstantActionHistory.Receipt[] InstantReceipts { get; set; } = [];

        internal void MarkInstantActionsPublished()
        {
            foreach (var receipt in InstantReceipts) receipt.MarkPublished();
        }

        // 已发布的快照及其子对象只读；headerId 只写入浅拷贝，避免修改共享快照。
        internal StateSnapshot WithHeader(int headerId)
        {
            var copy = (StateSnapshot)MemberwiseClone();
            copy.HeaderId = headerId;
            return copy;
        }

        public List<AgvActionStateModel?>? actionStates { get; set; }
        public object agvPosition { get; set; } = null!;
        public int avoidAreaId => 0;
        public object batteryState { get; set; } = null!;
        public int distanceSinceLastNode => 0;
        public bool driving { get; set; }
        public VdaEdgeStateModel[] edgeStates { get; set; } = [];
        public AgvVdaErrorModel?[] errors { get; set; } = [];
        [JsonProperty("headerId")] public int HeaderId { get; set; }
        public object[] information => [];
        public object[] interactionZones => [];
        public string lastNodeId { get; set; } = "";
        public int lastNodeSequenceId { get; set; }

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public object[]? loads { get; set; }

        public int liftStatus { get; set; }
        public string manufacturer { get; set; } = "";
        public bool newBaseRequest => false;
        public VdaNodeStateModel[] nodeStates { get; set; } = [];
        public string operatingMode { get; set; } = "";
        public string orderId { get; set; } = "";
        public int orderUpdateId { get; set; }
        public bool paused { get; set; }
        public object safetyState { get; set; } = null!;
        public string serialNumber { get; set; } = "";
        public string timestamp { get; set; } = "";
        public object turntableState { get; set; } = null!;
        public object velocity { get; set; } = null!;
        public string version { get; set; } = "";
        public string zoneSetId { get; set; } = "";
    }

    private static StateSnapshot CaptureState(MqttConfigModel config, AgvModel agv, RouteSnapshotCache? cache,
        string? serialNumber)
    {
        var bodyTheta = agv.BodyTheta;

        var turntableTheta = agv.TurntableTheta;

        var motion = AgvSimulationService.GetReportedMotion(agv);
        var driving = IsDriving(agv, motion);

        // VDA5050 2.0.0：已知空载发送空loads数组；已知载货发送载荷对象；
        // 无法判断载货状态时，整个loads字段不发送。
        var loads = cache != null ? cache.CaptureLoads(agv) : BuildLoads(agv);

        // 已知载荷时，liftStatus 和 loads 使用同一个载货状态。手动编辑和旧配置可能只设置 LoadStatus。
        var reportedLiftStatus = agv.LiftStatus;
        if (loads != null)
        {
            reportedLiftStatus = loads.Length > 0 ? 1 : 0;
        }

        // 路线执行中上报剩余已释放节点/边；路线完成后 RouteRuntime 为 null，自然上报空列表。
        // 即使订单已经完成，orderId 与最后到达的节点仍按 VDA5050 2.0.0 保留。
        var runtime = agv.RouteRuntime;

        var pendingNodeStates = Array.Empty<VdaNodeStateModel>();
        var pendingEdgeStates = Array.Empty<VdaEdgeStateModel>();
        if (cache != null && cache.TryGet(runtime, config.MapId, out pendingNodeStates, out pendingEdgeStates))
        {
            // 路线未变，复用已脱离运行模型的只读投影。
        }
        else
        {
            pendingNodeStates = [];
            pendingEdgeStates = [];
            if (runtime is { IsCompleted: false })
            {
                var nodeStart = Math.Min(runtime.Nodes.Count, Math.Max(0, runtime.TargetNodeIndex));
                var nodeCount = runtime.Nodes.Count - nodeStart;
                var firstPendingEdgeSequenceId = nodeCount > 0
                    ? runtime.Nodes[nodeStart].sequenceId - 1
                    : int.MaxValue;
                if (nodeCount > 0)
                {
                    pendingNodeStates = new VdaNodeStateModel[nodeCount];
                    for (var index = 0; index < nodeCount; index++)
                    {
                        var node = runtime.Nodes[nodeStart + index];
                        var position = node.nodePosition;
                        pendingNodeStates[index] = new VdaNodeStateModel
                        {
                            nodeId = node.nodeId,
                            sequenceId = node.sequenceId,
                            released = node.released,
                            nodePosition = new VdaNodePositionModel
                            {
                                x = position?.x ?? 0,
                                y = position?.y ?? 0,
                                theta = position?.theta ?? 0,
                                mapId = string.IsNullOrWhiteSpace(position?.mapId)
                                    ? config.MapId
                                    : position?.mapId,
                                allowedDeviationXY = position?.allowedDeviationXY ?? 0,
                                allowedDeviationTheta = position?.allowedDeviationTheta ?? 0
                            }
                        };
                    }
                }

                if (runtime.EdgesAreSorted)
                {
                    var edgeStart = runtime.GetFirstEdgeIndex(firstPendingEdgeSequenceId);
                    if (edgeStart < runtime.RouteEdges.Count)
                    {
                        pendingEdgeStates = new VdaEdgeStateModel[runtime.RouteEdges.Count - edgeStart];
                        for (var index = 0; index < pendingEdgeStates.Length; index++)
                        {
                            pendingEdgeStates[index] = CaptureEdgeState(runtime.RouteEdges[edgeStart + index]);
                        }
                    }
                }
                else if (runtime.RouteEdges.Count > 0)
                {
                    pendingEdgeStates =
                    [
                        .. runtime.RouteEdges
                            .FindAll(edge => edge.sequenceId >= firstPendingEdgeSequenceId)
                            .ConvertAll(CaptureEdgeState)
                    ];
                }
            }
        }

        cache?.Remember(runtime, config.MapId, pendingNodeStates, pendingEdgeStates);

        return new StateSnapshot
        {
            // 先登记回执（包括旧配置迁移），然后复制同一车锁中的动作状态。
            InstantReceipts = agv.InstantActions.CaptureReceipts(agv),
            actionStates = cache != null ? cache.CaptureActions(agv.actionStates) : CopyActionStates(agv.actionStates),

            agvPosition = new
            {
                deviationRange = 0,
                localizationScore = 0,
                mapDescription = "",
                mapId = config.MapId,
                mapVersion = "V44",
                positionInitialized = true,
                theta = bodyTheta,
                x = agv.X,
                y = agv.Y
            },

            batteryState = new
            {
                batteryCharge = agv.Equantity,
                batteryHealth = 0,
                batteryVoltage = 0.0,
                charging = IsCharging(agv),
                reach = 0
            },

            driving = driving,

            edgeStates = pendingEdgeStates,

            errors = cache != null ? cache.CaptureErrors(agv.VdaErrors) : CopyErrors(agv.VdaErrors),

            lastNodeId = agv.PositionID > 0
                ? agv.PositionID.ToString()
                : "",

            lastNodeSequenceId = agv.PositionID > 0
                ? agv.LastNodeSequenceId
                : 0,

            loads = loads,

            // liftStatus不是VDA5050 2.0.0标准字段，是当前项目约定的扩展字段。
            liftStatus = reportedLiftStatus,

            manufacturer = config.Manufacturer,

            nodeStates = pendingNodeStates,

            operatingMode = AgvHelper.AgvControlStatus.GetVdaOperatingMode(agv),

            orderId = agv.CurrentOrderId,

            orderUpdateId = agv.CurrentOrderUpdateId,

            paused = agv.VdaPaused || agv.ControlStatus == AgvHelper.AgvControlStatus.Manual,

            safetyState = new
            {
                eStop = agv.StopButtonStatus == 0 ? "NONE" : "AUTOACK",
                fieldViolation = false
            },

            serialNumber = serialNumber ?? agv.DeviceID.ToString(),

            timestamp = VdaTimeHelper.GetUtcTimestamp(),

            turntableState = new
            {
                theta = turntableTheta
            },

            velocity = new
            {
                omega = motion.Omega,
                vx = motion.Vx,
                vy = motion.Vy
            },

            version = config.ProtocolVersion,

            zoneSetId = config.ZoneId
        };
    }

    private static AgvVdaErrorModel?[] CopyErrors(List<AgvVdaErrorModel> source)
    {
        if (source.Count == 0) return [];
        var result = new AgvVdaErrorModel?[source.Count];
        for (var i = 0; i < source.Count; i++)
        {
            var error = source[i];
            if (error == null) continue;
            result[i] = new AgvVdaErrorModel
            {
                errorType = error.errorType, errorLevel = error.errorLevel, errorDescription = error.errorDescription,
                errorReferences = error.errorReferences?.ConvertAll(reference =>
                    reference == null
                        ? null!
                        : new AgvVdaErrorReferenceModel
                            { referenceKey = reference.referenceKey, referenceValue = reference.referenceValue })!
            };
        }

        return result;
    }

    private static List<AgvActionStateModel?>? CopyActionStates(List<AgvActionStateModel>? actions)
        => actions?.ConvertAll<AgvActionStateModel?>(action => action == null
            ? null
            : new AgvActionStateModel
            {
                actionId = action.actionId,
                actionType = action.actionType,
                actionDescription = action.actionDescription,
                actionStatus = action.actionStatus,
                resultDescription = action.resultDescription
            });

    // 每个通讯单元独立缓存，仅由所属仿真线程调用。
    // 对公开可变列表仍比较线协议字段，避免原地修改导致陈旧路线。
    internal sealed class RouteSnapshotCache
    {
        private AgvRouteRuntimeModel? _runtime;
        private string? _mapId;
        private int _target;
        private bool _completed;
        private bool _initialized;
        private VdaNodeStateModel[] _nodes = [];
        private VdaEdgeStateModel[] _edges = [];

        private AgvVdaErrorModel?[] _errors = [];
        private object[]? _loaded;
        private double _height, _length, _width;

        internal object[]? CaptureLoads(AgvModel agv)
        {
            var status = agv.LoadStatus?.Trim();
            if (string.Equals(status, "UNLOAD", StringComparison.OrdinalIgnoreCase)) return [];
            if (!string.Equals(status, "LOADED", StringComparison.OrdinalIgnoreCase)) return null;
            var h = NormalizeLoadDimension(agv.LoadDimensionHeight);
            var l = NormalizeLoadDimension(agv.LoadDimensionLength);
            var w = NormalizeLoadDimension(agv.LoadDimensionWidth);
            if (_loaded == null || h != _height || l != _length || w != _width)
            {
                _loaded = BuildLoads(agv);
                _height = h;
                _length = l;
                _width = w;
            }

            return _loaded;
        }

        internal AgvVdaErrorModel?[] CaptureErrors(List<AgvVdaErrorModel> source)
        {
            if (source.Count != _errors.Length) return _errors = CopyErrors(source);
            for (var i = 0; i < source.Count; i++)
            {
                var a = source[i];
                var b = _errors[i];
                if (a == null || b == null)
                {
                    if (a != null || b != null) return _errors = CopyErrors(source);
                    continue;
                }

                if (a.errorType != b.errorType || a.errorLevel != b.errorLevel ||
                    a.errorDescription != b.errorDescription)
                    return _errors = CopyErrors(source);
                var ar = a.errorReferences;
                var br = b.errorReferences;
                if (ar == null || br == null)
                {
                    if (ar != null || br != null) return _errors = CopyErrors(source);
                    continue;
                }

                if (ar.Count != br.Count) return _errors = CopyErrors(source);
                for (var j = 0; j < ar.Count; j++)
                {
                    var x = ar[j];
                    var y = br[j];
                    if (x == null || y == null)
                    {
                        if (x != null || y != null) return _errors = CopyErrors(source);
                    }
                    else if (x.referenceKey != y.referenceKey || x.referenceValue != y.referenceValue)
                        return _errors = CopyErrors(source);
                }
            }

            return _errors;
        }

        private List<AgvActionStateModel?>? _actions;

        internal List<AgvActionStateModel?>? CaptureActions(List<AgvActionStateModel>? source)
        {
            if (source == null)
            {
                _actions = null;
                return null;
            }

            if (_actions != null && _actions.Count == source.Count)
            {
                var same = true;
                for (var i = 0; i < source.Count; i++)
                {
                    var a = source[i];
                    var b = _actions[i];
                    if (a == null || b == null)
                    {
                        if (a != null || b != null)
                        {
                            same = false;
                            break;
                        }

                        continue;
                    }

                    if (a.actionId != b.actionId || a.actionType != b.actionType ||
                        a.actionDescription != b.actionDescription ||
                        a.actionStatus != b.actionStatus || a.resultDescription != b.resultDescription)
                    {
                        same = false;
                        break;
                    }
                }

                if (same) return _actions;
            }

            return _actions = CopyActionStates(source);
        }

        internal bool TryGet(AgvRouteRuntimeModel? runtime, string mapId,
            out VdaNodeStateModel[] nodes, out VdaEdgeStateModel[] edges)
        {
            nodes = _nodes;
            edges = _edges;
            if (!_initialized || !ReferenceEquals(runtime, _runtime) || _mapId != mapId ||
                _target != (runtime?.TargetNodeIndex ?? -1) ||
                _completed != (runtime?.IsCompleted ?? true)) return false;
            if (runtime == null || runtime.IsCompleted) return nodes.Length == 0 && edges.Length == 0;
            var start = Math.Min(runtime.Nodes.Count, Math.Max(0, runtime.TargetNodeIndex));
            if (nodes.Length != runtime.Nodes.Count - start) return false;
            for (var i = 0; i < nodes.Length; i++)
            {
                var source = runtime.Nodes[start + i];
                var dest = nodes[i];
                var pos = source.nodePosition;
                if (source.nodeId != dest.nodeId || source.sequenceId != dest.sequenceId ||
                    source.released != dest.released ||
                    (pos?.x ?? 0) != dest.nodePosition.x || (pos?.y ?? 0) != dest.nodePosition.y ||
                    (pos?.theta ?? 0) != dest.nodePosition.theta ||
                    (string.IsNullOrWhiteSpace(pos?.mapId) ? mapId : pos?.mapId) != dest.nodePosition.mapId ||
                    (pos?.allowedDeviationXY ?? 0) != dest.nodePosition.allowedDeviationXY ||
                    (pos?.allowedDeviationTheta ?? 0) != dest.nodePosition.allowedDeviationTheta) return false;
            }

            var minimum = nodes.Length > 0 ? runtime.Nodes[start].sequenceId - 1 : int.MaxValue;
            var count = 0;
            var edgeStart = runtime.EdgesAreSorted ? runtime.GetFirstEdgeIndex(minimum) : 0;
            for (var i = edgeStart; i < runtime.RouteEdges.Count; i++)
            {
                var edge = runtime.RouteEdges[i];
                if (!runtime.EdgesAreSorted && edge.sequenceId < minimum) continue;
                if (count >= edges.Length || edge.edgeId != edges[count].edgeId ||
                    edge.sequenceId != edges[count].sequenceId || edge.released != edges[count].released) return false;
                count++;
            }

            return count == edges.Length;
        }

        internal void Remember(AgvRouteRuntimeModel? runtime, string mapId, VdaNodeStateModel[] nodes,
            VdaEdgeStateModel[] edges)
        {
            _initialized = true;
            _runtime = runtime;
            _mapId = mapId;
            _target = runtime?.TargetNodeIndex ?? -1;
            _completed = runtime?.IsCompleted ?? true;
            _nodes = nodes;
            _edges = edges;
        }
    }

    private static VdaEdgeStateModel CaptureEdgeState(VdaOrderEdgeModel edge)
    {
        return new VdaEdgeStateModel
        {
            edgeId = edge.edgeId,
            sequenceId = edge.sequenceId,
            released = edge.released
        };
    }

    /// <summary>
    /// 根据AGV载货状态构建VDA5050 loads字段。
    /// UNKNOWN/未识别状态返回null，由调用方省略整个loads字段。
    /// </summary>
    private static object[]? BuildLoads(AgvModel agv)
    {
        var loadStatus = agv.LoadStatus?.Trim();

        if (string.Equals(loadStatus, "UNLOAD", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (!string.Equals(loadStatus, "LOADED", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var load = new
        {
            loadId = "DUMMY",
            boundingBoxReference = new
            {
                x = 0.0,
                y = 0.0,
                z = 0.0
            },
            // DUMMY 载荷未配置尺寸时，按实车报文填 0。
            loadDimensions = new
            {
                height = NormalizeLoadDimension(agv.LoadDimensionHeight),
                length = NormalizeLoadDimension(agv.LoadDimensionLength),
                width = NormalizeLoadDimension(agv.LoadDimensionWidth)
            },
            loadPosition = "",
            loadType = "",
            weight = 1000
        };

        return [load];
    }

    private static double NormalizeLoadDimension(double dimension)
    {
        return dimension > 0 && !double.IsInfinity(dimension) ? dimension : 0.0;
    }

    /// <summary>
    /// 构建 VDA5050 connection 报文。
    /// </summary>
    public static string BuildConnectionPayload(
        MqttConfigModel config,
        AgvModel agv,
        int connectionState,
        int headerId)
    {
        var message = new
        {
            connectionState,
            headerId,
            timestamp = VdaTimeHelper.GetUtcTimestamp(),
            version = config.ProtocolVersion,
            manufacturer = config.Manufacturer,
            serialNumber = agv.DeviceID.ToString()
        };

        return JsonConvert.SerializeObject(message);
    }

    /// <summary>
    /// 构建 VDA5050 visualization 报文。
    /// </summary>
    public static string BuildVisualizationPayload(MqttConfigModel config, AgvModel agv, int headerId)
    {
        return SerializeVisualizationSnapshot(CaptureVisualizationSnapshot(config, agv), headerId);
    }

    internal sealed class VisualizationSnapshot
    {
        internal long CapturedAt { get; } = Stopwatch.GetTimestamp();
        public object agvPosition { get; set; } = null!;
        public object velocity { get; set; } = null!;
        public int headerId { get; set; }
        public string timestamp { get; set; } = "";
        public string version { get; set; } = "";
        public string manufacturer { get; set; } = "";
        public string serialNumber { get; set; } = "";

        internal VisualizationSnapshot WithHeader(int id)
        {
            var copy = (VisualizationSnapshot)MemberwiseClone();
            copy.headerId = id;
            return copy;
        }
    }

    internal static string SerializeVisualizationSnapshot(VisualizationSnapshot snapshot, int headerId)
        => JsonConvert.SerializeObject(snapshot.WithHeader(headerId));

    internal static VisualizationSnapshot CaptureVisualizationSnapshot(MqttConfigModel config, AgvModel agv,
        string? serialNumber = null)
    {
        lock (agv.SimulationStateLock) return CaptureVisualization(config, agv, serialNumber);
    }

    private static VisualizationSnapshot CaptureVisualization(MqttConfigModel config, AgvModel agv,
        string? serialNumber)
    {
        var bodyTheta = agv.BodyTheta;

        var motion = AgvSimulationService.GetReportedMotion(agv);

        return new VisualizationSnapshot
        {
            agvPosition = new
            {
                positionInitialized = true,
                localizationScore = 100.0,
                x = agv.X,
                y = agv.Y,
                theta = bodyTheta,
                mapId = config.MapId,
                mapDescription = ""
            },

            velocity = new
            {
                vx = motion.Vx,
                vy = motion.Vy,
                omega = motion.Omega
            },

            timestamp = VdaTimeHelper.GetUtcTimestamp(),
            version = config.ProtocolVersion,
            manufacturer = config.Manufacturer,
            serialNumber = serialNumber ?? agv.DeviceID.ToString()
        };
    }

    /// <summary>
    /// 构建 VDA5050 factsheet 报文。
    /// </summary>
    public static string BuildFactSheetPayload(MqttConfigModel config, AgvModel agv, int headerId)
        => BuildFactSheetPayload(config, agv.DeviceID.ToString(), headerId, null);

    internal sealed class FactSheetCache
    {
        private TypeSpecificationModel? _spec;

        internal TypeSpecificationModel Get(FactSheetConfigModel config)
        {
            if (_spec == null || _spec.AgvKinematic != config.AgvKinematic ||
                _spec.AgvClass != config.AgvClass || _spec.MaxLoadMass != config.MaxLoadMass)
                _spec = CreateTypeSpecification(config);
            return _spec;
        }
    }

    private static TypeSpecificationModel CreateTypeSpecification(FactSheetConfigModel config) => new()
    {
        AgvKinematic = config.AgvKinematic, AgvClass = config.AgvClass, MaxLoadMass = config.MaxLoadMass
    };

    internal static string BuildFactSheetPayload(MqttConfigModel config, string serialNumber, int headerId,
        FactSheetCache? cache)
    {
        var factSheetConfig = config.FactSheetConfig;
        var message = new VdaFactSheetModel
        {
            TypeSpecification = cache != null ? cache.Get(factSheetConfig) : CreateTypeSpecification(factSheetConfig),

            HeaderId = headerId,
            Timestamp = VdaTimeHelper.GetUtcTimestamp(),
            Version = config.ProtocolVersion,
            Manufacturer = config.Manufacturer,
            SerialNumber = serialNumber
        };

        return JsonConvert.SerializeObject(message);
    }

    /// <summary>
    /// 判断AGV是否正在行驶。
    /// </summary>
    private static bool IsDriving(AgvModel agv)
    {
        return IsDriving(agv, AgvSimulationService.GetReportedMotion(agv));
    }

    /// <summary>
    /// HX：已经进入车体旋转阶段时，即使当前采样点线速度/角速度恰好为零，
    /// 仍保持旋转运行状态。只修正 State.driving，不修改任何实际运动数据。
    /// 调用者持有 SimulationStateLock。
    /// </summary>
    private static bool IsDriving(AgvModel agv, (double Vx, double Vy, double Omega) motion)
    {
        if (agv.VdaPaused || agv.OnlineStatus != 1 || agv.RunStatus == 0)
        {
            return false;
        }

        if (Math.Abs(motion.Vx) > 0.000001 || Math.Abs(motion.Vy) > 0.000001 ||
            Math.Abs(motion.Omega) > 0.000001)
        {
            return true;
        }

        // 仅对已进入且尚未完成的旋转阶段补足状态；
        // 不以存在 RouteRuntime 或 RunStatus == 1 单独推断 driving，
        // 避免将未放行、等待动作、零限速等静止情况误报为行驶。
        return agv.RunStatus == 1 &&
               agv.RouteRuntime is { IsRotating: true, IsCompleted: false };
    }

    /// <summary>
    /// 判断AGV是否正在充电。
    /// </summary>
    private static bool IsCharging(AgvModel agv)
    {
        /*
         * 这里按你前面说的充电状态理解：
         * ChargeStatus = 1 表示充电启动。
         * ChargeStatus = 2 表示充电停止。
         */
        return agv.ChargeStatus == 1;
    }
}