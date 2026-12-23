using System;
using System.Collections.Generic;
using System.IO;
using IoFile = System.IO.File;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Vda5050AgvSimulator.Models.ButtonBox;

namespace Vda5050AgvSimulator.Services.ButtonBox
{
    public sealed class ButtonBoxStoreService
    {
        private static readonly Lazy<ButtonBoxStoreService> LazyInstance =
            new Lazy<ButtonBoxStoreService>(() => new ButtonBoxStoreService());

        public static ButtonBoxStoreService Instance => LazyInstance.Value;
        private readonly object _gate = new object();
        private List<ButtonBoxDeviceService> _devices = [];
        private bool _shutdown;
        private Task? _shutdownTask;

        public string ConfigPath { get; } =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "buttonboxes.json");

        public string LoadError { get; private set; } = "";

        private ButtonBoxStoreService()
        {
            try
            {
                if (!IoFile.Exists(ConfigPath)) return;
                var configs =
                    JsonConvert.DeserializeObject<List<ButtonBoxModel>>(IoFile.ReadAllText(ConfigPath, Encoding.UTF8));
                if (configs == null) throw new InvalidDataException("配置不是设备列表。");
                foreach (var config in configs) config.Validate();
                // JS 使用 SIM + 数字 ID。旧配置没有 SN 时，按配置顺序分配未使用的 SIM000001 等。
                var serials =
                    new HashSet<string>(configs.Where(x => x.SerialNumber.Length > 0).Select(x => x.SerialNumber),
                        StringComparer.OrdinalIgnoreCase);
                foreach (var config in configs.Where(x => x.SerialNumber.Length == 0))
                {
                    config.SerialNumber = NextSerial(serials);
                    serials.Add(config.SerialNumber);
                }

                ValidateUnique(configs);
                _devices = [.. configs.Select(x => new ButtonBoxDeviceService(x))];
            }
            catch (Exception ex)
            {
                LoadError = "读取按钮盒配置失败：" + ex.Message;
            }
        }

        public ButtonBoxDeviceService[] GetSnapshotList()
        {
            lock (_gate) return [.. _devices];
        }

        public ButtonBoxDeviceService Add(ButtonBoxModel model) => Upsert(null, model);

        public void AddRange(IEnumerable<ButtonBoxModel> models)
        {
            lock (_gate)
            {
                EnsureWritable();
                var next = new List<ButtonBoxDeviceService>(_devices);
                foreach (var model in models)
                {
                    model.Validate();
                    AssignSerialIfEmpty(next, model);
                    EnsureEndpointAvailable(next, model);
                    next.Add(new ButtonBoxDeviceService(model));
                }

                Save(next);
                _devices = next;
            }
        }

        public ButtonBoxDeviceService Upsert(ButtonBoxDeviceService? old, ButtonBoxModel model)
        {
            lock (_gate)
            {
                EnsureWritable();
                model.Validate();
                if (old != null && (!_devices.Contains(old) || old.Snapshot().Running || old.Snapshot().Connected))
                    throw new InvalidOperationException("请先停止设备，再修改配置。");
                var next = new List<ButtonBoxDeviceService>(_devices);
                var others = next.Where(x => !ReferenceEquals(x, old)).ToArray();
                if (model.SerialNumber.Length == 0 && old != null)
                    model.SerialNumber = old.Config.EffectiveSerialNumber;
                AssignSerialIfEmpty(others, model);
                EnsureEndpointAvailable(others, model);
                var service = new ButtonBoxDeviceService(model);
                if (old == null) next.Add(service);
                else next[next.IndexOf(old)] = service;
                Save(next);
                _devices = next;
                return service;
            }
        }

        public void Delete(IEnumerable<ButtonBoxDeviceService> devices)
        {
            lock (_gate)
            {
                EnsureWritable();
                var set = new HashSet<ButtonBoxDeviceService>(devices);
                if (set.Any(x => x.Snapshot().Running || x.Snapshot().Connected))
                    throw new InvalidOperationException("请先停止要删除的设备。");
                var next = _devices.Where(x => !set.Contains(x)).ToList();
                Save(next);
                _devices = next;
            }
        }

        public void Start(ButtonBoxDeviceService device)
        {
            lock (_gate)
            {
                EnsureWritable();
                if (!_devices.Contains(device)) throw new InvalidOperationException("设备已删除。");
                device.Start();
            }
        }

        public Task StopAllAsync()
        {
            lock (_gate) return Task.WhenAll(_devices.Select(x => x.StopAsync()));
        }

        public Task ShutdownAsync()
        {
            lock (_gate)
            {
                _shutdown = true;
                return _shutdownTask ?? (_shutdownTask = Task.WhenAll(_devices.Select(x => x.StopAsync())));
            }
        }

        private void EnsureWritable()
        {
            if (_shutdown) throw new InvalidOperationException("程序正在退出。");
            if (!string.IsNullOrEmpty(LoadError))
                throw new InvalidOperationException(LoadError + "；请修复配置文件后重启程序，原文件不会被覆盖。");
        }

        private static void ValidateUnique(IEnumerable<ButtonBoxModel> configs)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var config in configs)
            {
                if (!ids.Add(config.Id)) throw new InvalidDataException("设备 ID 重复。");
                // 旧客户端配置可能存在重复端点，允许载入并逐台修正。
            }
        }

        private static string NextSerial(HashSet<string> used)
        {
            for (var i = 1; i <= 999999; i++)
            {
                var sn = "SIM" + i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                if (!used.Contains(sn)) return sn;
            }

            throw new InvalidOperationException("没有可用的自动 SN，请手动设置。");
        }

        private static void AssignSerialIfEmpty(IEnumerable<ButtonBoxDeviceService> devices, ButtonBoxModel model)
        {
            if (model.SerialNumber.Length != 0) return;
            model.SerialNumber = NextSerial([
                with(devices.Select(x => x.Config.EffectiveSerialNumber), StringComparer.OrdinalIgnoreCase)
            ]);
        }

        private static void EnsureEndpointAvailable(IEnumerable<ButtonBoxDeviceService> devices, ButtonBoxModel model)
        {
            if (devices.Any(x => x.Config.IpAddress == model.IpAddress && x.Config.Port == model.Port))
                throw new InvalidOperationException("监听地址重复：" + model.IpAddress + ":" + model.Port);
            if (devices.Any(x => string.Equals(x.Config.EffectiveSerialNumber, model.EffectiveSerialNumber,
                    StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("设备 SN 重复：" + model.EffectiveSerialNumber);
        }

        private void Save(List<ButtonBoxDeviceService> devices)
        {
            var configs = devices.Select(x => x.Config).ToList();
            ValidateUnique(configs);
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
            var tmp = ConfigPath + ".tmp";
            try
            {
                IoFile.WriteAllText(tmp, JsonConvert.SerializeObject(configs, Formatting.Indented),
                    new UTF8Encoding(false));
                if (IoFile.Exists(ConfigPath)) IoFile.Replace(tmp, ConfigPath, null);
                else IoFile.Move(tmp, ConfigPath);
            }
            finally
            {
                if (IoFile.Exists(tmp)) IoFile.Delete(tmp);
            }
        }
    }
}