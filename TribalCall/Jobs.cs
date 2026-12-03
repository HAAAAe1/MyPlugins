using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace TribalCall;

/// <summary>
/// 切职业——其实是「切套装」。游戏里没有「切到战士」这种直接操作，
/// 换的是套装列表里的第 N 套，职业跟着套装走。
///
/// 走的是 <c>RaptureGearsetModule.EquipGearset</c>，不是 <c>/gearset change</c> 命令：
/// 命令名和参数写法看客户端语言，英文别名在国服不一定留着；结构体方法不看语言。
///
/// 判定切完没切完，看 <c>CurrentGearsetIndex</c> 有没有变成目标值——
/// 这比看职业行号可靠：同一职业的不同配装也算切换成功。
/// </summary>
public sealed unsafe class Jobs
{
    private readonly IObjectTable objects;
    private readonly IPluginLog log;

    public Jobs(IObjectTable objects, IPluginLog log)
    {
        this.objects = objects;
        this.log = log;
    }

    /// <summary>当前穿的是第几套（0 起）。读不到返回 -1。</summary>
    public int CurrentGearsetIndex
    {
        get
        {
            if (this.objects.LocalPlayer == null)
                return -1;

            try
            {
                var module = RaptureGearsetModule.Instance();
                return module == null ? -1 : module->CurrentGearsetIndex;
            }
            catch
            {
                return -1;
            }
        }
    }

    /// <summary>游戏里一共有几套（含空位）。读不到返回 -1。</summary>
    public int GearsetCount
    {
        get
        {
            try
            {
                var module = RaptureGearsetModule.Instance();
                return module == null ? -1 : module->NumGearsets;
            }
            catch
            {
                return -1;
            }
        }
    }

    /// <summary>玩家当前职业 id（ClassJob 行号）。读不到返回 0。</summary>
    public byte PlayerJobId
    {
        get
        {
            var player = this.objects.LocalPlayer;
            return player == null ? (byte)0 : (byte)player.ClassJob.RowId;
        }
    }

    /// <summary>
    /// 这一套是不是正穿在身上：索引对，**并且**套装里的职业等于当前职业。
    ///
    /// 只看 <c>CurrentGearsetIndex</c> 会误判——那是「上一次用套装切过去的索引」，
    /// 玩家自己换武器换职业之后它不更新。做完战斗部族手动换成采集职业，索引还停在第 10 套，
    /// 插件就以为「已经穿着」，到了采集部族一样不切。必须再比一次职业。
    /// </summary>
    public bool IsWearing(int gearsetId)
    {
        if (gearsetId <= 0)
            return false;

        try
        {
            var module = RaptureGearsetModule.Instance();
            if (module == null)
                return false;

            var index = gearsetId - 1;
            if (module->CurrentGearsetIndex != index)
                return false;

            var entry = module->GetGearset(index);
            if (entry == null)
                return false;

            return entry->ClassJob == this.PlayerJobId;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>这一套是什么职业，给诊断用。</summary>
    public string Describe(int gearsetId)
    {
        if (gearsetId <= 0)
            return "未配置";

        try
        {
            var module = RaptureGearsetModule.Instance();
            if (module == null)
                return "读不到套装表";

            var index = gearsetId - 1;
            var entry = module->GetGearset(index);
            if (entry == null)
                return "空位";

            var job = (byte)entry->ClassJob;
            var worn = index == module->CurrentGearsetIndex ? "（正穿着）" : string.Empty;
            return $"#{gearsetId} 职业{job}{worn}";
        }
        catch
        {
            return "读不出";
        }
    }

    /// <summary>切到第 <paramref name="gearsetId"/> 套（1 起，跟游戏套装列表的序号对上）。</summary>
    public bool Equip(int gearsetId)
    {
        if (gearsetId <= 0 || this.objects.LocalPlayer == null)
            return false;

        try
        {
            var module = RaptureGearsetModule.Instance();
            if (module == null)
                return false;

            // 结构体用的是 0 起的索引：游戏里显示的 #N 就是索引 N-1。
            // 之前直接把手填的 #N 递进去，结果每个都往后错一位（填 10 切到 11）。
            var index = gearsetId - 1;

            if (module->NumGearsets > 0 && index >= module->NumGearsets)
            {
                this.log.Warning($"[TribalCall] 套装 #{gearsetId} 超出范围（共 {module->NumGearsets} 套）");
                return false;
            }

            // 索引和职业都对才算穿着。只比索引会被「上次套装的索引」骗过去。
            if (this.IsWearing(gearsetId))
                return true;

            module->EquipGearset(index);
            this.log.Information(
                $"[TribalCall] 切套装 #{gearsetId}（索引 {index}）：当前索引 {module->CurrentGearsetIndex + 1}、"
                + $"当前职业 {this.PlayerJobId} → 目标职业 {this.Describe(gearsetId)}");
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, $"[TribalCall] 切套装 #{gearsetId} 失败");
            return false;
        }
    }
}
