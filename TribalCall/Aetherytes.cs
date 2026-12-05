using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace TribalCall;

/// <summary>
/// 「同一张地图里，离接取点最近的以太之光」。
///
/// Aetheryte 表里筛出 <c>Territory == 部族地图</c> 且 <c>IsAetheryte == true</c> 的条目，
/// 用它们的 Level 坐标算平面距离，取最小的那个。
///
/// 只认大水晶（IsAetheryte）：Lifestream 的 Teleport 传不了城内小以太，
/// 小以太离得再近也用不上。
///
/// 注意：<c>row.Level[i].Value</c> 在部分客户端会抛 InvalidOperationException
/// （RowRef 的 Excel 模块没挂上），以前整段查表就是死在这里，每次都退到内置行号。
/// 现在统一走 <c>TryGetValue</c>，取不到就跳过这一层，不再让异常把整张表废掉。
/// </summary>
public sealed class Aetherytes
{
    private readonly IDataManager data;
    private readonly IPluginLog log;

    /// <summary>按部族名缓存，查表只在第一次跑的时候做。</summary>
    private readonly Dictionary<string, Choice> cache = new();

    public Aetherytes(IDataManager data, IPluginLog log)
    {
        this.data = data;
        this.log = log;
    }

    /// <summary>挑中的以太之光。</summary>
    /// <param name="Id">行号，喂给 Lifestream.Teleport。</param>
    /// <param name="Name">地名，命令兜底时用。</param>
    /// <param name="Distance">与接取点的平面距离（米）。</param>
    /// <param name="Pinned">是不是部族清单里手动钉死的。</param>
    public readonly record struct Choice(uint Id, string Name, float Distance, bool Pinned);

    /// <summary>最近的大水晶；查不到（表读不到 / 这张图没有大水晶）返回 null。</summary>
    public (uint Id, string Name)? For(Tribe tribe)
    {
        var choice = this.Resolve(tribe);
        return choice == null ? null : (choice.Value.Id, choice.Value.Name);
    }

    /// <summary>完整信息，给 /tc tp 核对用。</summary>
    public Choice? Resolve(Tribe tribe)
    {
        // 手动钉死的传送点优先，连表都不用查。
        if (tribe.AetheryteOverride != 0)
            return new Choice(tribe.AetheryteOverride, tribe.AetheryteName, 0f, true);

        if (this.cache.TryGetValue(tribe.Name, out var cached))
            return cached;

        try
        {
            var sheet = this.data.GetExcelSheet<Aetheryte>();
            if (sheet == null)
                return null;

            Choice? best = null;

            foreach (var row in sheet)
            {
                if (!row.IsAetheryte)
                    continue;

                if (row.Territory.RowId != tribe.TerritoryId)
                    continue;

                var distance = NearestLevelDistance(row, tribe);
                if (distance == null)
                    continue;

                if (best != null && distance.Value >= best.Value.Distance)
                    continue;

                best = new Choice(row.RowId, NameOf(row, tribe), distance.Value, false);
            }

            if (best == null)
            {
                this.log.Warning($"[TribalCall] {tribe.PlaceName} 没查到同图的大水晶，退回内置值");
                return null;
            }

            this.log.Information(
                $"[TribalCall] {tribe.ShortName} 最近的以太之光：{best.Value.Name}"
                + $"（#{best.Value.Id}，约 {best.Value.Distance:F0} 米）");

            this.cache[tribe.Name] = best.Value;
            return best;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 查以太之光表失败，退回内置值");
            return null;
        }
    }

    /// <summary>
    /// 一条以太之光可能挂多个 Level（多层地图），取离接取点最近的那一层。
    /// 所有层都取不到就返回 null，让上层跳过这一条。
    /// </summary>
    private static float? NearestLevelDistance(Aetheryte row, Tribe tribe)
    {
        var levels = row.Level;
        float? best = null;

        for (var i = 0; i < levels.Count; i++)
        {
            // TryGetValue 内部走 ValueNullable，取不到返回 false，不会抛。
            if (!levels[i].TryGetValue(out var level))
                continue;

            var dx = level.X - tribe.X;
            var dz = level.Z - tribe.Z;
            var squared = (dx * dx) + (dz * dz);

            if (best == null || squared < best.Value)
                best = squared;
        }

        return best == null ? null : MathF.Sqrt(best.Value);
    }

    private static string NameOf(Aetheryte row, Tribe tribe)
    {
        try
        {
            if (row.PlaceName.TryGetValue(out var place))
            {
                var name = place.Name.ToString();
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }
        catch
        {
            // 地名读不出来不影响传送，用清单里的名字兜底
        }

        return tribe.AetheryteName;
    }
}
