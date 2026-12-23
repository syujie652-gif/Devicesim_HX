using System;
using System.Net;
using System.Net.Sockets;

namespace Vda5050AgvSimulator.Models.ButtonBox
{
    public sealed class ButtonBoxModel
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "按钮盒";
        public string IpAddress { get; set; } = "127.0.0.1";

        public int Port { get; set; } = 4000;

        // 本地监听端点；Store 为留空 SN 分配 SIM000001 等，独立构造时以 ID 兜底。
        public string SerialNumber { get; set; } = "";
        public int KeyCount { get; set; } = 6;

        [Newtonsoft.Json.JsonIgnore]
        public string EffectiveSerialNumber => string.IsNullOrWhiteSpace(SerialNumber) ? "SIM" + Id : SerialNumber;

        public int Power { get; set; } = 87;
        public int Rssi { get; set; } = -55;
        public int Qos { get; set; } = 31;

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Name))
                throw new ArgumentException("设备名称和标识不能为空。");
            if (!IPAddress.TryParse(IpAddress, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast))
                throw new ArgumentException("请输入本机按钮盒监听 IPv4，不使用 0.0.0.0 或广播地址。");
            IpAddress = ip.ToString();
            SerialNumber = (SerialNumber ?? "").Trim();
            if (SerialNumber.Length > 128) throw new ArgumentException("设备 SN 不得超过 128 字符。");
            if (Port < 1 || Port > 65535) throw new ArgumentException("端口范围为 1～65535。");
            if (KeyCount < 1 || KeyCount > 6) throw new ArgumentException("按钮数量范围为 1～6。");
            if (Power < 0 || Power > 100 || Qos < 0 || Qos > 100 || Rssi < -120 || Rssi > 120)
                throw new ArgumentException("Power/QOS 范围为 0～100，RSSI 范围为 -120～120。");
        }
    }

    public sealed class ButtonBoxSnapshot
    {
        public bool Running { get; internal set; }
        public bool Connected { get; internal set; }
        public bool[] Keys { get; internal set; } = [];
        public int Color { get; internal set; }
        public int OnMs { get; internal set; }
        public int OffMs { get; internal set; }
        public bool LampOn { get; internal set; }
        public int HeartbeatSeconds { get; internal set; }
        public int PendingAckCount { get; internal set; }
        public long SentCount { get; internal set; }
        public long ReceivedCount { get; internal set; }
        public string LastError { get; internal set; } = "";
        public DateTime VirtualUtcTime { get; internal set; }
        public int ClientCount { get; internal set; }
        public string RemoteEndpoints { get; internal set; } = "";
        public string StateText => Connected ? "已连接" : Running ? "监听中" : "已停止";
    }
}