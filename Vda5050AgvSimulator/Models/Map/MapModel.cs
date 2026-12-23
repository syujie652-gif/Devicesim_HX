using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Vda5050AgvSimulator.Models.Map;

/// <summary>
/// 地图模型。
/// 对应地图JSON根节点。
/// </summary>
public class MapModel
{
    /// <summary>
    /// 地图ID。
    /// </summary>
    [JsonProperty("mapId")]
    public string mapId { get; set; } = string.Empty;

    /// <summary>
    /// 地图版本。
    /// </summary>
    [JsonProperty("mapVersion")]
    public string mapVersion { get; set; } = string.Empty;

    /// <summary>
    /// 地图点位集合。
    /// </summary>
    private List<MapPointModel> _points = [];
    private sealed class PointIndex
    {
        internal readonly List<MapPointModel> Source;
        internal readonly int Count;
        internal readonly Dictionary<int, MapPointModel> ById;
        internal PointIndex(List<MapPointModel> source)
        {
            Source = source; Count = source.Count;
            ById = new Dictionary<int, MapPointModel>(Count);
            // 与原 FirstOrDefault 一致：旧地图若存在重复ID，保留首个。
            foreach (var point in source)
                if (point != null && !ById.ContainsKey(point.id)) ById.Add(point.id, point);
        }
    }
    private PointIndex? _pointIndex;
    [JsonProperty("points")]
    public List<MapPointModel> points
    {
        // 公开列表允许原地编辑，外部获取后不再信任索引；内部只读查询使用 PointCount。
        get { Volatile.Write(ref _pointIndex, null); return _points; }
        set { Volatile.Write(ref _pointIndex, null); _points = value; }
    }
    internal int PointCount => _points?.Count ?? 0;
    // ConfigStore 在新地图发布之前构建一次；查询不获取配置锁。
    internal void PreparePointIndex()
    {
        var source = _points;
        Volatile.Write(ref _pointIndex, source == null ? null : new PointIndex(source));
    }

    /// <summary>
    /// 地图时间戳。
    /// </summary>
    [JsonProperty("timeStamp")]
    public string timeStamp { get; set; } = string.Empty;

    /// <summary>
    /// 根据点位ID查找地图点。
    /// </summary>
    public MapPointModel? FindPoint(int pointId)
    {
        var source = _points;
        var index = Volatile.Read(ref _pointIndex);
        if (source == null) return null;
        if (index != null && ReferenceEquals(source, index.Source) && index.Count == source.Count &&
            index.ById.TryGetValue(pointId, out var point) && point.id == pointId) return point;
        // 兼容未发布/外部编辑的地图，缺失项也回退，避免错误拒绝新点位。
        return source.FirstOrDefault(x => x != null && x.id == pointId);
    }

    /// <summary>
    /// 根据点位ID查找地图点。
    /// </summary>
    public MapPointModel? FindPoint(string pointId)
    {
        if (!int.TryParse(pointId, out var id))
        {
            return null;
        }

        return FindPoint(id);
    }

    /// <summary>
    /// 判断地图中是否存在指定点位。
    /// </summary>
    public bool HasPoint(int pointId)
    {
        return FindPoint(pointId) != null;
    }

    /// <summary>
    /// 判断地图中是否存在指定点位。
    /// </summary>
    public bool HasPoint(string pointId)
    {
        return FindPoint(pointId) != null;
    }

    /// <summary>
    /// 尝试根据点位ID获取地图点。
    /// </summary>
    public bool TryGetPoint(int pointId, out MapPointModel? point)
    {
        point = FindPoint(pointId);

        return point != null;
    }

    /// <summary>
    /// 尝试根据点位ID获取地图点。
    /// </summary>
    public bool TryGetPoint(string pointId, out MapPointModel? point)
    {
        point = FindPoint(pointId);

        return point != null;
    }
}

/// <summary>
/// 地图点位模型。
/// </summary>
public class MapPointModel
{
    /// <summary>
    /// 点位ID。
    /// </summary>
    [JsonProperty("id")]
    public int id { get; set; }

    /// <summary>
    /// X坐标。
    /// </summary>
    [JsonProperty("x")]
    public double x { get; set; }

    /// <summary>
    /// Y坐标。
    /// </summary>
    [JsonProperty("y")]
    public double y { get; set; }

    /// <summary>
    /// 扩展字段。
    /// 当前JSON里是空对象 {}，后续如果地图点有额外参数可以放这里。
    /// </summary>
    [JsonProperty("extra")]
    public Dictionary<string, JToken> extra { get; set; } = [];
}