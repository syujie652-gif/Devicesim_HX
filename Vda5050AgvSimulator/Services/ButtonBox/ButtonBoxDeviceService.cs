using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vda5050AgvSimulator.Models.ButtonBox;

namespace Vda5050AgvSimulator.Services.ButtonBox
{
    // Leegiot V2：按钮盒监听，RCS 主动接入。每台设备独立状态和异步 TCP 会话。
    public sealed class ButtonBoxDeviceService
    {
        private const string Version = "2";
        private const int StatusIntervalMs = 3000;
        private readonly object _gate = new object();
        private readonly bool[] _keys = new bool[6];
        private readonly Queue<string> _logs = new Queue<string>();
        private readonly HashSet<Session> _sessions = [];
        private readonly HashSet<Task> _sessionTasks = [];
        private readonly JObject _kls = new JObject(), _eos = new JObject(), _eis = new JObject();
        private TcpListener? _listener;
        private CancellationTokenSource? _stop;
        private Task? _loop;
        private bool _stopping;
        private int _color, _onMs, _offMs;
        private long _lampStart, _sent, _received, _logVersion;
        private TimeSpan _clockOffset;
        private string _lastError = "";
        public ButtonBoxModel Config { get; }

        public ButtonBoxDeviceService(ButtonBoxModel config)
        {
            config.Validate();
            Config = config;
        }

        private static long Now => Stopwatch.GetTimestamp();

        private static double Milliseconds(long start) => (Now - start) * 1000.0 / Stopwatch.Frequency;

        // 6 随机字节 -> 8 位 Base64URL，与 JS randomBytes(6) 等价。
        private static string MsgId()
        {
            var bytes = new byte[6];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
        }

        public void Start()
        {
            lock (_gate)
            {
                if (_stopping) throw new InvalidOperationException("设备正在停止，请稍后重试。");
                if (_listener != null) return;
                Config.Validate();
                var listener = new TcpListener(IPAddress.Parse(Config.IpAddress), Config.Port);
                try
                {
                    listener.ExclusiveAddressUse = true;
                    listener.Start(32);
                }
                catch (Exception ex)
                {
                    listener.Stop();
                    var socket = ex as SocketException;
                    var message = socket?.SocketErrorCode == SocketError.AddressNotAvailable
                        ? "监听 IP 不属于本机：" + Config.IpAddress + "。请先为网卡配置该 IP。"
                        : socket?.SocketErrorCode == SocketError.AddressAlreadyInUse
                            ? "监听端点已被占用：" + Config.IpAddress + ":" + Config.Port + "。请停止同端点的 JS 仿真或其他服务。"
                            : ex.Message;
                    _lastError = message;
                    LogLocked("ERR", message);
                    throw new InvalidOperationException(message, ex);
                }

                _lastError = "";
                Array.Clear(_keys, 0, _keys.Length);
                _color = _onMs = _offMs = 0;
                _kls.RemoveAll();
                _eos.RemoveAll();
                _eis.RemoveAll();
                _clockOffset = TimeSpan.Zero;
                var stop = new CancellationTokenSource();
                _stop = stop;
                _listener = listener;
                LogLocked("SYS",
                    "Leegiot V2 开始监听 " + Config.IpAddress + ":" + Config.Port + "，SN=" + Config.EffectiveSerialNumber);
                _loop = Task.Run(() => AcceptLoopAsync(listener, stop));
            }
        }

        public Task StopAsync()
        {
            lock (_gate)
            {
                if (_stop == null) return _loop ?? Task.CompletedTask;
                if (!_stopping)
                {
                    _stopping = true;
                    _stop.Cancel();
                    _listener?.Stop();
                    foreach (var session in _sessions) session.Close();
                }

                return _loop ?? Task.CompletedTask;
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationTokenSource stop)
        {
            var token = stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested)
                        {
                            client.Close();
                            break;
                        }

                        if (_sessions.Count >= 32)
                        {
                            client.Close();
                            LogLocked("WARN", "连接数达到 32，拒绝新会话");
                            continue;
                        }

                        Session session;
                        try
                        {
                            client.NoDelay = true;
                            session = new Session(client);
                        }
                        catch (Exception ex)
                        {
                            client.Close();
                            LogLocked("ERR", ex.Message);
                            continue;
                        }

                        _sessions.Add(session);
                        LogLocked("SYS", "RCS 客户端接入 " + session.RemoteEndpoint);
                        var task = Task.Run(() => RunSessionAsync(session, token));
                        _sessionTasks.Add(task);
                        _ = task.ContinueWith(t =>
                        {
                            lock (_gate) _sessionTasks.Remove(t);
                            if (t.IsFaulted) Error(t.Exception?.GetBaseException().Message ?? "会话异常");
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) Error("监听异常：" + ex.Message);
            }
            finally
            {
                Task[] tasks;
                lock (_gate)
                {
                    _stopping = true;
                    stop.Cancel();
                    listener.Stop();
                    foreach (var session in _sessions) session.Close();
                    tasks = [.. _sessionTasks];
                }

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested) Error(ex.Message);
                }

                lock (_gate)
                {
                    _sessions.Clear();
                    _sessionTasks.Clear();
                    Array.Clear(_keys, 0, _keys.Length);
                    _color = _onMs = _offMs = 0;
                    _listener = null;
                    _stop = null;
                    _stopping = false;
                    LogLocked("SYS", "监听已停止");
                }

                stop.Dispose();
            }
        }

        private async Task RunSessionAsync(Session session, CancellationToken token)
        {
            using (var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var periodic = Task.CompletedTask;
                try
                {
                    // 首包严格使用 device；成功后才将会话暴露给按键发送逻辑。
                    await SendAsync(session, BuildDevice()).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (session.Closed || token.IsCancellationRequested) return;
                        session.Ready = true;
                        _lastError = "";
                    }

                    periodic = PeriodicStatusAsync(session, sessionStop.Token);
                    await ReceiveAsync(session, sessionStop.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested && !session.Closed)
                        Error("通信异常 " + session.RemoteEndpoint + "：" + ex.Message);
                }
                finally
                {
                    session.Close();
                    sessionStop.Cancel();
                    try
                    {
                        await periodic.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            _sessions.Remove(session);
                            if (!_sessions.Any(x => x.Ready && !x.Closed)) Array.Clear(_keys, 0, _keys.Length);
                            LogLocked("SYS", "RCS 客户端断开 " + session.RemoteEndpoint + "；监听继续");
                        }
                    }
                }
            }
        }

        private async Task PeriodicStatusAsync(Session session, CancellationToken token)
        {
            try
            {
                while (!session.Closed && !token.IsCancellationRequested)
                {
                    await Task.Delay(StatusIntervalMs, token).ConfigureAwait(false);
                    Task sending;
                    lock (_gate)
                    {
                        if (session.Closed || token.IsCancellationRequested) break;
                        foreach (var id in session.Pending.Where(x => Milliseconds(x.Value) >= 10000).Select(x => x.Key)
                                     .ToArray())
                        {
                            session.Pending.Remove(id);
                            LogLocked("WARN", "按键 ACK 超时 " + session.RemoteEndpoint + " / " + id + "（不重发）");
                        }

                        sending = SendAsync(session, BuildStatusLocked());
                    }

                    await sending.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        // UTF-8 原始 JSON 流；支持 TCP 半包/粘包、字符串转义、嵌套对象。
        private async Task ReceiveAsync(Session session, CancellationToken token)
        {
            var buffer = new char[4096];
            var frame = new StringBuilder();
            var depth = 0;
            bool quoted = false, escaped = false;
            using (var reader = new StreamReader(session.Stream, new UTF8Encoding(false), false, 4096, true))
            {
                while (!token.IsCancellationRequested && !session.Closed)
                {
                    var n = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (n == 0) return;
                    for (var i = 0; i < n; i++)
                    {
                        var ch = buffer[i];
                        if (depth == 0)
                        {
                            if (ch != '{') continue;
                            frame.Clear();
                            frame.Append(ch);
                            depth = 1;
                            quoted = false;
                            escaped = false;
                            continue;
                        }

                        frame.Append(ch);
                        if (frame.Length > 65536) throw new IOException("JSON 报文超过 64K 字符。");
                        if (quoted)
                        {
                            if (escaped) escaped = false;
                            else if (ch == '\\') escaped = true;
                            else if (ch == '"') quoted = false;
                            continue;
                        }

                        if (ch == '"') quoted = true;
                        else if (ch == '{') depth++;
                        else if (ch == '}' && --depth == 0)
                        {
                            var raw = frame.ToString();
                            frame.Clear();
                            lock (_gate)
                            {
                                _received++;
                                LogLocked("RX", session.RemoteEndpoint + " " + raw);
                            }

                            try
                            {
                                await HandleAsync(session, JObject.Parse(raw)).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Error("处理报文失败：" + ex.Message);
                            }
                        }
                    }
                }
            }
        }

        private Task HandleAsync(Session session, JObject msg)
        {
            var code = (string?)msg["code"];
            var id = (string?)msg["msgid"];
            var content = msg["content"] as JObject;
            lock (_gate)
            {
                if (session.Closed || _stopping) return Task.CompletedTask;
                switch (code)
                {
                    case "ack":
                        if (id != null && id.Length != 0) session.Pending.Remove(id);
                        return Task.CompletedTask;
                    case "heartbeat":
                    case "heatbeat":
                        // JS 对两种拼写都返回独立 msgid 的 status，不额外发 ACK。
                        var seconds = (int?)content?["heartbeat"] ?? (int?)content?["heatbeat"] ?? 0;
                        session.HeartbeatSeconds = Math.Max(0, seconds);
                        return SendAsync(session, BuildStatusLocked());
                    case "light":
                        if (content?["rgb"] is JObject rgb)
                        {
                            var color = (int?)rgb["color"] ?? 0;
                            var on = (int?)rgb["on"] ?? 0;
                            var off = (int?)rgb["off"] ?? 0;
                            if (color < 0 || color > 7 || on < 0 || off < 0)
                                throw new FormatException("RGB 参数超出范围。");
                            if (_color != color || _onMs != on || _offMs != off) _lampStart = Now;
                            _color = color;
                            _onMs = on;
                            _offMs = off;
                            // 与同事 JS 一致：保存 RGB 三字段；repeat 不影响 ACK 或状态字段。
                        }

                        return SendAckAsync(session, id);
                    case "time":
                        var epoch = (long?)content?["time"] ?? 0;
                        if (epoch > 0 && epoch <= uint.MaxValue)
                            _clockOffset = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime - DateTime.UtcNow;
                        // JS 校时仅应答 ACK，不发送 time 报文。
                        return SendAckAsync(session, id);
                    case "ioctrl":
                        MergeIo(_kls, content?["kls"] as JObject);
                        MergeIo(_eos, content?["eos"] as JObject);
                        return SendAckAsync(session, id);
                    default:
                        if (code != "key") LogLocked("WARN", "未专门实现的指令，按 JS 行为 ACK：" + code);
                        return SendAckAsync(session, id);
                }
            }
        }

        private static void MergeIo(JObject target, JObject? update)
        {
            if (update == null) return;
            foreach (var p in update.Properties()) target[p.Name] = p.Value.DeepClone();
        }

        private JObject BuildDevice() => new JObject
        {
            ["code"] = "device", ["msgid"] = MsgId(), ["version"] = Version,
            ["content"] = new JObject
            {
                ["SN"] = Config.EffectiveSerialNumber,
                ["FIRM_VER_H"] = 2, ["FIRM_VER_L"] = 2, ["FIRM_DATE"] = "2026-10-17",
                ["DEV_TYPE_H"] = 2, ["DEV_TYPE_L"] = 0, ["PROTOCOL_VERSION"] = 2
            }
        };

        private JObject CommonLocked() => new JObject
        {
            ["power"] = Config.Power, ["rssi"] = Config.Rssi, ["qos"] = Config.Qos,
            ["time"] = new DateTimeOffset(DateTime.UtcNow + _clockOffset).ToUnixTimeSeconds()
        };

        private static JObject Key(int index, bool down) =>
            new JObject { ["key" + (index + 1)] = down ? "down" : "up" };

        private Task SendAckAsync(Session session, string? id)
        {
            if (id == null || id.Length == 0) return Task.CompletedTask;
            return SendAsync(session, new JObject { ["code"] = "ack", ["msgid"] = id, ["version"] = Version });
        }

        private JObject BuildStatusLocked()
        {
            var keys = new JArray();
            for (var i = 0; i < _keys.Length; i++) keys.Add(Key(i, _keys[i]));
            return new JObject
            {
                ["code"] = "status", ["msgid"] = MsgId(), ["version"] = Version,
                ["content"] = new JObject
                {
                    ["rgb"] = new JObject { ["color"] = _color, ["on"] = _onMs, ["off"] = _offMs },
                    ["keys"] = keys, ["kls"] = _kls.DeepClone(), ["eos"] = _eos.DeepClone(), ["eis"] = _eis.DeepClone()
                },
                ["common"] = CommonLocked()
            };
        }

        private Session[] ActiveLocked() => [.. _sessions.Where(x => x.Ready && !x.Closed)];

        public Task ReportStatusAsync()
        {
            lock (_gate)
            {
                if (_stopping) return Task.CompletedTask;
                var msg = BuildStatusLocked();
                return Task.WhenAll(ActiveLocked().Select(session => SendAsync(session, msg)));
            }
        }

        public Task SetKeyAsync(int index, bool down)
        {
            lock (_gate)
            {
                if (index < 0 || index >= Config.KeyCount) throw new ArgumentOutOfRangeException(nameof(index));
                if (_stopping || _keys[index] == down) return Task.CompletedTask;
                var sessions = ActiveLocked();
                if (sessions.Length == 0) return Task.CompletedTask;
                _keys[index] = down;
                var id = MsgId();
                var msg = new JObject
                {
                    ["code"] = "key", ["msgid"] = id, ["version"] = Version,
                    ["content"] = new JObject { ["keys"] = new JArray(Key(index, down)) }, ["common"] = CommonLocked()
                };
                foreach (var session in sessions)
                {
                    if (session.Pending.Count >= 2048)
                        session.Pending.Remove(session.Pending.OrderBy(x => x.Value).First().Key);
                    session.Pending[id] = Now;
                }

                return Task.WhenAll(sessions.Select(session => SendAsync(session, msg)));
            }
        }

        private async Task SendAsync(Session session, JObject msg)
        {
            if (session.Closed) return;
            // 有界积压；慢客户端断开而非丢弃 down/up 或阻塞所有设备。
            if (Interlocked.Increment(ref session.Queued) > 128)
            {
                Interlocked.Decrement(ref session.Queued);
                session.Close();
                Error("发送队列积压：" + session.RemoteEndpoint);
                return;
            }

            try
            {
                var raw = msg.ToString(Formatting.None);
                var bytes = Encoding.UTF8.GetBytes(raw);
                await session.SendGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (session.Closed) return;
                    using (var timeout = new CancellationTokenSource())
                    {
                        var writing = session.Stream.WriteAsync(bytes, 0, bytes.Length);
                        if (await Task.WhenAny(writing, Task.Delay(5000, timeout.Token)).ConfigureAwait(false) !=
                            writing)
                        {
                            session.Close();
                            try
                            {
                                await writing.ConfigureAwait(false);
                            }
                            catch
                            {
                            }

                            throw new TimeoutException("发送超时（5秒）");
                        }

                        timeout.Cancel();
                        await writing.ConfigureAwait(false);
                    }

                    lock (_gate)
                    {
                        _sent++;
                        LogLocked("TX", session.RemoteEndpoint + " " + raw);
                    }
                }
                finally
                {
                    session.SendGate.Release();
                }
            }
            catch (Exception ex)
            {
                if (!session.Closed || ex is TimeoutException)
                    Error("发送失败 " + session.RemoteEndpoint + "：" + ex.Message);
                session.Close();
            }
            finally
            {
                Interlocked.Decrement(ref session.Queued);
            }
        }

        public ButtonBoxSnapshot Snapshot()
        {
            lock (_gate)
            {
                var active = ActiveLocked();
                var lamp = _color != 0 &&
                           (_offMs == 0 || (_onMs > 0 && Milliseconds(_lampStart) % ((long)_onMs + _offMs) < _onMs));
                return new ButtonBoxSnapshot
                {
                    Running = _listener != null, Connected = !_stopping && active.Length > 0,
                    ClientCount = active.Length,
                    RemoteEndpoints = string.Join(" · ", active.Select(x => x.RemoteEndpoint)),
                    Keys = (bool[])_keys.Clone(), Color = _color, OnMs = _onMs, OffMs = _offMs, LampOn = lamp,
                    HeartbeatSeconds = active.Length == 0 ? 0 : active.Max(x => x.HeartbeatSeconds),
                    PendingAckCount = active.Sum(x => x.Pending.Count), SentCount = _sent, ReceivedCount = _received,
                    LastError = _lastError, VirtualUtcTime = DateTime.UtcNow + _clockOffset
                };
            }
        }

        public bool TryGetLogs(ref long version, out string text)
        {
            lock (_gate)
            {
                if (version == _logVersion)
                {
                    text = "";
                    return false;
                }

                version = _logVersion;
                text = string.Join(Environment.NewLine, _logs);
                return true;
            }
        }

        public void ClearLogs()
        {
            lock (_gate)
            {
                _logs.Clear();
                _logVersion++;
            }
        }

        private void Error(string message)
        {
            lock (_gate)
            {
                _lastError = message;
                LogLocked("ERR", message);
            }
        }

        private void LogLocked(string direction, string message)
        {
            if (message.Length > 4096) message = message.Substring(0, 4096) + "…";
            _logs.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff") + " [" + direction + "] " + message);
            while (_logs.Count > 300) _logs.Dequeue();
            _logVersion++;
        }

        private sealed class Session
        {
            private int _closed;
            private readonly TcpClient _client;
            public NetworkStream Stream { get; }
            public string RemoteEndpoint { get; }
            public SemaphoreSlim SendGate { get; } = new SemaphoreSlim(1, 1);
            public Dictionary<string, long> Pending { get; } = new Dictionary<string, long>();
            public int Queued;
            public int HeartbeatSeconds;
            public bool Ready;
            public bool Closed => Volatile.Read(ref _closed) != 0;

            public Session(TcpClient client)
            {
                _client = client;
                Stream = client.GetStream();
                RemoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "未知端点";
            }

            public void Close()
            {
                if (Interlocked.Exchange(ref _closed, 1) == 0)
                {
                    try
                    {
                        _client.Close();
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}