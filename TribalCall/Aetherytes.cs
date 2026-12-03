using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace TribalCall;

/// <summary>
/// 「同一张地图里，离接取点最近的以太之光」。
///
/// 之前是写死行号的，凭手感挑——挑出来的经常不是最近的（有的直接指到了主城大水晶），
/// 表现就是传到几十公里外再飞过去。这里改成翻表：
/// Aetheryte 表里筛出 <c>Territory == 部族地图</c> 且 <c>IsAetheryte == true</c> 的条目，
/// 用它们的 Level 坐标算平面距离，取最小的那个。
///
/// 只认大水晶（IsAetheryte）：Lifestream 的 Teleport 传不了城内小以太，
/// 小以太离得再近也用不上。
/// </summary>
public sealed class Aetherytes
{
    private readonly IDataManager data;
    private readonly IPluginLog log;

    /// <summary>按部族名缓存，查表只在第一次跑的时候做。</summary>
    private readonly Dictionary<string, (uint Id, string Name)> cache = new();

    public Aetherytes(IDataManager data, IPluginLog log)
    {
        this.data = data;
        this.log = log;
    }

    /// <summary>最近的大水晶；查不到（表读不到 / 这张图没有大水晶）返回 null。</summary>
    public (uint Id, string Name)? For(Tribe tribe)
    {
        // 手动钉死的传送点优先，连表都不用查。
        if (tribe.AetheryteOverride != 0)
            return (tribe.AetheryteOverride, tribe.AetheryteName);

        if (this.cache.TryGetValue(tribe.Name, out var cached))
            return cached;

        try
        {
            var sheet = this.data.GetExcelSheet<Aetheryte>();
            if (sheet == null)
                return null;

            (uint Id, string Name)? best = null;
            var bestDistance = float.MaxValue;

            foreach (var row in sheet)
            {
                if (!row.IsAetheryte)
                    continue;

                if (row.Territory.RowId != tribe.TerritoryId)
                    continue;

                // 一条以太之光可能挂多个 Level（多层地图），取离得最近的那一层来算
                var levels = row.Level;
                var nearestLevel = float.MaxValue;

                for (var i = 0; i < levels.Count; i++)
                {
                    var level = levels[i].Value;
                    var dx = level.X - tribe.X;
                    var dz = level.Z - tribe.Z;
                    var distance = (dx * dx) + (dz * dz);

                    if (distance < nearestLevel)
                        nearestLevel = distance;
                }

                if (nearestLevel >= bestDistance)
                    continue;

                bestDistance = nearestLevel;
                best = (row.RowId, row.PlaceName.Value.Name.ToString());
            }

            if (best == null)
            {
                this.log.Warning($"[TribalCall] {tribe.PlaceName} 没查到同图的大水晶，退回内置值");
                return null;
            }

            this.log.Information($"[TribalCall] {tribe.ShortName} 最近的以太之光：{best.Value.Name}（#{best.Value.Id}，约 {MathF.Sqrt(bestDistance):F0} 米）");
            this.cache[tribe.Name] = best.Value;
            return best;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 查以太之光表失败，退回内置值");
            return null;
        }
    }
}
