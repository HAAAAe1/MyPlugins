using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace TribalCall;

/// <summary>
/// 最小输出：只按热键栏第一页的 1 / 2 / 3。
///
/// 不做任何循环判断——连击自然由游戏自己管：1 打完 2 才可用，2 打完 3 才可用，
/// 所以「从 1 试到 3，第一个可用的就按下去」本身就是正确的连击。
/// 生产/采集职业的热键栏 1 是制作或采集技能，但那时候附近没有敌对目标，不会触发。
///
/// 为什么读热键栏而不是写死技能 ID：不同职业的 123 完全不同，
/// 而玩家已经把要按的键摆在热键栏上了，读它就是「按 123」这件事本身。
/// </summary>
public sealed unsafe class Combat
{
    /// <summary>只打这么近的敌人。太远的交给玩家自己走过去。</summary>
    private const float MaxTargetDistance = 25f;

    /// <summary>两次尝试之间隔多久。GCD 由 GetActionStatus 把着，这里只是别每帧都去问。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IPluginLog log;

    private DateTime nextTryAt = DateTime.MinValue;
    private DateTime lastActionAt = DateTime.MinValue;

    public Combat(IObjectTable objects, ICondition condition, IPluginLog log)
    {
        this.objects = objects;
        this.condition = condition;
        this.log = log;
    }

    /// <summary>最近按出去的是哪个键、哪个技能，界面上显示用。</summary>
    public string LastAction { get; private set; } = "还没有";

    /// <summary>上一次按出技能的时间，界面显示「多久没输出了」。</summary>
    public DateTime LastActionAt => this.lastActionAt;

    public void Tick(Config config, bool allow)
    {
        if (!config.AutoAttack || !allow)
            return;

        var now = DateTime.UtcNow;
        if (now < this.nextTryAt)
            return;

        this.nextTryAt = now + Interval;

        if (!this.CanAct())
            return;

        var target = this.PickTarget();
        if (target == null)
            return;

        var module = RaptureHotbarModule.Instance();
        var actions = ActionManager.Instance();
        if (module == null || actions == null)
            return;

        var hotbars = module->StandardHotbars;
        if (hotbars.Length == 0)
            return;

        var slots = hotbars[0].Slots;

        for (var i = 0; i < 3 && i < slots.Length; i++)
        {
            var slot = slots[i];

            // 空格子、宏、道具都跳过：宏没法从这儿判断它做什么，按错了更麻烦。
            // 1 是 HotbarSlotType.Action（这个枚举在 ClientStructs 里没有命名空间，
            // 直接写枚举名会找不到类型，所以按值比较）。
            if (slot.CommandId == 0 || (byte)slot.CommandType != 1)
                continue;

            var id = slot.CommandId;

            // 0 = 现在就能按。冷却中、连击没接上、距离不够、资源不足都会返回非 0，
            // 所以这一句同时把 GCD 和连击窗口一起管住了。
            if (actions->GetActionStatus(ActionType.Action, id) != 0)
                continue;

            this.Face(target);

            if (!actions->UseAction(ActionType.Action, id))
                continue;

            this.lastActionAt = now;
            this.LastAction = $"热键栏 {i + 1}（技能 {id}）";
            return;
        }
    }

    /// <summary>过场、对话、制作、采集、死亡这些时候一律不按，免得把手动操作搅乱。</summary>
    private bool CanAct()
    {
        return !this.condition[ConditionFlag.BetweenAreas]
               && !this.condition[ConditionFlag.OccupiedInCutSceneEvent]
               && !this.condition[ConditionFlag.WatchingCutscene]
               && !this.condition[ConditionFlag.OccupiedInQuestEvent]
               && !this.condition[ConditionFlag.OccupiedInEvent]
               && !this.condition[ConditionFlag.Crafting]
               && !this.condition[ConditionFlag.Gathering]
               && !this.condition[ConditionFlag.Unconscious]
               && !this.condition[ConditionFlag.Mounted];
    }

    private IBattleNpc? PickTarget()
    {
        var player = this.objects.LocalPlayer;
        if (player == null)
            return null;

        var best = default(IBattleNpc);
        var bestDistance = MaxTargetDistance;

        foreach (var obj in this.objects)
        {
            if (obj is not IBattleNpc npc)
                continue;

            // 只打真正的敌人：不碰友军、宠物、场景物件
            if (npc.BattleNpcKind != BattleNpcSubKind.Combatant)
                continue;

            if (npc.CurrentHp == 0 || !npc.IsTargetable)
                continue;

            var distance = Vector3.Distance(npc.Position, player.Position);
            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            best = npc;
        }

        return best;
    }

    /// <summary>
    /// 把目标切过去。转身交给游戏自己的「自动面向目标」——
    /// 玩家关掉那个选项的话，按技能会提示「没有面对目标」，这里不硬掰。
    /// </summary>
    private void Face(IBattleNpc target)
    {
        var system = TargetSystem.Instance();
        if (system == null)
            return;

        var targetPtr = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Address;
        if (targetPtr == null)
            return;

        // 已经是这个目标就别重复设，否则会一直打断玩家自己切目标
        if (system->Target == targetPtr)
            return;

        system->Target = targetPtr;
    }
}
