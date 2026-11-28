using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Dalamud.Plugin.Services;

namespace TribalCall;

/// <summary>
/// 寻路结果缓存：目标点 → 折线。
///
/// 蛮族任务每天刷同一批点，每次传送落地都在同一个水晶，走过去的路也就那一条。
/// 原来的做法是每 2.5 秒问一次 vnavmesh <c>PathfindAndMoveTo</c>，它内部每次都从
/// 当前位置重跑一遍完整 A*——同一条路一天算十几次，纯白烧。
///
/// 这里把算出来的折线按「地图 + 目标准确坐标 + 是否飞行」存下来，第二次去直接
/// 把上次的折线交回去，一次 A* 都不做。落盘到 pluginConfigs/TribalCall/pathcache.json，
/// 重开游戏、第二天再刷都还在。
///
/// 存成扁平 float 数组而不是 Vector3：JSON 往返不依赖 <c>IncludeFields</c>，
/// 出问题用记事本打开就能读。
/// </summary>
public sealed class PathCache
{
    /// <summary>部族就十几个，每个两三条，512 条足够，超了按先进先出丢。</summary>
    private const int MaxEntries = 512;

    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(3);

    private readonly string file;
    private readonly IPluginLog log;
    private readonly Dictionary<string, List<Vector3>> entries = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    private bool dirty;
    private DateTime lastSaveAt = DateTime.MinValue;

    public PathCache(string dir, IPluginLog log)
    {
        this.log = log;
        this.file = Path.Combine(dir, "pathcache.json");
        this.Load();
    }

    public int Count => this.entries.Count;

    /// <summary>
    /// 量化到 1 米。接取点坐标是固定的，落地位置会有一两米浮动，量化 1 米既能
    /// 吸收这点抖动，又不会把两个相邻的部族点撞成同一个 key。
    /// 飞行与地面分开存：两条路的高度完全不同，混用会把人卡在半空。
    /// </summary>
    public static string Key(uint territory, Vector3 to, bool fly)
    {
        var x = MathF.Round(to.X);
        var z = MathF.Round(to.Z);
        return string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2:F0}:{3:F0}", territory, fly ? 1 : 0, x, z);
    }

    public List<Vector3>? Get(uint territory, Vector3 to, bool fly)
    {
        try
        {
            return this.entries.TryGetValue(Key(territory, to, fly), out var path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    public void Put(uint territory, Vector3 to, bool fly, List<Vector3> path)
    {
        if (path.Count < 2)
            return;

        var key = Key(territory, to, fly);
        if (!this.entries.ContainsKey(key))
        {
            this.order.Enqueue(key);

            while (this.order.Count > MaxEntries)
                this.entries.Remove(this.order.Dequeue());
        }

        this.entries[key] = path;
        this.dirty = true;
    }

    public void Forget(uint territory, Vector3 to, bool fly)
    {
        if (this.entries.Remove(Key(territory, to, fly)))
            this.dirty = true;
    }

    public void ClearAll()
    {
        this.entries.Clear();
        this.order.Clear();
        this.dirty = true;
        this.Flush(true);
    }

    public void Flush(bool force = false)
    {
        if (!this.dirty)
            return;

        if (!force && (DateTime.UtcNow - this.lastSaveAt) < FlushInterval)
            return;

        this.lastSaveAt = DateTime.UtcNow;
        this.dirty = false;

        try
        {
            var dir = Path.GetDirectoryName(this.file);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var flat = new Dictionary<string, float[]>(this.entries.Count, StringComparer.Ordinal);
            foreach (var (key, path) in this.entries)
            {
                var arr = new float[path.Count * 3];
                for (var i = 0; i < path.Count; i++)
                {
                    arr[(i * 3) + 0] = path[i].X;
                    arr[(i * 3) + 1] = path[i].Y;
                    arr[(i * 3) + 2] = path[i].Z;
                }

                flat[key] = arr;
            }

            File.WriteAllText(this.file, JsonSerializer.Serialize(flat));
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 寻路缓存写盘失败");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(this.file))
                return;

            var text = File.ReadAllText(this.file);
            if (string.IsNullOrWhiteSpace(text))
                return;

            var flat = JsonSerializer.Deserialize<Dictionary<string, float[]>>(text);
            if (flat == null)
                return;

            foreach (var (key, arr) in flat)
            {
                if (arr == null || arr.Length < 6 || arr.Length % 3 != 0)
                    continue;

                var path = new List<Vector3>(arr.Length / 3);
                for (var i = 0; i + 2 < arr.Length; i += 3)
                    path.Add(new Vector3(arr[i], arr[i + 1], arr[i + 2]));

                this.entries[key] = path;
                this.order.Enqueue(key);
            }

            this.log.Information($"[TribalCall] 读到寻路缓存 {this.entries.Count} 条");
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 寻路缓存读取失败，按空缓存处理");
        }
    }
}
