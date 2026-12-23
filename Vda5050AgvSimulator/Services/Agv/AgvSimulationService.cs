using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using System.Linq;
using System.Runtime.CompilerServices;
using Vda5050AgvSimulator.Models.Mqtt;
using Newtonsoft.Json.Linq;
using Vda5050AgvSimulator.Helpers;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Models.Vda;

namespace Vda5050AgvSimulator.Services.Agv;

public class AgvSimulationService
{
    private readonly AgvStoreService _agvStoreService;
    private int _orderUiNotifyPending;

    private const double DefaultMoveSpeed = 1.0;

    /// <summary>
    /// 仿真移动加速倍率。
    /// 只影响仿真显示速度，不代表真实AGV速度。
    /// 例如 RCS 下发 maxSpeed=0.5，倍率=5，则仿真按 2.5 移动。
    /// </summary>
    private static double SimulationMoveSpeedScale =>
        ValidScale(ConfigStoreService.Instance.MqttConfig.SimulationMoveSpeedScale);

    // 不再设置最低速度：订单中的低速和零速均有效。

    private const double ReachTolerance = 0.03;

    private const double PositionEpsilon = 0.000001;

    private const double DefaultRotateSpeedDegreePerSecond = 30.0;


    /// <summary>
    /// 仿真旋转加速倍率。
    /// 只影响仿真旋转显示速度。
    /// 例如原来 30°/s，倍率=4，则仿真按 120°/s 旋转。
    /// </summary>
    private static double SimulationRotateSpeedScale =>
        ValidScale(ConfigStoreService.Instance.MqttConfig.SimulationRotateSpeedScale);

    private const double RotateToleranceDegree = 0.01;

    /// <summary>
    /// 单个仿真子步最多 50ms；调度延迟由外层分步补偿，避免一次性跨越大量节点。
    /// </summary>
    internal const double MaxDeltaSeconds = 0.05;

    private const int MaxTransitionsPerStep = 64;

    private const double DefaultLiftActionDurationSeconds = 4.0;

    private const double LiftActionInitializingSeconds = 0.2;

    private const string EmptyLoadStatus = "UNLOAD";

    private const string LoadedStatus = "LOADED";

    private readonly ConditionalWeakTable<AgvModel, Queue<LiftActionRuntimeModel>> _liftActionQueues = new();

    // HX 局部 sequenceId 分段缓存。以当前路线对象为键，取消或替换路线后旧缓存不会被执行。
    private sealed class PendingStraightSegment
    {
        public int UpdateId { get; set; }
        public List<VdaOrderNodeModel> Nodes { get; set; } = [];
        public List<VdaOrderEdgeModel> Edges { get; set; } = [];
    }

    private readonly ConditionalWeakTable<AgvRouteRuntimeModel, Queue<PendingStraightSegment>>
        _pendingStraightSegments = new();

    // 原始 Order 字段与强类型模型关联，不依赖现有 VdaOrderEdgeModel 是否声明了可选字段。
    private sealed class NodeMotionData
    {
        public double? Theta;
        public bool HasXY;
    }

    private sealed class EdgeMotionData
    {
        public double? MaxSpeed;
        public double? Orientation;
        public string OrientationType = "TANGENTIAL";
        public double? MaxRotationSpeed;
        public bool? RotationAllowed;
    }

    private sealed class MotionSample
    {
        public AgvRouteRuntimeModel? Route;
        public double WorldVx;
        public double WorldVy;
        public double Omega;
    }

    private static readonly ConditionalWeakTable<VdaOrderNodeModel, NodeMotionData> NodeMotion = new();
    private static readonly ConditionalWeakTable<VdaOrderEdgeModel, EdgeMotionData> EdgeMotion = new();
    private static readonly ConditionalWeakTable<AgvModel, MotionSample> MotionSamples = new();

    private static bool IsFiniteNumber(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static double ValidScale(double value) =>
        IsFiniteNumber(value) && value >= 0.01 && value <= 20 ? value : 1.0;

    private static double? ReadNumber(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        var numberText = token is JValue jv && jv.Value is IFormattable formatted
            ? formatted.ToString(null, CultureInfo.InvariantCulture)
            : token.ToString();
        if (!double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !IsFiniteNumber(value))
            throw new FormatException("Order 中存在无效数值：" + token.Path);
        return value;
    }

    private static Dictionary<int, JObject> IndexRawSequence(JArray items)
    {
        var result = new Dictionary<int, JObject>(items.Count);
        foreach (var token in items)
            if (token is JObject item && item["sequenceId"] != null)
                result[(int)item["sequenceId"]!] = item; // 原 GroupBy(...).Last() 语义。
        return result;
    }

    internal static void CaptureRawOrderMotion(VdaOrderModel order, JObject raw)
    {
        if (raw["nodes"] is JArray rawNodes && order.nodes != null)
        {
            var bySequence = IndexRawSequence(rawNodes);
            foreach (var node in order.nodes)
            {
                if (node == null || !bySequence.TryGetValue(node.sequenceId, out var item)) continue;
                var pos = item["nodePosition"] as JObject;
                var data = NodeMotion.GetValue(node, _ => new NodeMotionData());
                data.Theta = ReadNumber(pos?["theta"]);
                data.HasXY = ReadNumber(pos?["x"]).HasValue && ReadNumber(pos?["y"]).HasValue;
            }
        }

        if (raw["edges"] is JArray rawEdges && order.edges != null)
        {
            var bySequence = IndexRawSequence(rawEdges);
            foreach (var edge in order.edges)
            {
                if (edge == null || !bySequence.TryGetValue(edge.sequenceId, out var item)) continue;
                var data = EdgeMotion.GetValue(edge, _ => new EdgeMotionData());
                data.MaxSpeed = ReadNumber(item["maxSpeed"]);
                data.Orientation = ReadNumber(item["orientation"]);
                data.OrientationType = (string?)item["orientationType"] ?? "TANGENTIAL";
                data.MaxRotationSpeed = ReadNumber(item["maxRotationSpeed"]);
                data.RotationAllowed = (bool?)item["rotationAllowed"];
                if (data.MaxSpeed < 0 || data.MaxRotationSpeed < 0)
                    throw new FormatException("Order 速度不能为负数，edge=" + edge.edgeId);
                if (data.Orientation.HasValue && !string.Equals(data.OrientationType, "GLOBAL",
                                                  StringComparison.OrdinalIgnoreCase)
                                              && !string.Equals(data.OrientationType, "TANGENTIAL",
                                                  StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("不支持的 orientationType：" + data.OrientationType);
            }
        }
    }

    internal static bool HasOrderXY(VdaOrderNodeModel node) =>
        NodeMotion.TryGetValue(node, out var data) ? data.HasXY : node.nodePosition != null;

    private static void SetMotion(AgvModel agv, double worldVx = 0, double worldVy = 0, double omega = 0)
    {
        var sample = MotionSamples.GetValue(agv, _ => new MotionSample());
        sample.Route = agv.RouteRuntime;
        sample.WorldVx = worldVx;
        sample.WorldVy = worldVy;
        sample.Omega = omega;
    }

    /// <summary>
    /// 订单更新只更新路线，不得隐式解除 startPause。
    /// 暂停期间始终保持零速度和停止状态，只有 stopPause/resume 等明确恢复动作可以解除。
    /// 调用方必须持有 agv.SimulationStateLock。
    /// </summary>
    private static void PreservePauseState(AgvModel agv)
    {
        if (!agv.VdaPaused) return;
        SetMotion(agv);
        agv.RunStatus = 0;
    }

    // 调用者持有 SimulationStateLock。VDA velocity 使用车体坐标系，而不是地图坐标系。
    internal static (double Vx, double Vy, double Omega) GetReportedMotion(AgvModel agv)
    {
        if (agv.VdaPaused || agv.OnlineStatus != 1 || agv.RunStatus == 0 || agv.RouteRuntime == null ||
            !MotionSamples.TryGetValue(agv, out var sample) || !ReferenceEquals(sample.Route, agv.RouteRuntime))
            return (0, 0, 0);
        var theta = agv.BodyTheta;
        return (sample.WorldVx * Math.Cos(theta) + sample.WorldVy * Math.Sin(theta),
            -sample.WorldVx * Math.Sin(theta) + sample.WorldVy * Math.Cos(theta), sample.Omega);
    }

    private sealed class LiftActionRuntimeModel
    {
        public AgvActionModel Action { get; set; } = new();

        public string? SingleNodeId { get; set; }

        public double TargetHeight { get; set; }

        public double ElapsedSeconds { get; set; }
    }

    /// <summary>
    /// 初始化AGV仿真服务。
    /// </summary>
    public AgvSimulationService()
    {
        _agvStoreService = AgvStoreService.Instance;

        _agvStoreService.EnsureLoadedFromConfig();
    }

    /// <summary>
    /// 应用VDA5050订单基础信息。
    /// </summary>
    public bool ApplyOrderHeader(AgvModel? agv, string orderId, int orderUpdateId)
    {
        if (agv == null)
        {
            return false;
        }

        bool needNotify;
        bool applied;

        lock (agv.SimulationStateLock)
        {
            if (string.Equals(agv.CurrentOrderId, orderId, StringComparison.OrdinalIgnoreCase) &&
                orderUpdateId < agv.CurrentOrderUpdateId)
            {
                return false;
            }

            agv.InstantActions.Initialize(agv);
            if (!string.Equals(agv.CurrentOrderId, orderId, StringComparison.OrdinalIgnoreCase) &&
                !HasSimulationWork(agv))
            {
                ClearReplacedOrderActions(agv, true);
                agv.actions?.RemoveAll(action => action == null || !agv.InstantActions.IsInstant(action.actionId));
            }

            agv.CurrentOrderId = orderId;
            agv.CurrentOrderUpdateId = orderUpdateId;
            PreservePauseState(agv);

            // 新订单被接受后，不再保留上次无订单可取消的警告。
            agv.VdaErrors.RemoveAll(error =>
                string.Equals(error.errorType, "noOrderToCancel", StringComparison.OrdinalIgnoreCase));

            applied = true;
            needNotify = true;
        }

        if (needNotify)
        {
            NotifyAgvStateUpdated();
        }

        return applied;
    }

    /// <summary>
    /// 应用完整订单路线。
    /// 不再直接跳到最后一个节点，先停在第一个节点，再按周期逐步移动到后续节点。
    /// 同时支持 nodes 只有 1 个、edges 为空、动作挂在 node.actions 上的单节点动作订单。
    /// </summary>
    public bool ApplyOrderRoute(
        AgvModel agv,
        string orderId,
        int orderUpdateId,
        List<VdaOrderNodeModel> nodes,
        List<VdaOrderEdgeModel>? edges)
    {
        var needNotify = false;
        bool applied;

        lock (agv.SimulationStateLock)
        {
            if (nodes.Count == 0)
            {
                agv.RouteRuntime = null;
                agv.RunStatus = 0;

                needNotify = true;
                applied = false;
            }
            else
            {
                var routeNodes = nodes
                    .OrderBy(x => x.sequenceId)
                    .ToList();

                var routeEdges = (edges ?? [])
                    .OrderBy(x => x.sequenceId)
                    .ToList();

                if (IsSingleNodeActionOrder(routeNodes, routeEdges))
                {
                    applied = ApplySingleNodeActionOrder(
                        agv,
                        orderId,
                        orderUpdateId,
                        routeNodes[0]);

                    needNotify = applied;
                }
                else
                {
                    var existingRuntime = agv.RouteRuntime;

                    if (existingRuntime != null &&
                        string.Equals(existingRuntime.OrderId, orderId, StringComparison.OrdinalIgnoreCase))
                    {
                        // 仅对已释放、无动作、同方向直线的 HX 重置序号分段启用缓存。
                        // 标准 VDA 路线更新仍走原有合并方法；不改写已在执行的订单版本。
                        if (TryQueueStraightSegment(agv, existingRuntime, orderUpdateId, routeNodes, routeEdges))
                        {
                            applied = true;
                        }
                        else if (_pendingStraightSegments.TryGetValue(existingRuntime, out var pending) &&
                                 pending.Count > 0 && orderUpdateId > existingRuntime.OrderUpdateId)
                        {
                            // 已经缓存连续段时，不允许不连续的更新覆盖它；等待 RCS 重发。
                            applied = false;
                        }
                        else
                        {
                            applied = ApplySameOrderUpdate(
                                agv,
                                existingRuntime,
                                orderId,
                                orderUpdateId,
                                routeNodes,
                                routeEdges);
                        }

                        needNotify = applied;
                    }
                    else if (string.Equals(agv.CurrentOrderId, orderId, StringComparison.OrdinalIgnoreCase) &&
                             orderUpdateId < agv.CurrentOrderUpdateId)
                    {
                        applied = false;
                    }
                    else if (existingRuntime == null &&
                             string.Equals(agv.CurrentOrderId, orderId, StringComparison.OrdinalIgnoreCase) &&
                             orderUpdateId == agv.CurrentOrderUpdateId &&
                             agv.LastNodeSequenceId == routeNodes[routeNodes.Count - 1].sequenceId &&
                             IsAgvAtStartNode(agv, routeNodes[routeNodes.Count - 1]))
                    {
                        // 已到达末节点的同版本订单重发，不再次回到起点或执行旋转。
                        applied = true;
                    }
                    else if (!IsAgvAtStartNode(agv, routeNodes[0]))
                    {
                        applied = false;
                    }
                    else
                    {
                        var continuesReachedNode =
                            string.Equals(agv.CurrentOrderId, orderId, StringComparison.OrdinalIgnoreCase) &&
                            (agv.LastNodeSequenceId == routeNodes[0].sequenceId ||
                             (routeNodes[0].sequenceId == 0 && agv.LastNodeSequenceId > 0 &&
                              IsAgvAtStartNode(agv, routeNodes[0]) &&
                              IsSamePositionAndHeading(agv, routeNodes[0]) &&
                              !(routeNodes[0].actions is { Count: > 0 }))) &&
                            orderUpdateId > agv.CurrentOrderUpdateId;
                        agv.RouteRuntime = null;
                        SetMotion(agv);

                        var newOrder = !string.Equals(existingRuntime?.OrderId ?? agv.CurrentOrderId, orderId,
                            StringComparison.OrdinalIgnoreCase);
                        agv.CurrentOrderId = orderId;
                        agv.CurrentOrderUpdateId = orderUpdateId;

                        // 新订单开始时只清理一次旧动作状态；暂停状态独立保留。
                        // 后续边动作/节点动作不能再 Clear，否则 0 长度边动作状态会被重复节点清掉。
                        if (!continuesReachedNode)
                        {
                            agv.InstantActions.Initialize(agv);
                            agv.InstantActions.FailInterrupted(agv);
                            _liftActionQueues.Remove(agv);
                            agv.actions = [];
                            ClearReplacedOrderActions(agv, newOrder);
                        }

                        // 起点 theta 只执行一次。新订单若需对准，使用正常旋转状态机，
                        // 不瞬间改写车头；已完成段的同订单衔接点不重新旋转。
                        var runtime = new AgvRouteRuntimeModel
                        {
                            OrderId = orderId,
                            OrderUpdateId = orderUpdateId,
                            Nodes = routeNodes,
                            TargetNodeIndex = 0,
                            IsCompleted = false
                        };
                        runtime.SetSortedEdges(routeEdges);
                        agv.RouteRuntime = runtime;
                        ApplyReachedNode(agv, routeNodes[0], false, false);

                        if (continuesReachedNode)
                        {
                            // 衔接点已执行，不能再次使用旧姿态转回去。
                            // 保留已接受动作状态，只执行衔接点上新出现的 actionId。
                            CompleteReachedTargetNode(agv, runtime, routeNodes[0], true, onlyNewNodeActions: true);
                        }
                        else if (!TryStartRotateAfterArrive(agv, runtime, routeNodes[0]))
                        {
                            CompleteReachedTargetNode(agv, runtime, routeNodes[0], true);
                        }

                        if (_liftActionQueues.TryGetValue(agv, out _) && !agv.VdaPaused)
                        {
                            agv.RunStatus = 1;
                        }

                        applied = true;
                        needNotify = true;
                    }
                }
            }

            if (applied)
            {
                // 接收续单/新订单不等于恢复指令。暂停状态必须保持到 stopPause/resume。
                PreservePauseState(agv);
                agv.VdaErrors.RemoveAll(error =>
                    string.Equals(error.errorType, "noOrderToCancel", StringComparison.OrdinalIgnoreCase));
            }
        }

        if (needNotify)
        {
            NotifyAgvStateUpdated();
        }

        return applied;
    }

    /// <summary>
    /// 判断是否是单节点动作订单。
    /// 例如：
    /// nodes 只有 1 个，edges 为空，动作挂在 nodes[0].actions 上。
    /// RCS 发送的 Action_O48 / Action_O63 / Action_O42 就属于这种。
    /// </summary>
    private static bool IsSingleNodeActionOrder(
        List<VdaOrderNodeModel> nodes,
        List<VdaOrderEdgeModel> edges)
    {
        if (nodes.Count != 1)
        {
            return false;
        }

        if (edges.Count > 0)
        {
            return false;
        }

        return nodes[0].actions is { Count: > 0 };
    }

    /// <summary>
    /// 应用单节点动作订单。
    /// 这种订单不需要路线移动，只需要解析并执行当前节点动作，然后上报 FINISHED。
    /// </summary>
    private bool ApplySingleNodeActionOrder(
        AgvModel agv,
        string orderId,
        int orderUpdateId,
        VdaOrderNodeModel node)
    {
        if (string.Equals(agv.CurrentOrderId, orderId, StringComparison.OrdinalIgnoreCase))
        {
            if (orderUpdateId < agv.CurrentOrderUpdateId)
            {
                return false;
            }

            // RCS 重发动作订单或更新订单版本时，已受理的 actionId 继续执行或保留完成状态。
            if (agv.RouteRuntime == null && node.actions!.All(action =>
                    !string.IsNullOrWhiteSpace(action.actionId) &&
                    agv.actionStates.Any(state =>
                        string.Equals(state.actionId, action.actionId, StringComparison.OrdinalIgnoreCase))))
            {
                agv.CurrentOrderUpdateId = orderUpdateId;
                return true;
            }
        }

        var actions = ToAgvActions(node.actions);
        var newOrder = !string.Equals(agv.RouteRuntime?.OrderId ?? agv.CurrentOrderId, orderId,
            StringComparison.OrdinalIgnoreCase);
        agv.InstantActions.Initialize(agv);
        agv.InstantActions.FailInterrupted(agv);

        agv.RouteRuntime = null;

        agv.CurrentOrderId = orderId;
        agv.CurrentOrderUpdateId = orderUpdateId;

        // 新订单清理旧订单动作，独立即时回执不受订单切换影响。
        ClearReplacedOrderActions(agv, newOrder);
        if (!newOrder)
            actions.RemoveAll(action => !string.IsNullOrWhiteSpace(action.actionId) &&
                                        agv.actionStates.Any(state =>
                                            state != null && InstantActionHistory.IsTerminal(state) &&
                                            string.Equals(state.actionId, action.actionId,
                                                StringComparison.OrdinalIgnoreCase)));
        agv.actions = actions;

        // 独立 rotateLoad 订单也只控制托盘，避免把节点的附带 theta 写回车头。
        ApplyReachedNode(agv, node, !actions.Any(IsRotateLoadAction), false);

        if (actions.Count == 1 && IsLiftAction(actions[0]))
        {
            ApplySingleNodeLiftAction(agv, node.nodeId, actions[0]);
        }
        else
        {
            _liftActionQueues.Remove(agv);
            ApplyActions(agv, actions);
        }

        // 独立升降动作执行期间为运行中，已完成动作仍保持停止状态。
        agv.RunStatus = agv.VdaPaused ? 0 : (_liftActionQueues.TryGetValue(agv, out _) ? 1 : 2);
        return true;
    }

    /// <summary>
    /// RCS 连续下发同一地标、同一高度的独立升降订单时，沿用机构进度并回报最新动作ID。
    /// </summary>
    private void ApplySingleNodeLiftAction(AgvModel agv, string nodeId, AgvActionModel action)
    {
        var targetHeight = GetLiftTargetHeight(action);

        if (_liftActionQueues.TryGetValue(agv, out var queue))
        {
            var current = queue.Peek();

            if (queue.Count == 1 &&
                current.SingleNodeId != null &&
                string.Equals(current.SingleNodeId, nodeId, StringComparison.OrdinalIgnoreCase) &&
                current.TargetHeight == targetHeight)
            {
                current.Action = action;
                UpsertActionState(agv, action, GetLiftActionProgressStatus(current.ElapsedSeconds), string.Empty);
                return;
            }

            _liftActionQueues.Remove(agv);
        }
        else
        {
            var targetLoadStatus = targetHeight > 0 ? LoadedStatus : EmptyLoadStatus;

            if (agv.LiftHeight == targetHeight &&
                string.Equals(agv.LoadStatus?.Trim(), targetLoadStatus, StringComparison.OrdinalIgnoreCase))
            {
                UpsertActionState(agv, action, "FINISHED", string.Empty);
                return;
            }
        }

        EnqueueLiftAction(agv, action, targetHeight, nodeId);
    }

    // 保守匹配：坐标和姿态都必须一致，不在此处重算或覆盖角度。
    private static bool IsSamePositionAndHeading(AgvModel agv, VdaOrderNodeModel node)
    {
        var dx = agv.X - GetNodeX(node);
        var dy = agv.Y - GetNodeY(node);
        var theta = GetNodeAngleDegree(node);
        return IsFiniteNumber(dx) && IsFiniteNumber(dy) &&
               Math.Abs(dx) <= PositionEpsilon && Math.Abs(dy) <= PositionEpsilon &&
               (!theta.HasValue || Math.Abs(GetSignedTurnDifference(agv.Angle, theta.Value)) <= RotateToleranceDegree);
    }

    /// <summary>
    /// HX 分段通常是 30(seq0)->29(seq2)，再 29(seq0)->28(seq2)。
    /// 只缓存相邻版本的、与尾部同向的、无动作的完全放行直线路线。
    /// 保留原始报文序号、速度以及原对象的 NodeMotion/EdgeMotion 元数据。
    /// 调用者已持有 SimulationStateLock。
    /// </summary>
    private bool TryQueueStraightSegment(
        AgvModel agv, AgvRouteRuntimeModel runtime, int updateId,
        List<VdaOrderNodeModel> nodes, List<VdaOrderEdgeModel> edges)
    {
        if (runtime.IsCompleted || runtime.Nodes.Count < 2 || updateId <= runtime.OrderUpdateId)
            return false;

        _pendingStraightSegments.TryGetValue(runtime, out var queue);
        if (queue != null && queue.Any(x => x.UpdateId == updateId))
            return true; // 同版本重发不重复入队。

        if (nodes.Count < 2 || nodes[0].sequenceId != 0 || edges.Count != nodes.Count - 1 ||
            nodes.Any(x => !x.released || x.actions is { Count: > 0 }) ||
            edges.Any(x => !x.released || x.actions is { Count: > 0 }))
            return false;

        var tail = queue is { Count: > 0 } ? queue.Last() : null;
        var previousNodes = tail?.Nodes ?? runtime.Nodes;
        var previousId = tail?.UpdateId ?? runtime.OrderUpdateId;
        var end = previousNodes[previousNodes.Count - 1];
        var beforeEnd = previousNodes[previousNodes.Count - 2];
        var start = nodes[0];
        if (updateId != (long)previousId + 1 || end.sequenceId == 0 ||
            end.actions is { Count: > 0 } ||
            !string.Equals(end.nodeId, start.nodeId, StringComparison.OrdinalIgnoreCase) ||
            Math.Abs(GetNodeX(end) - GetNodeX(start)) > PositionEpsilon ||
            Math.Abs(GetNodeY(end) - GetNodeY(start)) > PositionEpsilon)
            return false;

        var endTheta = GetNodeAngleDegree(end);
        var startTheta = GetNodeAngleDegree(start);
        if (!endTheta.HasValue || !startTheta.HasValue ||
            Math.Abs(GetSignedTurnDifference(endTheta.Value, startTheta.Value)) > RotateToleranceDegree)
            return false;

        var oldDx = GetNodeX(end) - GetNodeX(beforeEnd);
        var oldDy = GetNodeY(end) - GetNodeY(beforeEnd);
        var oldLength = Math.Sqrt(oldDx * oldDx + oldDy * oldDy);
        if (!IsFiniteNumber(oldLength) || oldLength <= PositionEpsilon)
            return false;
        oldDx /= oldLength;
        oldDy /= oldLength;

        for (var i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var edge = edges[i - 1];
            var theta = GetNodeAngleDegree(node);
            var dx = GetNodeX(node) - GetNodeX(nodes[i - 1]);
            var dy = GetNodeY(node) - GetNodeY(nodes[i - 1]);
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (node.sequenceId != i * 2 || edge.sequenceId != i * 2 - 1 ||
                !string.Equals(edge.startNodeId, nodes[i - 1].nodeId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(edge.endNodeId, node.nodeId, StringComparison.OrdinalIgnoreCase) ||
                !theta.HasValue || Math.Abs(GetSignedTurnDifference(endTheta.Value, theta.Value)) >
                RotateToleranceDegree ||
                !IsFiniteNumber(length) || length <= PositionEpsilon || GetMoveSpeed(agv, edge) <= 0)
                return false;

            // 防止把拐弯、掉头误判成连续直线；允许地图坐标的微小浮点误差。
            if (oldDx * (dx / length) + oldDy * (dy / length) < 0.99999)
                return false;
        }

        queue ??= _pendingStraightSegments.GetValue(runtime, _ => new Queue<PendingStraightSegment>());
        if (queue.Count >= 64)
            return false;
        queue.Enqueue(new PendingStraightSegment { UpdateId = updateId, Nodes = nodes, Edges = edges });
        FreezeDiagnosticService.WriteRateLimited($"HX_QUEUE_{agv.DeviceID}",
            $"AGV[{agv.DeviceID}] 缓存直线段：update={updateId} {start.nodeId}->{nodes[nodes.Count - 1].nodeId}");
        return true;
    }

    /// <summary>
    /// 不清空运动状态，不执行起点动作，不改变既有旋转逻辑。
    /// 当前段完成后立即使用下一段；余下的仿真时间由原 StepAgv 循环继续消费。
    /// </summary>
    private bool TryContinueStraightSegment(AgvModel agv, AgvRouteRuntimeModel runtime)
    {
        if (agv.VdaPaused || !ReferenceEquals(agv.RouteRuntime, runtime) ||
            _liftActionQueues.TryGetValue(agv, out _) ||
            !_pendingStraightSegments.TryGetValue(runtime, out var queue) || queue.Count == 0)
            return false;

        var next = queue.Peek();
        var start = next.Nodes[0];
        if (!IsAgvAtStartNode(agv, start) || !IsSamePositionAndHeading(agv, start) ||
            next.UpdateId != (long)runtime.OrderUpdateId + 1 ||
            GetMoveSpeed(agv, next.Edges[0]) <= 0)
        {
            _pendingStraightSegments.Remove(runtime);
            return false; // 真实条件不符时仍按正常停止/重发处理。
        }

        // 先建好新 runtime 再切换，保留真实报文的局部 sequenceId。
        var nextRuntime = new AgvRouteRuntimeModel
        {
            OrderId = runtime.OrderId,
            OrderUpdateId = next.UpdateId,
            Nodes = next.Nodes,
            TargetNodeIndex = 1,
            IsCompleted = false
        };
        nextRuntime.SetSortedEdges(next.Edges);
        queue.Dequeue();
        _pendingStraightSegments.Remove(runtime);
        if (queue.Count > 0)
            _pendingStraightSegments.Add(nextRuntime, queue);

        // 若当前仿真子步恰好用完，保留上一段真实运动样本直到下一步计算新速度，
        // 不因更换 RouteRuntime 对象产生一个虚假的零速 State。
        if (MotionSamples.TryGetValue(agv, out var sample) && ReferenceEquals(sample.Route, runtime))
            sample.Route = nextRuntime;

        agv.RouteRuntime = nextRuntime;
        agv.CurrentOrderUpdateId = next.UpdateId;
        agv.LastNodeSequenceId = start.sequenceId;
        agv.RunStatus = 1;
        FreezeDiagnosticService.WriteRateLimited($"HX_JOIN_{agv.DeviceID}",
            $"AGV[{agv.DeviceID}] 连续衔接：update={runtime.OrderUpdateId}->{next.UpdateId} node={start.nodeId}");
        return true;
    }

    /// <summary>
    /// 应用同一个orderId的路线更新。
    /// VDA5050中，同一个orderId的后续orderUpdateId可能从未来节点开始扩展路线，
    /// 例如第一段 99 -> 127，第二段从 127 -> 142。
    /// 这种情况下不能要求AGV当前已经在新Nodes[0]处，而是应该把新路线合并到旧runtime中。
    /// 注意：该方法由外层持锁调用，内部不再触发通知。
    /// </summary>
    private bool ApplySameOrderUpdate(
        AgvModel? agv,
        AgvRouteRuntimeModel? runtime,
        string orderId,
        int orderUpdateId,
        List<VdaOrderNodeModel>? updateNodes,
        List<VdaOrderEdgeModel>? updateEdges)
    {
        if (agv == null)
        {
            return false;
        }

        if (runtime == null)
        {
            return false;
        }

        if (updateNodes == null || updateNodes.Count == 0)
        {
            return false;
        }

        updateEdges ??= [];

        if (orderUpdateId < runtime.OrderUpdateId)
        {
            return false;
        }

        if (orderUpdateId == runtime.OrderUpdateId)
        {
            return true;
        }

        var mergeNode = updateNodes[0];

        var mergeNodeIndex = runtime.Nodes.FindIndex(x =>
            x.sequenceId == mergeNode.sequenceId &&
            string.Equals(x.nodeId, mergeNode.nodeId, StringComparison.OrdinalIgnoreCase));

        if (mergeNodeIndex < 0)
        {
            return false;
        }

        if (mergeNodeIndex < runtime.TargetNodeIndex - 1)
        {
            return false;
        }

        var oldTargetNodeIndex = runtime.TargetNodeIndex;

        VdaOrderNodeModel? oldTargetNode = null;

        if (oldTargetNodeIndex >= 0 &&
            oldTargetNodeIndex < runtime.Nodes.Count &&
            !runtime.IsCompleted)
        {
            oldTargetNode = runtime.Nodes[oldTargetNodeIndex];
        }

        var updateStartsAfterCurrentTarget =
            oldTargetNode != null &&
            mergeNodeIndex > oldTargetNodeIndex;

        var updateStartsAtCurrentTarget =
            oldTargetNode != null &&
            mergeNodeIndex == oldTargetNodeIndex;

        runtime.OrderId = orderId;
        runtime.OrderUpdateId = orderUpdateId;

        var oldMergeNode = runtime.Nodes[mergeNodeIndex];

        var mergedMergeNode = MergeConnectNode(oldMergeNode, mergeNode);

        var mergedUpdateNodes = new List<VdaOrderNodeModel>
        {
            mergedMergeNode
        };

        mergedUpdateNodes.AddRange(updateNodes.Skip(1));

        runtime.Nodes =
        [
            .. runtime.Nodes
                .Take(mergeNodeIndex)
                .Concat(mergedUpdateNodes)
                .GroupBy(x => x.sequenceId)
                .Select(x => x.Last())
                .OrderBy(x => x.sequenceId)
        ];

        runtime.SetSortedEdges([
            .. runtime.RouteEdges
                .Where(x => x.sequenceId < mergeNode.sequenceId)
                .Concat(updateEdges)
                .GroupBy(x => x.sequenceId)
                .Select(x => x.Last())
                .OrderBy(x => x.sequenceId)
        ]);

        int newTargetNodeIndex;

        if (updateStartsAfterCurrentTarget && oldTargetNode != null)
        {
            newTargetNodeIndex = runtime.Nodes.FindIndex(x =>
                x.sequenceId == oldTargetNode.sequenceId &&
                string.Equals(x.nodeId, oldTargetNode.nodeId, StringComparison.OrdinalIgnoreCase));
        }
        else if (updateStartsAtCurrentTarget)
        {
            newTargetNodeIndex = runtime.Nodes.FindIndex(x =>
                x.sequenceId == mergeNode.sequenceId &&
                string.Equals(x.nodeId, mergeNode.nodeId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            newTargetNodeIndex = runtime.Nodes.FindIndex(x =>
                x.sequenceId > mergeNode.sequenceId);
        }

        if (newTargetNodeIndex < 0)
        {
            runtime.TargetNodeIndex = runtime.Nodes.Count > 0
                ? runtime.Nodes.Count - 1
                : 0;

            runtime.IsCompleted = true;
            agv.RunStatus = 2;
        }
        else
        {
            runtime.TargetNodeIndex = newTargetNodeIndex;
            runtime.IsCompleted = false;

            if (agv.VdaPaused)
            {
                PreservePauseState(agv);
            }
            else if ((agv.RunStatus is 0 or 2) && !_liftActionQueues.TryGetValue(agv, out _))
            {
                agv.RunStatus = 1;
            }
        }

        var isRotatingProtectedNode =
            runtime is { IsRotating: true, RotatingNode: not null } &&
            (
                oldTargetNode != null &&
                runtime.RotatingNode.sequenceId == oldTargetNode.sequenceId &&
                string.Equals(runtime.RotatingNode.nodeId, oldTargetNode.nodeId, StringComparison.OrdinalIgnoreCase)
                ||
                runtime.RotatingNode.sequenceId == mergeNode.sequenceId &&
                string.Equals(runtime.RotatingNode.nodeId, mergeNode.nodeId, StringComparison.OrdinalIgnoreCase)
            );

        if (!updateStartsAfterCurrentTarget && !isRotatingProtectedNode)
        {
            runtime.IsRotating = false;
            runtime.RotatingNode = null;
            runtime.RotateTargetAngleDegree = 0;
            runtime.RotateMode = RotateMode.None;
            runtime.RotateDirection = AgvTurnHelper.TurnDirection.NoTurn;
        }

        runtime.FinishedEdgeActionSequenceIds.RemoveWhere(x => x >= mergeNode.sequenceId);

        agv.RouteRuntime = runtime;
        agv.CurrentOrderId = orderId;
        agv.CurrentOrderUpdateId = orderUpdateId;
        PreservePauseState(agv);
        return true;
    }

    /// <summary>
    /// 合并同订单更新的衔接节点。
    /// 衔接节点通常已经存在于旧路线中，不建议用 updateNodes[0] 完全覆盖。
    /// 这里保留旧节点的 nodePosition/theta，避免后续更新把已规划好的角度覆盖掉。
    /// 但如果 updateNodes[0] 带 actions，则保留新的 actions，避免动作丢失。
    /// </summary>
    private static VdaOrderNodeModel MergeConnectNode(
        VdaOrderNodeModel oldNode,
        VdaOrderNodeModel updateNode)
    {
        if (updateNode.actions is { Count: > 0 })
        {
            oldNode.actions = updateNode.actions;
        }

        if (!string.IsNullOrWhiteSpace(updateNode.nodeDescription))
        {
            oldNode.nodeDescription = updateNode.nodeDescription;
        }

        // 衔接节点属于旧的已释放路线；保留其已接受的原始 theta（包括未指定）。
        // 后续更新不得覆盖正在执行或已执行的车头旋转目标。
        oldNode.released = oldNode.released || updateNode.released;

        return oldNode;
    }

    /// <summary>
    /// 按周期推进AGV路线。
    /// 每次按传入的时间步推进，路线和升降共用单车锁。
    /// </summary>
    public void StepAgvRoute(AgvModel? agv, double deltaSeconds)
    {
        if (agv != null && StepAgv(agv, deltaSeconds, false))
        {
            NotifyAgvStateUpdated();
        }
    }

    internal bool HasSimulationWork(AgvModel agv)
    {
        return agv.RouteRuntime != null || _liftActionQueues.TryGetValue(agv, out _);
    }

    internal bool StepOnlineAgv(AgvModel agv, double deltaSeconds)
    {
        return StepAgv(agv, deltaSeconds, true);
    }

    private bool StepAgv(AgvModel agv, double deltaSeconds, bool requireOnline)
    {
        if (deltaSeconds <= 0 || double.IsNaN(deltaSeconds))
        {
            return false;
        }

        deltaSeconds = Math.Min(deltaSeconds, MaxDeltaSeconds);

        lock (agv.SimulationStateLock)
        {
            if (requireOnline && (agv.IsRemovedFromStore || agv.OnlineStatus != 1))
            {
                return false;
            }

            SetMotion(agv);

            if (agv.VdaPaused)
            {
                var wasRunning = agv.RunStatus != 0;
                agv.RunStatus = 0;
                return wasRunning;
            }

            // 升降保持原有动作顺序，完成后下一轮才恢复路线。行驶和转向共用本轮剩余时间。
            if (_liftActionQueues.TryGetValue(agv, out var currentLiftActions))
            {
                return StepAgvLiftActions(agv, currentLiftActions, deltaSeconds);
            }

            var changed = false;
            for (var transition = 0; deltaSeconds > 0 && transition < MaxTransitionsPerStep; transition++)
            {
                if (!StepAgvRouteCore(agv, ref deltaSeconds))
                {
                    return changed;
                }

                changed = true;
                if (deltaSeconds > 0 && _liftActionQueues.TryGetValue(agv, out var nextLiftActions))
                {
                    SetMotion(agv);
                    StepAgvLiftActions(agv, nextLiftActions, deltaSeconds);
                    return true;
                }
            }

            return changed;
        }
    }

    /// <summary>
    /// 单次推进AGV路线。
    /// </summary>
    private bool StepAgvRouteCore(AgvModel agv, ref double deltaSeconds)
    {
        var runtime = agv.RouteRuntime;

        if (runtime == null)
        {
            return false;
        }

        if (runtime.OrderId != agv.CurrentOrderId ||
            runtime.OrderUpdateId != agv.CurrentOrderUpdateId)
        {
            agv.RouteRuntime = null;
            agv.RunStatus = 0;

            return true;
        }

        if (runtime.IsCompleted)
        {
            agv.RouteRuntime = null;
            agv.RunStatus = 2;

            return true;
        }

        if (agv.VdaPaused)
        {
            if (agv.RunStatus == 0)
            {
                return false;
            }

            agv.RunStatus = 0;

            return true;
        }

        if (runtime.IsRotating)
        {
            StepAgvRotate(agv, runtime, ref deltaSeconds);

            return true;
        }

        if (runtime.TargetNodeIndex < 0 ||
            runtime.TargetNodeIndex >= runtime.Nodes.Count)
        {
            runtime.IsCompleted = true;
            agv.RouteRuntime = null;
            agv.RunStatus = 2;

            return true;
        }

        var targetNode = runtime.Nodes[runtime.TargetNodeIndex];

        var currentEdge = GetCurrentEdge(runtime, targetNode);
        if (currentEdge == null && NodeMotion.TryGetValue(targetNode, out _))
        {
            // 真实 Order 的已释放节点没有对应已释放边时，等待更新，不越过未释放路线。
            var wasRunning = agv.RunStatus != 0;
            agv.RunStatus = 0;
            SetMotion(agv);
            deltaSeconds = 0;
            return wasRunning;
        }

        // HX/RCS 当前路线协议：车头姿态由已释放节点的 nodePosition.theta 决定。
        // edge.orientation 仍按原始 JSON 解析，但不再额外作为车头旋转目标。
        // 行驶方向由 XY 路径决定，不等于车头方向（倒车/横移亦不能据此改变车头）。
        // 进入下一条边时保持已经在上一个节点完成的车头姿态。

        if (TryApplyCurrentEdgeActions(agv, runtime, targetNode, currentEdge))
        {
            return true;
        }

        var targetX = GetNodeX(targetNode);

        var targetY = GetNodeY(targetNode);

        var dx = targetX - agv.X;

        var dy = targetY - agv.Y;

        var distance = Math.Sqrt(dx * dx + dy * dy);

        var speed = GetMoveSpeed(agv, currentEdge);

        var moveDistance = speed * deltaSeconds;

        // 0 是有效限速，不得用默认速度覆盖；零距离边仍可执行动作。
        if (distance > PositionEpsilon && speed <= 0)
        {
            var wasRunning = agv.RunStatus != 0;
            agv.RunStatus = 0;
            SetMotion(agv);
            deltaSeconds = 0;
            return wasRunning;
        }

        if (double.IsNaN(distance) ||
            double.IsInfinity(distance) ||
            double.IsNaN(moveDistance) ||
            double.IsInfinity(moveDistance))
        {
            agv.RouteRuntime = null;
            agv.RunStatus = 0;

            return true;
        }

        if (distance <= PositionEpsilon || distance <= moveDistance)
        {
            if (distance > PositionEpsilon && speed > 0)
            {
                SetMotion(agv, speed * dx / distance, speed * dy / distance);
                deltaSeconds = Math.Max(0, deltaSeconds - distance / speed);
            }

            // 坐标到点后，先更新点位信息，避免“坐标到了但PositionID还停在上一个点”。
            // 注意：这里先不执行节点动作，节点动作要等车体 theta 在该点旋转完成后再执行。
            ApplyReachedNode(agv, targetNode, false, false);

            if (TryStartRotateAfterArrive(agv, runtime, targetNode))
            {
                return true;
            }

            CompleteReachedTargetNode(agv, runtime, targetNode, distance > PositionEpsilon);

            return true;
        }

        var ratio = moveDistance / distance;

        SetMotion(agv, speed * dx / distance, speed * dy / distance);

        agv.X += dx * ratio;

        agv.Y += dy * ratio;

        agv.RunStatus = 1;

        deltaSeconds = 0;
        return true;
    }

    /// <summary>
    /// 执行当前目标节点前一条边上的动作。
    /// 例如 240 -> 240、110 -> 110 的 rotateLoad 零长度边动作。
    /// rotateLoad 本身不修改 AGV.Angle；托盘相对角度由AgvModel.TurntableTheta自动反算。
    /// 零长度 rotateLoad 边先按目标节点 theta 完成车头旋转，再执行托盘动作。
    /// </summary>
    private bool TryApplyCurrentEdgeActions(
        AgvModel agv,
        AgvRouteRuntimeModel runtime,
        VdaOrderNodeModel targetNode,
        VdaOrderEdgeModel? edge)
    {
        if (edge == null)
        {
            return false;
        }

        if (edge.actions == null || edge.actions.Count == 0)
        {
            return false;
        }

        if (runtime.FinishedEdgeActionSequenceIds.Contains(edge.sequenceId))
        {
            return false;
        }

        var isZeroLengthEdge = IsZeroLengthEdge(agv, edge, targetNode);

        // HX/RCS 的重复地标零长度边可能同时承担两个职责：
        // 1. 目标节点 nodePosition.theta 指定车头在该地标处的最终朝向；
        // 2. 边上的 rotateLoad 指定托盘相对车体的角度。
        // 必须先完成车头旋转，再根据最终车头角度应用 rotateLoad，
        // 否则托盘绝对角度会按旋转前的车头角度计算。
        // 这里暂不标记边动作完成，待 StepAgvRotate 完成后再真正执行边动作。
        if (isZeroLengthEdge && HasRotateLoadAction(edge) &&
            TryStartRotateAfterArrive(agv, runtime, targetNode, RotateMode.EdgeAction))
        {
            return true;
        }

        if (!runtime.FinishedEdgeActionSequenceIds.Add(edge.sequenceId))
        {
            return false;
        }

        ApplyEdgeActions(agv, edge);

        if (!ReferenceEquals(agv.RouteRuntime, runtime))
        {
            return true;
        }

        if (isZeroLengthEdge)
        {
            if (TryStartRotateAfterArrive(agv, runtime, targetNode))
            {
                return true;
            }

            CompleteReachedTargetNode(agv, runtime, targetNode);
        }

        return true;
    }

    /// <summary>
    /// 应用边动作。
    /// 当前仿真器将边动作按立即完成处理，避免RCS一直等待动作完成。
    /// rotateLoad 在这里只更新托盘姿态并标记完成，不修改 AGV.Angle。
    /// </summary>
    private void ApplyEdgeActions(
        AgvModel agv,
        VdaOrderEdgeModel edge)
    {
        var actions = ToAgvActions(edge.actions);

        agv.actions = actions;

        ApplyActions(agv, actions);
    }

    /// <summary>
    /// 判断是否为零长度边。
    /// 例如 240 -> 240、110 -> 110 的 rotateLoad 动作边。
    /// </summary>
    private static bool IsZeroLengthEdge(
        AgvModel agv,
        VdaOrderEdgeModel edge,
        VdaOrderNodeModel targetNode)
    {
        var dx = GetNodeX(targetNode) - agv.X;
        var dy = GetNodeY(targetNode) - agv.Y;
        return dx * dx + dy * dy <= ReachTolerance * ReachTolerance &&
               (edge.length <= ReachTolerance ||
                string.Equals(edge.startNodeId, edge.endNodeId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 判断边上是否包含 rotateLoad 动作。
    /// </summary>
    private static bool HasRotateLoadAction(VdaOrderEdgeModel edge)
    {
        if (edge.actions == null || edge.actions.Count == 0)
        {
            return false;
        }

        return edge.actions.Any(x =>
            string.Equals(x.actionType, "rotateLoad", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 获取当前目标节点对应的前一条边。
    /// 优先按 sequenceId 匹配，避免两个相同 nodeId 时匹配错边。
    /// </summary>
    private static VdaOrderEdgeModel? GetCurrentEdge(
        AgvRouteRuntimeModel runtime,
        VdaOrderNodeModel targetNode)
    {
        var sequenceId = targetNode.sequenceId - 1;
        if (runtime.EdgesAreSorted)
        {
            var index = runtime.GetFirstEdgeIndex(sequenceId);
            if (index < runtime.RouteEdges.Count && runtime.RouteEdges[index].sequenceId == sequenceId)
            {
                return runtime.RouteEdges[index];
            }

            return null; // 不使用重复 nodeId 猜测边。
        }

        foreach (var edge in runtime.RouteEdges)
        {
            if (edge.sequenceId == sequenceId)
            {
                return edge;
            }
        }

        return null; // sequenceId 不匹配时不套用其他边的限速或角度。
    }

    /// <summary>人工升降：直接模拟机构最终状态，不生成 RCS 动作回执。</summary>
    internal bool TrySetManualLift(AgvModel agv, bool raised, out string reason)
    {
        lock (agv.SimulationStateLock)
        {
            if (agv.IsRemovedFromStore)
            {
                reason = "车辆已删除。";
                return false;
            }

            if (agv.StopButtonStatus != 0 || agv.AlarmCode != 0)
            {
                reason = "请先解除急停或清除故障。";
                return false;
            }

            if (_liftActionQueues.TryGetValue(agv, out _))
            {
                reason = "当前有未完成的订单升降动作，请先完成或停止订单。";
                return false;
            }

            if (!agv.VdaPaused && (agv.RunStatus == 1 || agv.RouteRuntime is { IsCompleted: false }))
            {
                reason = "请先暂停车辆，再手动举升或下降。";
                return false;
            }

            // 使用项目中 tine_up/tine_down 默认高度约定；不改变暂停和路线。
            SetLiftFinalState(agv, raised ? 0.01 : 0.0);
            reason = string.Empty;
            return true;
        }
    }

    private static void SetLiftFinalState(AgvModel agv, double height)
    {
        agv.LiftHeight = height;
        agv.LoadStatus = agv.LiftStatus == 1 ? LoadedStatus : EmptyLoadStatus;
    }

    /// <summary>人工停止订单，复用取消订单的内部逻辑，不伪造协议动作。</summary>
    internal bool TryStopManualOrder(AgvModel agv, out string reason)
    {
        lock (agv.SimulationStateLock)
        {
            if (agv.IsRemovedFromStore)
            {
                reason = "车辆已删除。";
                return false;
            }

            if (!(agv.RouteRuntime is { IsCompleted: false }) &&
                !_liftActionQueues.TryGetValue(agv, out _) &&
                !agv.actionStates.Any(state =>
                    !string.Equals(state.actionStatus, "FINISHED", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(state.actionStatus, "FAILED", StringComparison.OrdinalIgnoreCase)))
            {
                reason = "当前没有正在执行的订单。";
                return false;
            }

            FailOutstandingOrderActions(agv);
            CancelActiveOrder(agv);
            reason = string.Empty;
            return true;
        }
    }

    private static void ClearReplacedOrderActions(AgvModel agv, bool newOrder)
    {
        agv.InstantActions.Initialize(agv);
        // 同订单重建时保留终态（续单去重仍有效），只移除被替换的未完成订单动作。
        if (agv.actionStates.RemoveAll(state => state == null ||
                                                (!agv.InstantActions.IsInstant(state.actionId) &&
                                                 (newOrder || !InstantActionHistory.IsTerminal(state)))) != 0)
            agv.ActionStateRevision++;
    }

    private static void FailOutstandingOrderActions(AgvModel agv)
    {
        foreach (var actionState in agv.actionStates)
        {
            if (!string.Equals(actionState.actionStatus, "FINISHED", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(actionState.actionStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                agv.ActionStateRevision++;
                actionState.actionStatus = "FAILED";
                actionState.resultDescription = "订单取消，动作已终止";
            }
        }
    }

    private void CancelActiveOrder(AgvModel agv)
    {
        _liftActionQueues.Remove(agv);
        if (agv.RouteRuntime != null)
            _pendingStraightSegments.Remove(agv.RouteRuntime);
        agv.RouteRuntime = null;
        // 保留最后订单标识、已取消动作的 FAILED 状态及原暂停标志。
        agv.actions = [];
        SetMotion(agv);
        agv.RunStatus = 0;
    }

    /// <summary>
    /// 应用VDA5050即时动作。
    /// </summary>
    public void ApplyInstantActions(AgvModel? agv, List<AgvActionModel>? actions)
    {
        if (agv == null)
        {
            return;
        }

        if (actions == null || actions.Count == 0)
        {
            return;
        }

        var needNotify = false;

        lock (agv.SimulationStateLock)
        {
            agv.InstantActions.Initialize(agv);
            agv.VdaErrors.RemoveAll(error => error != null &&
                                             string.Equals(error.errorType, "noOrderToCancel",
                                                 StringComparison.OrdinalIgnoreCase));

            foreach (var action in actions)
            {
                if (action == null)
                {
                    continue;
                }

                // 协议要求非空 actionId；无ID无法可靠回执和去重，不执行无效动作。
                if (string.IsNullOrWhiteSpace(action.actionId)) continue;
                if (agv.InstantActions.TryReplay(agv, action.actionId))
                {
                    needNotify = true;
                    continue;
                }

                agv.InstantActions.Register(action.actionId);
                agv.actions ??= [];
                agv.actions.Add(action);

                if (string.Equals(action.actionType, "cancelOrder", StringComparison.OrdinalIgnoreCase))
                {
                    // 已完成的订单仍保留 orderId，但不表示还有正在执行的订单。
                    // 只有存在活动路线或尚未结束的订单动作，才允许取消。
                    var hasActiveRoute = agv.RouteRuntime is { IsCompleted: false };

                    var hasRunningActions = agv.actionStates.Any(state =>
                        !string.Equals(state.actionStatus, "FINISHED", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(state.actionStatus, "FAILED", StringComparison.OrdinalIgnoreCase));

                    if (!hasActiveRoute && !hasRunningActions && !_liftActionQueues.TryGetValue(agv, out _))
                    {
                        // HX兼容：目标已经满足，无订单取消视为幂等成功，不改变暂停/载货/位置。
                        UpsertActionState(agv, action, "FINISHED", "当前无执行中的订单，无需取消");
                        needNotify = true;
                        continue;
                    }

                    // 未执行完的订单动作需要作为取消结果上报 FAILED，不能直接丢失。
                    FailOutstandingOrderActions(agv);

                    ApplySimpleAction(agv, action);

                    UpsertActionState(agv, action, "FINISHED", BuildActionResultDescription(action));

                    needNotify = true;
                    continue;
                }

                if (IsLiftAction(action))
                {
                    EnqueueLiftAction(agv, action);

                    needNotify = true;

                    continue;
                }

                ApplySimpleAction(agv, action);

                UpsertActionState(
                    agv,
                    action,
                    "FINISHED",
                    BuildActionResultDescription(action));

                needNotify = true;
            }
        }

        if (needNotify)
        {
            NotifyAgvStateUpdated();
        }
    }

    /// <summary>
    /// 应用节点动作。
    /// 升降动作按仿真周期执行，其余动作立即处理。
    /// </summary>
    private void ApplyNodeActions(
        AgvModel agv,
        VdaOrderNodeModel node,
        bool onlyNewActions = false)
    {
        var actions = ToAgvActions(node.actions);
        if (onlyNewActions)
        {
            actions.RemoveAll(action => !string.IsNullOrWhiteSpace(action.actionId) &&
                                        agv.actionStates.Any(state => string.Equals(state.actionId, action.actionId,
                                            StringComparison.OrdinalIgnoreCase)));
        }

        if (actions.Count <= 0)
        {
            return;
        }

        agv.actions = actions;

        ApplyActions(agv, actions);
    }

    /// <summary>
    /// 应用简单动作。
    /// pause/resume/cancelOrder 会影响仿真状态。
    /// </summary>
    private void ApplySimpleAction(AgvModel agv, AgvActionModel action)
    {
        var actionType = action.actionType ?? string.Empty;

        if (actionType.Equals("pause", StringComparison.OrdinalIgnoreCase) ||
            actionType.Equals("startPause", StringComparison.OrdinalIgnoreCase))
        {
            agv.VdaPaused = true;
            SetMotion(agv);
            agv.RunStatus = 0;
        }
        else if (actionType.Equals("resume", StringComparison.OrdinalIgnoreCase) ||
                 actionType.Equals("stopPause", StringComparison.OrdinalIgnoreCase))
        {
            agv.VdaPaused = false;
        }
        else if (actionType.Equals("cancelOrder", StringComparison.OrdinalIgnoreCase))
        {
            CancelActiveOrder(agv);
        }
        else if (IsRotateLoadAction(action))
        {
            var theta = GetActionParameterDoubleValue(action, "theta");

            // rotateLoad 的 theta 在当前项目中按“托盘相对车体角度”理解。
            // 例如车头180°时 rotateLoad theta=-90°，表示托盘在地图中的绝对姿态仍保持90°。
            // 因此：PalletWorldAngle = BodyAngle + TurntableRelativeAngle。
            // 注意：这里只更新托盘地图绝对姿态，不修改AGV车头角度。
            if (theta.HasValue)
            {
                var relativeTurntableAngleDegree = VdaAngleHelper.VdaThetaToDegree(theta.Value);

                agv.SetPalletWorldAngleDegree(agv.Angle + relativeTurntableAngleDegree);
            }
        }
    }

    /// <summary>
    /// 到达目标点后，如果目标点有指定角度，则进入到点后旋转过程。
    /// 原始订单未提供 theta 时不强制调整角度。
    /// </summary>
    private bool TryStartRotateAfterArrive(
        AgvModel agv,
        AgvRouteRuntimeModel runtime,
        VdaOrderNodeModel targetNode,
        RotateMode rotateMode = RotateMode.AfterArrive)
    {
        // HX/RCS 协议中，每个已释放节点的 nodePosition.theta 都是车头目标角度。
        // 即使前后两个节点 nodeId 相同、坐标相同，也不能因此跳过 theta。
        var angleDegree = GetNodeAngleDegree(targetNode);

        if (!angleDegree.HasValue)
        {
            return false;
        }

        var targetAngle = AgvTurnHelper.NormalizeAngleDegree(angleDegree.Value);
        if (double.IsNaN(targetAngle))
        {
            return false;
        }

        var turnDecision = CalculateFreeTurn(agv.Angle, targetAngle);

        if (turnDecision.Direction == AgvTurnHelper.TurnDirection.NoTurn ||
            turnDecision.RotationAngle <= RotateToleranceDegree)
        {
            agv.SetBodyAngleDegree(targetAngle);
            return false;
        }

        SetMotion(agv);
        runtime.IsRotating = true;
        runtime.RotatingNode = targetNode;
        runtime.RotateTargetAngleDegree = targetAngle;
        runtime.RotateMode = rotateMode;
        runtime.RotateDirection = turnDecision.Direction;

        agv.RunStatus = 1;
        return true;
    }

    /// <summary>
    /// 自由计算旋转方向。
    /// 不使用 AgvTurnHelper.CalculateTurn 的业务限制。
    /// 用于 node.theta 到点后强制调整车体角度。
    /// LeftTurn = 角度增加。
    /// RightTurn = 角度减少。
    /// </summary>
    private static double GetSignedTurnDifference(double currentAngleDegree, double targetAngleDegree)
    {
        if (!IsFiniteNumber(currentAngleDegree) || !IsFiniteNumber(targetAngleDegree))
        {
            return double.NaN;
        }

        // 先分别取模，兼容 -180~180 / 0~360 两种角度表示。
        var difference = ((targetAngleDegree % 360.0 - currentAngleDegree % 360.0) % 360.0 + 360.0) % 360.0;
        return difference > 180.0 ? difference - 360.0 : difference;
    }

    private static (AgvTurnHelper.TurnDirection Direction, double RotationAngle) CalculateFreeTurn(
        double currentAngleDegree,
        double targetAngleDegree)
    {
        var difference = GetSignedTurnDifference(currentAngleDegree, targetAngleDegree);
        if (!IsFiniteNumber(difference) || Math.Abs(difference) <= RotateToleranceDegree)
        {
            return (AgvTurnHelper.TurnDirection.NoTurn, 0);
        }

        return (difference > 0 ? AgvTurnHelper.TurnDirection.LeftTurn : AgvTurnHelper.TurnDirection.RightTurn,
            Math.Abs(difference));
    }

    /// <summary>
    /// 按周期推进AGV原地旋转。
    /// 注意：这里不直接 NotifyAgvStateUpdated，通知由外层 StepAgvRoute 在 lock 外统一触发。
    /// </summary>
    private void StepAgvRotate(
        AgvModel agv,
        AgvRouteRuntimeModel runtime,
        ref double deltaSeconds)
    {
        var rotateFinished = RotateAgvToAngle(
            agv,
            runtime.RotateTargetAngleDegree,
            runtime.RotateDirection,
            ref deltaSeconds);

        agv.RunStatus = 1;

        if (!rotateFinished)
        {
            return;
        }

        var completedRotateMode = runtime.RotateMode;
        var reachedNode = completedRotateMode == RotateMode.AfterArrive ||
                          completedRotateMode == RotateMode.EdgeAction
            ? runtime.RotatingNode
            : null;

        runtime.IsRotating = false;
        runtime.RotatingNode = null;
        runtime.RotateMode = RotateMode.None;
        runtime.RotateDirection = AgvTurnHelper.TurnDirection.NoTurn;

        if (reachedNode != null && completedRotateMode == RotateMode.EdgeAction)
        {
            // 零长度 rotateLoad 边在车头到达 node.theta 后执行，确保托盘角度
            // 是相对于最终车头姿态计算，而不是旋转前的旧姿态。
            var edge = GetCurrentEdge(runtime, reachedNode);
            if (edge != null && runtime.FinishedEdgeActionSequenceIds.Add(edge.sequenceId))
            {
                ApplyEdgeActions(agv, edge);

                if (!ReferenceEquals(agv.RouteRuntime, runtime))
                {
                    return;
                }
            }
        }

        if (reachedNode != null)
        {
            CompleteReachedTargetNode(agv, runtime, reachedNode);
        }
    }

    /// <summary>
    /// 按指定方向将AGV旋转到目标角度。
    /// 返回true表示旋转完成。
    /// </summary>
    private static bool RotateAgvToAngle(
        AgvModel agv,
        double targetAngleDegree,
        AgvTurnHelper.TurnDirection direction,
        ref double deltaSeconds)
    {
        var currentAngle = agv.Angle;
        var targetAngle = AgvTurnHelper.NormalizeAngleDegree(targetAngleDegree);
        var difference = GetSignedTurnDifference(currentAngle, targetAngle);

        if (!IsFiniteNumber(targetAngle))
        {
            SetMotion(agv);
            return true;
        }

        if (!IsFiniteNumber(difference) || Math.Abs(difference) <= RotateToleranceDegree)
        {
            agv.SetBodyAngleDegree(targetAngle);
            SetMotion(agv);
            return true;
        }

        // 恰好180°时沿用已选方向，避免浮点数边界使旋转方向来回变化。
        if (Math.Abs(Math.Abs(difference) - 180.0) <= PositionEpsilon)
        {
            difference = direction == AgvTurnHelper.TurnDirection.RightTurn ? -180.0 : 180.0;
        }

        var rotateSpeed = DefaultRotateSpeedDegreePerSecond * SimulationRotateSpeedScale;
        if (rotateSpeed <= 0 || !IsFiniteNumber(rotateSpeed))
        {
            SetMotion(agv);
            deltaSeconds = 0;
            return false;
        }

        // 每一步最多转剩余角度，绝不越过目标后再反向补偿。
        var remainAngle = Math.Abs(difference);
        var angleStep = Math.Min(remainAngle, rotateSpeed * deltaSeconds);
        if (angleStep >= remainAngle)
        {
            agv.SetBodyAngleDegree(targetAngle);
            deltaSeconds = Math.Max(0, deltaSeconds - remainAngle / rotateSpeed);
            SetMotion(agv);
            return true;
        }

        var sign = difference > 0 ? 1.0 : -1.0;
        SetMotion(agv, omega: sign * rotateSpeed * Math.PI / 180.0);
        agv.SetBodyAngleDegree(AgvTurnHelper.NormalizeAngleDegree(currentAngle + sign * angleStep));
        deltaSeconds = 0;
        return false;
    }

    /// <summary>
    /// 实现目标节点到达。
    /// </summary>
    private void CompleteReachedTargetNode(
        AgvModel agv,
        AgvRouteRuntimeModel runtime,
        VdaOrderNodeModel targetNode,
        bool wasDriving = false,
        bool onlyNewNodeActions = false)
    {
        if (agv.LastNodeSequenceId != targetNode.sequenceId)
        {
            ApplyReachedNode(agv, targetNode, false, false);
        }

        // 节点动作必须在“到达节点 + 车体姿态旋转完成”之后执行。
        // 否则 rotateLoad 会基于旧车头角度计算托盘角度，或者被空重复节点清掉。
        ApplyNodeActions(agv, targetNode, onlyNewNodeActions);

        if (!ReferenceEquals(agv.RouteRuntime, runtime))
        {
            return;
        }

        runtime.TargetNodeIndex++;

        if (runtime.TargetNodeIndex >= runtime.Nodes.Count)
        {
            runtime.IsCompleted = true;

            // 同一车锁内切换已放行的后续段，不经过 null runtime / 停止状态。
            if (TryContinueStraightSegment(agv, runtime))
            {
                return;
            }

            FreezeDiagnosticService.WriteRateLimited(
                $"HX_SEGMENT_END_{agv.DeviceID}",
                $"AGV[{agv.DeviceID}] 路线段结束：order={runtime.OrderId} update={runtime.OrderUpdateId} " +
                $"node={targetNode.nodeId}，无可连续执行的缓存段。");
            agv.RouteRuntime = null;
            SetMotion(agv);

            if (!agv.VdaPaused)
            {
                // 末节点仍有升降动作时不能提前报告整车停止。
                agv.RunStatus = _liftActionQueues.TryGetValue(agv, out _) ? 1 : 2;
            }
        }
        else if (wasDriving && !agv.VdaPaused && !_liftActionQueues.TryGetValue(agv, out _))
        {
            agv.RunStatus = 1;
        }
    }

    /// <summary>
    /// 应用已经到达的节点。
    /// </summary>
    private void ApplyReachedNode(
        AgvModel agv,
        VdaOrderNodeModel node,
        bool applyAngle = true,
        bool applyActions = true)
    {
        if (int.TryParse(node.nodeId, out var positionId))
        {
            agv.PositionID = positionId;
        }

        agv.LastNodeSequenceId = node.sequenceId;

        agv.X = GetNodeX(node);

        agv.Y = GetNodeY(node);

        if (applyAngle && GetNodeAngleDegree(node) is double angleDegree)
        {
            if (!double.IsNaN(angleDegree) && !double.IsInfinity(angleDegree))
            {
                agv.SetBodyAngleDegree(angleDegree);
            }
        }

        if (applyActions)
        {
            ApplyNodeActions(agv, node);
        }
    }

    /// <summary>
    /// 构建动作执行结果描述。
    /// </summary>
    private static string BuildActionResultDescription(AgvActionModel action)
    {
        var actionType = action.actionType;

        if (actionType.Equals("pause", StringComparison.OrdinalIgnoreCase) ||
            actionType.Equals("startPause", StringComparison.OrdinalIgnoreCase))
        {
            return "暂停完成";
        }

        if (actionType.Equals("resume", StringComparison.OrdinalIgnoreCase) ||
            actionType.Equals("stopPause", StringComparison.OrdinalIgnoreCase))
        {
            return "恢复完成";
        }

        if (actionType.Equals("cancelOrder", StringComparison.OrdinalIgnoreCase))
        {
            return "取消订单完成";
        }

        if (actionType.Equals("rotateLoad", StringComparison.OrdinalIgnoreCase))
        {
            return "动作执行完成，托盘绝对姿态保持不变";
        }

        return "动作执行完成";
    }

    /// <summary>
    /// 应用一组动作。
    /// 货叉/托举动作按仿真周期推进，其它简单动作立即完成。
    /// </summary>
    private void ApplyActions(AgvModel agv, List<AgvActionModel> actions)
    {
        if (actions == null || actions.Count <= 0)
        {
            return;
        }

        // 注意：这里不能 Clear actionStates。
        // 当前订单的动作状态保留至新订单；即时动作由独立回执生命周期清理。
        foreach (var action in actions)
        {
            if (action == null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(action.actionId) && agv.actionStates.Any(state => state != null &&
                    string.Equals(state.actionId, action.actionId, StringComparison.OrdinalIgnoreCase)))
                continue; // 同一订单内重复actionId不重新执行。

            if (IsLiftAction(action))
            {
                EnqueueLiftAction(agv, action);

                continue;
            }

            ApplySimpleAction(agv, action);

            UpsertActionState(
                agv,
                action,
                "FINISHED",
                BuildActionResultDescription(action));
        }
    }

    /// <summary>
    /// 同一台 AGV 按收到的顺序执行升降动作。
    /// </summary>
    private void EnqueueLiftAction(
        AgvModel agv,
        AgvActionModel action,
        double? targetHeight = null,
        string? singleNodeId = null)
    {
        if (!string.IsNullOrWhiteSpace(action.actionId) && agv.actionStates.Any(state =>
                string.Equals(state.actionId, action.actionId, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var liftHeight = targetHeight ?? GetLiftTargetHeight(action);
        var queue = _liftActionQueues.GetValue(agv, _ => new Queue<LiftActionRuntimeModel>());
        var status = queue.Count == 0 ? "INITIALIZING" : "WAITING";

        queue.Enqueue(new LiftActionRuntimeModel
        {
            Action = action,
            SingleNodeId = singleNodeId,
            TargetHeight = liftHeight
        });

        UpsertActionState(agv, action, status, string.Empty);
        if (!agv.VdaPaused)
        {
            agv.RunStatus = 1;
        }
    }

    /// <summary>
    /// 按周期推进托举/货叉动作。
    /// </summary>
    private bool StepAgvLiftActions(AgvModel agv, Queue<LiftActionRuntimeModel> queue, double deltaSeconds)
    {
        var runtime = queue.Peek();
        var previousStatus = GetLiftActionProgressStatus(runtime.ElapsedSeconds);
        runtime.ElapsedSeconds += deltaSeconds;

        if (runtime.ElapsedSeconds >= DefaultLiftActionDurationSeconds)
        {
            // 同一次状态更新应用最终高度和载货状态，再回报动作完成。
            SetLiftFinalState(agv, runtime.TargetHeight);
            UpsertActionState(agv, runtime.Action, "FINISHED", string.Empty);

            queue.Dequeue();
            if (queue.Count == 0)
            {
                _liftActionQueues.Remove(agv);
            }
            else
            {
                UpsertActionState(agv, queue.Peek().Action, "INITIALIZING", string.Empty);
            }
        }
        else
        {
            var currentStatus = GetLiftActionProgressStatus(runtime.ElapsedSeconds);
            if (currentStatus == previousStatus && agv.RunStatus == 1)
            {
                return false;
            }

            UpsertActionState(agv, runtime.Action, currentStatus, string.Empty);
        }

        // 升降完成后有后续路线则下一轮恢复行驶；无后续动作和路线才停止。
        agv.RunStatus = agv.VdaPaused ? 0 : (queue.Count > 0 || agv.RouteRuntime is { IsCompleted: false } ? 1 : 2);
        return true;
    }

    private static string GetLiftActionProgressStatus(double elapsedSeconds)
    {
        return elapsedSeconds < LiftActionInitializingSeconds ? "INITIALIZING" : "RUNNING";
    }

    /// <summary>
    /// 更新或插入动作状态。
    /// </summary>
    private static void UpsertActionState(
        AgvModel agv,
        AgvActionModel action,
        string actionStatus,
        string? resultDescription)
    {
        var actionId = action.actionId ?? string.Empty;

        var actionState = agv.actionStates.FirstOrDefault(x =>
            string.Equals(x.actionId, actionId, StringComparison.OrdinalIgnoreCase));

        if (actionState == null || actionState.actionType != action.actionType ||
            actionState.actionDescription != (action.actionDescription ?? string.Empty) ||
            actionState.actionStatus != actionStatus ||
            actionState.resultDescription != (resultDescription ?? string.Empty))
            agv.ActionStateRevision++;

        if (actionState == null)
        {
            actionState = new AgvActionStateModel
            {
                actionId = actionId,
                actionType = action.actionType,
                actionDescription = action.actionDescription ?? string.Empty
            };

            agv.actionStates.Add(actionState);
        }

        actionState.actionType = action.actionType;
        actionState.actionDescription = action.actionDescription ?? string.Empty;
        actionState.actionStatus = actionStatus;
        actionState.resultDescription = resultDescription ?? string.Empty;
    }

    /// <summary>
    /// 判断是否为托盘/载具旋转动作。
    /// 当前项目中rotateLoad不直接改变车头角度，托盘相对角度由AgvModel按“托盘绝对姿态 - 车头角度”反算。
    /// </summary>
    private static bool IsRotateLoadAction(AgvActionModel action)
    {
        var actionType = action.actionType ?? string.Empty;

        return actionType.Equals("rotateLoad", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断是否为托举/货叉动作。
    /// </summary>
    private static bool IsLiftAction(AgvActionModel action)
    {
        var actionType = action.actionType ?? string.Empty;

        return actionType.Equals("tine_up", StringComparison.OrdinalIgnoreCase) ||
               actionType.Equals("fork_up", StringComparison.OrdinalIgnoreCase) ||
               actionType.Equals("lift", StringComparison.OrdinalIgnoreCase) ||
               IsLoweringAction(actionType);
    }

    private static bool IsLoweringAction(string? actionType)
    {
        return string.Equals(actionType, "tine_down", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(actionType, "fork_down", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(actionType, "lower", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 获取托举/货叉动作目标高度，单位：米。
    /// 按项目约定，height > 0 对应高位带载，height = 0 对应低位空载。
    /// tine_up 携带 height = 0 时也会到低位，回报仍使用订单里的动作名。
    /// </summary>
    private static double GetLiftTargetHeight(AgvActionModel action)
    {
        var height = GetActionParameterDoubleValue(action, "height");

        if (height.HasValue)
        {
            return Math.Max(0, height.Value);
        }

        return IsLoweringAction(action.actionType) ? 0.0 : 0.01;
    }

    /// <summary>
    /// 获取动作数值参数。
    /// </summary>
    private static double? GetActionParameterDoubleValue(
        AgvActionModel action,
        string key)
    {
        var value = GetActionParameterValue(action, key);

        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var result) &&
            (!double.IsNaN(result) && !double.IsInfinity(result)))
        {
            return result;
        }

        if (double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.CurrentCulture,
                out result) &&
            (!double.IsNaN(result) && !double.IsInfinity(result)))
        {
            return result;
        }

        return null;
    }

    /// <summary>
    /// 获取动作参数。
    /// </summary>
    private static string? GetActionParameterValue(
        AgvActionModel action,
        string key)
    {
        var parameter = action.actionParameters
            ?.FirstOrDefault(x => string.Equals(x?.key, key, StringComparison.OrdinalIgnoreCase));

        return parameter?.value?.ToString();
    }

    /// <summary>
    /// 获取AGV移动速度。
    /// 优先使用原始 Order.maxSpeed，仅在缺省时使用 AGV.Speed，再乘配置倍率。
    /// </summary>
    private static double GetMoveSpeed(AgvModel agv, VdaOrderEdgeModel? edge)
    {
        double speed;
        if (edge != null && EdgeMotion.TryGetValue(edge, out var data))
            speed = data.MaxSpeed ?? (agv.Speed > 0 ? agv.Speed : DefaultMoveSpeed);
        else
            speed = edge != null && edge.maxSpeed > 0 ? edge.maxSpeed : (agv.Speed > 0 ? agv.Speed : DefaultMoveSpeed);
        return IsFiniteNumber(speed) && speed >= 0 ? speed * SimulationMoveSpeedScale : 0;
    }

    /// <summary>
    /// 获取VDA订单节点X坐标。
    /// </summary>
    private static double GetNodeX(VdaOrderNodeModel node)
    {
        return node.nodePosition?.x ?? 0;
    }

    /// <summary>
    /// 获取VDA订单节点Y坐标。
    /// </summary>
    private static double GetNodeY(VdaOrderNodeModel node)
    {
        return node.nodePosition?.y ?? 0;
    }

    /// <summary>
    /// 获取VDA订单节点角度，返回角度制。
    /// VDA5050中的theta是弧度，这里转换成AGV内部使用的角度。
    /// </summary>
    private static double? GetNodeAngleDegree(VdaOrderNodeModel node)
    {
        if (NodeMotion.TryGetValue(node, out var data))
            return data.Theta.HasValue ? data.Theta.Value * 180.0 / Math.PI : null;
        return node.nodePosition?.theta * 180.0 / Math.PI;
    }

    /// <summary>
    /// 将VDA订单动作转换成AGV内部动作。
    /// </summary>
    private static List<AgvActionModel> ToAgvActions(List<VdaOrderActionModel>? actions)
    {
        if (actions == null || actions.Count == 0)
        {
            return [];
        }

        return
        [
            .. actions
                .Select(x => new AgvActionModel
                {
                    actionId = x.actionId,
                    actionType = x.actionType,
                    actionDescription = x.actionDescription,
                    blockingType = x.blockingType,
                    actionParameters = ToAgvActionParameters(x.actionParameters)
                })
        ];
    }

    /// <summary>
    /// 将VDA动作参数转换成AGV内部动作参数。
    /// </summary>
    private static List<AgvActionParameterModel> ToAgvActionParameters(List<VdaOrderActionParameterModel>? parameters)
    {
        if (parameters == null || parameters.Count == 0)
        {
            return [];
        }

        return
        [
            .. parameters
                .Select(x => new AgvActionParameterModel
                {
                    key = x.key,
                    value = x.value
                })
        ];
    }

    /// <summary>
    /// 角度归一化到 0 到 360。
    /// </summary>
    /// <summary>
    /// 通知AGV状态已经变化。
    /// </summary>
    private void NotifyAgvStateUpdated()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            _agvStoreService.NotifyAgvStateUpdated();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished ||
            Interlocked.CompareExchange(ref _orderUiNotifyPending, 1, 0) != 0) return;
        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                // 先释放标记；通知过程中有新订单时允许安排下一次刷新，避免漏通知。
                Interlocked.Exchange(ref _orderUiNotifyPending, 0);
                try
                {
                    _agvStoreService.NotifyAgvStateUpdated();
                }
                catch (Exception ex)
                {
                    FreezeDiagnosticService.WriteRateLimited("VDA_ORDER_UI", "AGV订单通知异常：" + ex);
                }
            }));
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _orderUiNotifyPending, 0);
            FreezeDiagnosticService.WriteRateLimited("VDA_ORDER_UI_QUEUE", "AGV订单通知入队异常：" + ex);
        }
    }

    /// <summary>
    /// 判断 AGV 是否在路线起点。
    /// </summary>
    private static bool IsAgvAtStartNode(AgvModel agv, VdaOrderNodeModel? startNode)
    {
        if (startNode == null)
        {
            return false;
        }

        var currentNodeId = agv.PositionID.ToString();

        return string.Equals(
            currentNodeId,
            startNode.nodeId,
            StringComparison.OrdinalIgnoreCase);
    }
}