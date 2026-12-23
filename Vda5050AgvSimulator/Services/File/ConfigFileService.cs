using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vda5050AgvSimulator.Models.Agv;
using Vda5050AgvSimulator.Models.Map;
using Vda5050AgvSimulator.Models.Mqtt;
using Vda5050AgvSimulator.Models.Plc;

namespace Vda5050AgvSimulator.Services.File;

public static class ConfigFileService
{
    private static readonly object PlcFileLock = new();
    private static readonly object AgvFileWriteLock = new();
    private static readonly object MqttFileWriteLock = new();

    // 临时文件与目标文件同目录，避免跨卷移动；旧文件保留为 .bak。
    private static void WriteJsonAtomically(string path, string json, string? backupPath = null)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            System.IO.File.WriteAllText(tempPath, json);
            if (System.IO.File.Exists(path))
                System.IO.File.Replace(tempPath, path, backupPath ?? path + ".bak");
            else
                System.IO.File.Move(tempPath, path);
        }
        finally
        {
            if (System.IO.File.Exists(tempPath))
            {
                try
                {
                    System.IO.File.Delete(tempPath);
                }
                catch
                {
                    /* 清理失败不覆盖原始保存异常 */
                }
            }
        }
    }

    private static readonly string ConfigDirectory =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config");

    private static readonly string MqttConfigFile =
        Path.Combine(ConfigDirectory, "mqtt.json");

    private static readonly string AgvConfigFile =
        Path.Combine(ConfigDirectory, "agvs.json");

    private static readonly string MapConfigFile =
        Path.Combine(ConfigDirectory, "map.json");

    private static readonly string PlcConfigFile =
        Path.Combine(ConfigDirectory, "plcs.json");

    private static readonly string PlcAutoWriteRuleConfigFile =
        Path.Combine(ConfigDirectory, "plc_auto_write_rules.json");

    public static MqttConfigModel LoadMqttConfig()
    {
        lock (MqttFileWriteLock)
        {
            try
            {
                EnsureConfigDirectory();

                if (!System.IO.File.Exists(MqttConfigFile))
                {
                    var defaultConfig = new MqttConfigModel();
                    SaveMqttConfig(defaultConfig);
                    return defaultConfig;
                }

                var json = System.IO.File.ReadAllText(MqttConfigFile);

                if (string.IsNullOrWhiteSpace(json))
                {
                    var defaultConfig = new MqttConfigModel();
                    SaveMqttConfig(defaultConfig);
                    return defaultConfig;
                }

                var config = JsonConvert.DeserializeObject<MqttConfigModel>(json);

                if (config != null) return config;
                config = new MqttConfigModel();
                SaveMqttConfig(config);

                return config;
            }
            catch
            {
                var defaultConfig = new MqttConfigModel();

                try
                {
                    SaveMqttConfig(defaultConfig);
                }
                catch
                {
                    // ignored
                }

                return defaultConfig;
            }
        }
    }

    public static void SaveMqttConfig(MqttConfigModel config)
    {
        EnsureConfigDirectory();

        lock (MqttFileWriteLock)
        {
            var json = JsonConvert.SerializeObject(config, Formatting.Indented);
            WriteJsonAtomically(MqttConfigFile, json);
        }
    }

    public static List<AgvModel> LoadAgvs()
    {
        lock (AgvFileWriteLock)
        {
            EnsureConfigDirectory();
            var backup = AgvConfigFile + ".bak";
            var primaryExists = System.IO.File.Exists(AgvConfigFile);
            if (!primaryExists && !System.IO.File.Exists(backup))
            {
                List<AgvModel> emptyAgvs = [];
                SaveAgvs(emptyAgvs);
                return emptyAgvs;
            }

            Exception? primaryError = null;
            if (primaryExists)
            {
                try
                {
                    return ReadAgvConfig(AgvConfigFile, out _);
                }
                catch (Exception ex)
                {
                    primaryError = ex;
                }
            }
            else primaryError = new FileNotFoundException("AGV主配置不存在。", AgvConfigFile);

            // 不再把读取失败当作空车辆列表，否则自动保存会覆盖原配置。
            // 仅在备份成功反序列化后恢复；把损坏主文件单独保留，不覆盖有效 .bak。
            try
            {
                var recovered = ReadAgvConfig(backup, out var json);
                var quarantine = AgvConfigFile + ".corrupt." + Guid.NewGuid().ToString("N");
                WriteJsonAtomically(AgvConfigFile, json, quarantine);
                Agv.FreezeDiagnosticService.Write(
                    "AGV配置已从有效备份恢复；原损坏文件（如存在）保留于 " + quarantine);
                return recovered;
            }
            catch (Exception backupError)
            {
                throw new IOException("AGV配置读取或备份恢复失败，已停止加载以保护原始文件。请检查 Config/agvs.json 及 .bak。",
                    new AggregateException(primaryError!, backupError));
            }
        }
    }

    private static List<AgvModel> ReadAgvConfig(string path, out string json)
    {
        json = System.IO.File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("AGV配置为空：" + path);
        var vehicles = JsonConvert.DeserializeObject<List<AgvModel>>(json);
        if (vehicles == null || vehicles.Exists(x => x == null))
            throw new InvalidDataException("AGV配置不是有效车辆列表：" + path);
        return vehicles;
    }

    public static void SaveAgvs(IEnumerable<AgvModel> agvs) => SaveAgvsIfChanged(agvs);

    // 与磁盘真实内容比较，而不是仅信任缓存；外部删除或修改配置也能恢复。
    // 返回 false 仅表示内容一致，不表示写入失败。
    internal static bool SaveAgvsIfChanged(IEnumerable<AgvModel> agvs)
    {
        EnsureConfigDirectory();

        lock (AgvFileWriteLock)
        {
            // 每次只获取一辆车的锁。复制结束立即释放，再序列化整份快照。
            var snapshots = new List<AgvModel>();
            foreach (var agv in agvs)
            {
                if (agv == null)
                {
                    snapshots.Add(null!);
                    continue;
                }

                snapshots.Add(agv.CapturePersistenceSnapshot());
            }

            var json = JsonConvert.SerializeObject(snapshots, Formatting.Indented);
            if (System.IO.File.Exists(AgvConfigFile) &&
                string.Equals(System.IO.File.ReadAllText(AgvConfigFile), json, StringComparison.Ordinal)) return false;
            WriteJsonAtomically(AgvConfigFile, json);
            return true;
        }
    }

    private static List<PlcConfigModel> ReadPlcs(string path)
    {
        var token = JToken.Parse(System.IO.File.ReadAllText(path));
        var array = token as JArray ?? (token is JObject single ? new JArray(single) :
            throw new InvalidDataException("PLC 配置需要对象或数组。"));
        foreach (var item in array)
        {
            if (item is not JObject plc) throw new InvalidDataException("PLC 配置项无效。");
            if (plc["StatisticsId"] == null) plc["StatisticsId"] = "legacy";
            if (plc["DbBlocks"] is JArray blocks)
                foreach (var block in blocks.OfType<JObject>())
                    if (block["StatisticsId"] == null) block["StatisticsId"] = "legacy";
        }
        return array.ToObject<List<PlcConfigModel>>() ?? throw new InvalidDataException("PLC 配置无效。");
    }

    public static List<PlcConfigModel> LoadPlcs()
    {
        lock (PlcFileLock)
        {
            EnsureConfigDirectory();
            string backup = PlcConfigFile + ".bak";
            if (!System.IO.File.Exists(PlcConfigFile) && !System.IO.File.Exists(backup))
            {
                var defaults = CreateDefaultPlcs();
                SavePlcs(defaults);
                return defaults;
            }
            try { return ReadPlcs(PlcConfigFile); }
            catch (Exception primaryError)
            {
                if (!System.IO.File.Exists(backup))
                    throw new InvalidDataException("PLC 配置读取失败：" + PlcConfigFile, primaryError);
                var restored = ReadPlcs(backup);
                if (System.IO.File.Exists(PlcConfigFile))
                    System.IO.File.Move(PlcConfigFile, PlcConfigFile + ".corrupt." + Guid.NewGuid().ToString("N"));
                SavePlcs(restored);
                return restored;
            }
        }
    }

    public static void SavePlcs(IEnumerable<PlcConfigModel> plcs)
    {
        lock (PlcFileLock)
        {
            EnsureConfigDirectory();
            WriteJsonAtomically(PlcConfigFile, JsonConvert.SerializeObject(plcs, Formatting.Indented));
        }
    }

    public static string GetPlcConfigFilePath()
    {
        EnsureConfigDirectory();

        return PlcConfigFile;
    }

    /// <summary>
    /// 加载PLC自动写入规则。
    /// 独立保存到 Config/plc_auto_write_rules.json。
    /// </summary>
    public static List<PlcAutoWriteRuleModel> LoadPlcAutoWriteRules()
    {
        try
        {
            EnsureConfigDirectory();

            if (!System.IO.File.Exists(PlcAutoWriteRuleConfigFile))
            {
                var defaultRules = CreateDefaultPlcAutoWriteRules();

                SavePlcAutoWriteRules(defaultRules);

                return defaultRules;
            }

            var json = System.IO.File.ReadAllText(PlcAutoWriteRuleConfigFile);

            if (string.IsNullOrWhiteSpace(json))
            {
                var defaultRules = CreateDefaultPlcAutoWriteRules();

                SavePlcAutoWriteRules(defaultRules);

                return defaultRules;
            }

            var rules = JsonConvert.DeserializeObject<List<PlcAutoWriteRuleModel>>(json);

            if (rules == null || rules.Count == 0)
            {
                var defaultRules = CreateDefaultPlcAutoWriteRules();

                SavePlcAutoWriteRules(defaultRules);

                return defaultRules;
            }

            return rules;
        }
        catch
        {
            return CreateDefaultPlcAutoWriteRules();
        }
    }

    /// <summary>
    /// 保存PLC自动写入规则。
    /// </summary>
    public static void SavePlcAutoWriteRules(IEnumerable<PlcAutoWriteRuleModel> rules)
    {
        EnsureConfigDirectory();

        var json = JsonConvert.SerializeObject(rules ?? [], Formatting.Indented);

        System.IO.File.WriteAllText(PlcAutoWriteRuleConfigFile, json);
    }

    /// <summary>
    /// 获取PLC自动写入规则配置文件路径。
    /// </summary>
    public static string GetPlcAutoWriteRuleConfigFilePath()
    {
        EnsureConfigDirectory();

        return PlcAutoWriteRuleConfigFile;
    }

    private static List<PlcAutoWriteRuleModel> CreateDefaultPlcAutoWriteRules()
    {
        return
        [
            PlcAutoWriteRuleModel.CreateDefault()
        ];
    }

    private static List<PlcConfigModel> CreateDefaultPlcs()
    {
        return
        [
            new PlcConfigModel
            {
                PlcId = 1,
                PlcName = "PLC-1",
                IsEnabled = true,
                PlcType = "S1200",
                IpAddress = "127.0.0.1",
                Port = 102,
                Rack = 0,
                Slot = 1,
                ConnectTimeOut = 3000,
                ReceiveTimeOut = 3000,
                PollIntervalMs = 300,
                AutoWriteEnabled = true,
                AutoWriteRules =
                [
                    PlcAutoWriteRuleModel.CreateDefault()
                ]
            }
        ];
    }

    public static PlcConfigModel LoadPlcConfig() => LoadPlcs().FirstOrDefault() ?? new PlcConfigModel();

    public static void SavePlcConfig(PlcConfigModel config)
    {
        lock (PlcFileLock)
        {
            var items = LoadPlcs();
            int index = items.FindIndex(item => item.PlcId == config.PlcId);
            if (index < 0) items.Add(config);
            else items[index] = config;
            SavePlcs(items);
        }
    }

    public static string GetAgvConfigFilePath()
    {
        EnsureConfigDirectory();

        return AgvConfigFile;
    }

    /// <summary>
    /// 只读加载地图配置。
    /// 不会自动创建map.json，也不会覆盖原地图文件。
    /// </summary>
    public static MapModel LoadMap()
    {
        try
        {
            EnsureConfigDirectory();

            if (!System.IO.File.Exists(MapConfigFile))
            {
                return new MapModel();
            }

            var json = System.IO.File.ReadAllText(MapConfigFile);

            if (string.IsNullOrWhiteSpace(json))
            {
                return new MapModel();
            }

            var map = JsonConvert.DeserializeObject<MapModel>(json);

            return map ?? new MapModel();
        }
        catch
        {
            return new MapModel();
        }
    }

    /// <summary>
    /// 尝试只读加载地图配置。
    /// </summary>
    public static bool TryLoadMap(out MapModel map, out string message)
    {
        return TryLoadMap(out map, out message, out _);
    }

    internal static bool TryLoadMap(out MapModel map, out string message, out string json)
    {
        map = new MapModel();
        message = string.Empty;
        json = string.Empty;

        try
        {
            EnsureConfigDirectory();

            if (!System.IO.File.Exists(MapConfigFile))
            {
                message = $"地图文件不存在：{MapConfigFile}";
                return false;
            }

            var fileJson = System.IO.File.ReadAllText(MapConfigFile);

            if (string.IsNullOrWhiteSpace(fileJson))
            {
                message = $"地图文件内容为空：{MapConfigFile}";
                return false;
            }

            var loadedMap = JsonConvert.DeserializeObject<MapModel>(fileJson);

            if (loadedMap == null)
            {
                message = $"地图文件解析失败：{MapConfigFile}";
                return false;
            }

            map = loadedMap;
            json = fileJson;
            return true;
        }
        catch (Exception ex)
        {
            message = $"读取地图文件失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 校验地图文件并替换 Config/map.json，保留原始 JSON 中的扩展字段。
    /// </summary>
    internal static bool TryImportMap(string sourcePath, out MapModel map, out string message, out string json)
    {
        map = new MapModel();
        message = string.Empty;
        json = string.Empty;

        try
        {
            var fullSourcePath = Path.GetFullPath(sourcePath);
            var sourceJson = System.IO.File.ReadAllText(fullSourcePath);
            var importedMap = ParseImportedMap(sourceJson);

            if (!string.Equals(fullSourcePath, MapConfigFile, StringComparison.OrdinalIgnoreCase))
            {
                SaveImportedMap(sourceJson);
            }

            map = importedMap;
            json = sourceJson;
            return true;
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidDataException ||
                                   ex is IOException || ex is UnauthorizedAccessException ||
                                   ex is ArgumentException || ex is NotSupportedException)
        {
            message = $"导入地图失败。{ex.Message}";
            return false;
        }
    }

    private static MapModel ParseImportedMap(string json)
    {
        var document = JObject.Parse(json);
        var sourcePoints = document.GetValue("points", StringComparison.OrdinalIgnoreCase) as JArray;
        if (sourcePoints == null || sourcePoints.Count == 0)
        {
            throw new InvalidDataException("地图文件需要包含非空的 points 地标列表。");
        }

        var map = document.ToObject<MapModel>();
        if (map?.points == null || map.points.Count != sourcePoints.Count)
        {
            throw new InvalidDataException("无法读取地图地标列表。");
        }

        var pointIds = new HashSet<int>();
        for (var index = 0; index < sourcePoints.Count; index++)
        {
            var sourcePoint = sourcePoints[index] as JObject;
            var point = map.points[index];
            var idText = sourcePoint?.GetValue("id", StringComparison.OrdinalIgnoreCase)?.ToString();
            if (sourcePoint == null || point == null ||
                !int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ||
                point.id != id ||
                !HasMapCoordinate(sourcePoint, "x") || !HasMapCoordinate(sourcePoint, "y") ||
                double.IsNaN(point.x) || double.IsInfinity(point.x) ||
                double.IsNaN(point.y) || double.IsInfinity(point.y))
            {
                throw new InvalidDataException($"第 {index + 1} 个地标需要整数 id 和有效的 x、y 坐标。");
            }

            if (!pointIds.Add(id))
            {
                throw new InvalidDataException($"地标 ID {id} 重复。");
            }
        }

        return map;
    }

    private static bool HasMapCoordinate(JObject point, string name)
    {
        var token = point.GetValue(name, StringComparison.OrdinalIgnoreCase);
        return token?.Type is JTokenType.Integer or JTokenType.Float or JTokenType.String;
    }

    private static void SaveImportedMap(string json)
    {
        EnsureConfigDirectory();

        // 同一目录内替换文件，避免监听器读到尚未写完的地图。
        var temporaryPath = Path.Combine(ConfigDirectory, $".map-{Guid.NewGuid():N}.tmp");
        try
        {
            System.IO.File.WriteAllText(temporaryPath, json);
            if (System.IO.File.Exists(MapConfigFile))
            {
                System.IO.File.Replace(temporaryPath, MapConfigFile, MapConfigFile + ".bak");
            }
            else
            {
                System.IO.File.Move(temporaryPath, MapConfigFile);
            }
        }
        finally
        {
            try
            {
                System.IO.File.Delete(temporaryPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // 清理失败时保留最初的导入错误。
            }
        }
    }

    /// <summary>
    /// 获取地图配置文件路径。
    /// </summary>
    public static string GetMapConfigFilePath()
    {
        EnsureConfigDirectory();

        return MapConfigFile;
    }

    /// <summary>
    /// 判断地图配置文件是否存在。
    /// </summary>
    public static bool MapConfigExists()
    {
        EnsureConfigDirectory();

        return System.IO.File.Exists(MapConfigFile);
    }

    private static void EnsureConfigDirectory()
    {
        if (!Directory.Exists(ConfigDirectory))
        {
            Directory.CreateDirectory(ConfigDirectory);
        }
    }
}