using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TribalCall;

/// <summary>
/// 蛮族日常限额。每天 12 个，所有部族共用——不是每个部族 3 个。
///
/// 游戏里那一行「友好部族任务受理限额 · 今日剩余限额」读的就是 QuestManager 这个值，
/// 接任务的瞬间就已经扣掉了。所以直接读它，比去数任务列表靠谱：
/// 列表只显示当前部族能接的，限额用完之后列表直接是空的，看谁都是空。
/// </summary>
public sealed unsafe class Allowance
{
    /// <summary>每日上限，固定 12，游戏里没得改。</summary>
    public const int Max = 12;

    private readonly IClientState clientState;
    private readonly IObjectTable objects;

    public Allowance(IClientState clientState, IObjectTable objects)
    {
        this.clientState = clientState;
        this.objects = objects;
    }

    /// <summary>今天还能接几个。读不到（标题画面、读条中、没进游戏）时返回 -1。</summary>
    public int Remaining
    {
        get
        {
            // 标题画面 / 读条 / 刚登录还没角色时，QuestManager 是没建好的。
            // 每帧硬读会踩到空指针——这类「读游戏内存」的崩法在别的插件上已经见识过了，
            // 所以宁可不显示，也不去赌那一帧。
            if (!this.clientState.IsLoggedIn || this.objects.LocalPlayer == null)
                return -1;

            try
            {
                var manager = QuestManager.Instance();
                if (manager == null)
                    return -1;

                var raw = manager->GetBeastTribeAllowance();

                // 正常只可能是 0-12。超出说明读到的是没初始化的内存，
                // 这时候宁可说「不知道」，也不能说「用完了」——后者会让插件直接收工不干活。
                if (raw > Max)
                    return -1;

                return (int)raw;
            }
            catch
            {
                return -1;
            }
        }
    }

    public bool Known => this.Remaining >= 0;

    /// <summary>今天已经接了几个（12 - 剩余）。</summary>
    public int Used
    {
        get
        {
            var remaining = this.Remaining;
            return remaining < 0 ? -1 : Max - remaining;
        }
    }

    /// <summary>离下次重置还有多久。每日重置 15:00 UTC，北京时间 23:00。</summary>
    public static TimeSpan UntilReset
    {
        get
        {
            var now = DateTime.UtcNow;
            var reset = now.Date.AddHours(15);
            if (reset <= now)
                reset = reset.AddDays(1);

            return reset - now;
        }
    }

    /// <summary>「3 小时 12 分后重置」这种给人看的说法。</summary>
    public static string ResetText
    {
        get
        {
            var span = UntilReset;
            return span.TotalHours >= 1
                ? $"{(int)span.TotalHours} 小时 {span.Minutes} 分后重置"
                : $"{span.Minutes} 分后重置";
        }
    }
}
