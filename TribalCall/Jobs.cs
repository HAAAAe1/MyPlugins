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

            if (module->CurrentGearsetIndex == index)
                return true; // 已经穿着，别白切一次（会掉 buff、断坐骑）

            module->EquipGearset(index);
            this.log.Information($"[TribalCall] 切套装 #{gearsetId}（索引 {index}）");
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, $"[TribalCall] 切套装 #{gearsetId} 失败");
            return false;
        }
    }
}
