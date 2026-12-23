using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Vda5050AgvSimulator.Models.Agv;

namespace Vda5050AgvSimulator.Services.Agv;

/// <summary>后台统计的只读快照，UI 不解析日志，不重复清空计数器。</summary>
internal static class AgvPerformanceMetrics
{
    // P95 使用原统计桶上界；1001 代表大于 1000ms，不是精确的 1001ms。
    internal sealed class SimulationRow
    {
        private readonly WeakReference<AgvModel> _agv;
        public AgvModel? Agv => _agv.TryGetTarget(out var agv) ? agv : null;
        public readonly int DeviceId, Pending;
        public readonly long MotionCount, CommandCount;
        public readonly int? IntervalP95, StepP95, CommandP95;

        public SimulationRow(AgvModel agv, int pending, long motionCount, long commandCount,
            int? intervalP95, int? stepP95, int? commandP95)
        {
            _agv = new WeakReference<AgvModel>(agv);
            DeviceId = agv.DeviceID;
            Pending = pending;
            MotionCount = motionCount;
            CommandCount = commandCount;
            IntervalP95 = intervalP95;
            StepP95 = stepP95;
            CommandP95 = commandP95;
        }
    }

    internal sealed class CommunicationRow
    {
        private readonly WeakReference<AgvModel> _agv;
        public AgvModel? Agv => _agv.TryGetTarget(out var agv) ? agv : null;
        public readonly int DeviceId;
        public readonly long State, Visualization, Critical, Overflow;
        public readonly double? CaptureMs, JsonMs, SendMs, CriticalWaitMs, CriticalMaxMs;

        public CommunicationRow(AgvModel agv, long state, long vis, long critical, long overflow,
            double? capture, double? json, double? send, double? wait, double? max)
        {
            _agv = new WeakReference<AgvModel>(agv);
            DeviceId = agv.DeviceID;
            State = state;
            Visualization = vis;
            Critical = critical;
            Overflow = overflow;
            CaptureMs = capture;
            JsonMs = json;
            SendMs = send;
            CriticalWaitMs = wait;
            CriticalMaxMs = max;
        }
    }

    internal sealed class Sample
    {
        public readonly DateTime Time = DateTime.Now;
        public readonly long Timestamp = Stopwatch.GetTimestamp();
        public readonly string Text;
        public readonly int Workers;
        public readonly long State, Visualization, Critical, Overflow, MotionCount, CommandCount;
        public readonly int? IntervalP95, StepP95, CommandP95;
        public readonly double? CaptureMs, JsonMs, SendMs, CriticalWaitMs, CriticalMaxMs;
        public readonly double WindowSeconds;
        public readonly IReadOnlyList<SimulationRow> SimulationRows;
        public readonly IReadOnlyList<CommunicationRow> CommunicationRows;

        internal Sample(string text, int workers = 0, long state = 0, long visualization = 0,
            long critical = 0, long overflow = 0, long motion = 0, long commands = 0,
            int? interval = null, int? step = null, int? command = null,
            double? capture = null, double? json = null, double? send = null, double? wait = null,
            double? max = null, double seconds = 0,
            SimulationRow[]? simulationRows = null, CommunicationRow[]? communicationRows = null)
        {
            Text = text;
            Workers = workers;
            State = state;
            Visualization = visualization;
            Critical = critical;
            Overflow = overflow;
            MotionCount = motion;
            CommandCount = commands;
            IntervalP95 = interval;
            StepP95 = step;
            CommandP95 = command;
            CaptureMs = capture;
            JsonMs = json;
            SendMs = send;
            CriticalWaitMs = wait;
            CriticalMaxMs = max;
            WindowSeconds = seconds;
            SimulationRows = Array.AsReadOnly(simulationRows ?? []);
            CommunicationRows = Array.AsReadOnly(communicationRows ?? []);
        }

        public double AgeSeconds => Math.Max(0, (Stopwatch.GetTimestamp() - Timestamp) / (double)Stopwatch.Frequency);
        public double? StateRate => WindowSeconds >= 1 ? State / WindowSeconds : null;
        public double? VisualizationRate => WindowSeconds >= 1 ? Visualization / WindowSeconds : null;
    }

    private static Sample? _simulation, _communication;
    public static Sample? Simulation => Volatile.Read(ref _simulation);
    public static Sample? Communication => Volatile.Read(ref _communication);
    public static void ResetSimulation() => Volatile.Write(ref _simulation, null);
    public static void ResetCommunication() => Volatile.Write(ref _communication, null);

    public static void PublishSimulation(string text, int workers, long motion, long commands,
        int? interval, int? step, int? command, SimulationRow[] rows) =>
        Volatile.Write(ref _simulation, new Sample(text, workers, motion: motion, commands: commands,
            interval: interval, step: step, command: command, simulationRows: rows));

    public static void PublishCommunication(string text, long state, long vis, long critical, long overflow,
        double? capture, double? json, double? send, double? wait, double? max, double seconds,
        CommunicationRow[] rows) =>
        Volatile.Write(ref _communication, new Sample(text, state: state, visualization: vis, critical: critical,
            overflow: overflow,
            capture: capture, json: json, send: send, wait: wait, max: max, seconds: seconds, communicationRows: rows));

    internal static string FormatP95(int? value) =>
        !value.HasValue ? "—" : value.Value > 1000 ? ">1000 ms" : $"≤{value.Value} ms";
}