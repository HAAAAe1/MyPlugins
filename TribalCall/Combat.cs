using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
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
///
/// 为什么读热键栏而不是写死技能 ID：不同职业的 123 完全不同，
/// 而玩家已经把要按的键摆在热键栏上了，读它就是「按 123」这件事本身。
/// </summary>
public sealed unsafe class Combat
{
    /// <summary>只打这么近的敌人，太远的交给玩家自己走过去。</summary>
    private const float MaxTargetDistance = 25f;

    /// <summary>读几个格子。默认 3，够连击用。</summary>
    private const int SlotCount = 3;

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

    /// <summary>最近一次没按出去的原因。排查「站着不打」就看这一行。</summary>
    public string LastSkip { get; private set; } = "还没跑过";

    public void Tick(Config config, bool allow)
    {
        if (!config.AutoAttack)
        {
            this.LastSkip = "自动输出开关是关的";
            return;
        }

        if (!allow)
        {
            this.LastSkip = "当前阶段不打（传送/换装/准备中）";
            return;
        }

        var now = DateTime.UtcNow;
        if (now < this.nextTryAt)
            return;

        this.nextTryAt = now + Interval;

        if (!this.CanAct(out var blocked))
        {
            this.LastSkip = blocked;
            return;
        }

        var target = this.PickTarget();
        if (target == null)
        {
            this.LastSkip = $"附近 {MaxTargetDistance:F0} 米内没有可打的敌人";
            return;
        }

        var module = RaptureHotbarModule.Instance();
        var actions = ActionManager.Instance();
        if (module == null || actions == null)
        {
            this.LastSkip = "读不到热键栏 / 技能管理器";
            return;
        }

        var hotbars = module->StandardHotbars;
        if (hotbars.Length == 0)
        {
            this.LastSkip = "读不到热键栏";
            return;
        }

        // 先把目标切好再问「能不能按」。
        // 反过来的话，身上没选目标时 GetActionStatus 全是「没有目标」，
        // 三格全被打回、于是永远走不到切目标那一步——表现就是站怪面前一动不动。
        this.Face(target);

        var slots = hotbars[0].Slots;
        var reason = new StringBuilder();
        var pressed = false;

        for (var i = 0; i < SlotCount && i < slots.Length; i++)
        {
            var slot = slots[i];

            // 空格子、宏、道具都跳过：宏没法从这儿判断它做什么，按错了更麻烦。
            // 1 是 HotbarSlotType.Action（这个枚举在 ClientStructs 里没有命名空间，
            // 直接写枚举名会找不到类型，所以按值比较）。
            if (slot.CommandId == 0 || (byte)slot.CommandType != 1)
            {
                reason.Append($"{i + 1}:[{(slot.CommandId == 0 ? "空" : $"类型{(byte)slot.CommandType}")}] ");
                continue;
            }

            var id = slot.CommandId;

            // 0 = 现在就能按。冷却中、连击没接上、距离不够、资源不足都会返回非 0，
            // 所以这一句同时把 GCD 和连击窗口一起管住了。
            var status = actions->GetActionStatus(ActionType.Action, id, target.GameObjectId);
            if (status != 0)
            {
                reason.Append($"{i + 1}:{id} 状态{status} ");
                continue;
            }

            if (!actions->UseAction(ActionType.Action, id, target.GameObjectId))
            {
                reason.Append($"{i + 1}:{id} 按下被拒 ");
                continue;
            }

            this.lastActionAt = now;
            this.LastAction = $"热键栏 {i + 1}（技能 {id}）→ {target.Name}";
            this.LastSkip = "刚刚按出去了";
            pressed = true;
            break;
        }

        if (!pressed)
            this.LastSkip = $"目标 {target.Name}，但 1-3 都按不了：{reason}";
    }

    /// <summary>过场、对话、制作、采集、死亡这些时候一律不按，免得把手动操作搅乱。</summary>
    private bool CanAct(out string blocked)
    {
        blocked = string.Empty;

        if (this.condition[ConditionFlag.BetweenAreas])
        {
            blocked = "正在过图";
            return false;
        }

        // 注意：这里故意不放 OccupiedInEvent / OccupiedInQuestEvent。
        // 蛮族任务的战斗大多就是「事件战斗」，那两个标记经常是开着的，
        // 挡掉它们等于在最该打的时候不打。
        if (this.condition[ConditionFlag.OccupiedInCutSceneEvent]
            || this.condition[ConditionFlag.WatchingCutscene])
        {
            blocked = "过场动画中";
            return false;
        }

        if (this.condition[ConditionFlag.Crafting])
        {
            blocked = "制作中";
            return false;
        }

        if (this.condition[ConditionFlag.Gathering])
        {
            blocked = "采集中";
            return false;
        }

        if (this.condition[ConditionFlag.Unconscious])
        {
            blocked = "躺了";
            return false;
        }

        if (this.condition[ConditionFlag.Mounted])
        {
            blocked = "骑在坐骑上";
            return false;
        }

        return true;
    }

    private IBattleNpc? PickTarget()
    {
        var player = this.objects.LocalPlayer;
        if (player == null)
            return null;

        // 已经手动选中的敌人在范围内就直接打它，免得跟玩家的选择打架
        var current = this.objects.SearchById(player.TargetObjectId) as IBattleNpc;
        if (current != null && this.IsHostile(current, player.Position, player.GameObjectId))
            return current;

        var best = default(IBattleNpc);
        var bestDistance = MaxTargetDistance;

        foreach (var obj in this.objects)
        {
            if (obj is not IBattleNpc npc)
                continue;

            var distance = Vector3.Distance(npc.Position, player.Position);
            if (distance >= bestDistance)
                continue;

            if (!this.IsHostile(npc, player.Position, player.GameObjectId))
                continue;

            bestDistance = distance;
            best = npc;
        }

        return best;
    }

    /// <summary>
    /// 是不是该打的：活的、可选中、不是自己的召唤物。
    /// 这里不再卡 BattleNpcKind == Combatant —— 蛮族任务的怪有些挂的是别的子类型，
    /// 卡太死就会出现「明明站在怪面前却找不到目标」。
    /// </summary>
    private bool IsHostile(IBattleNpc npc, Vector3 playerPosition, ulong playerId)
    {
        if (npc.CurrentHp == 0 || !npc.IsTargetable)
            return false;

        if (npc.OwnerId != 0 && npc.OwnerId == playerId)
            return false;

        return Vector3.Distance(npc.Position, playerPosition) < MaxTargetDistance;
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
        if (system->Target != targetPtr)
            system->Target = targetPtr;

        // 软目标也一起设上，有些技能判定吃这个
        if (system->SoftTarget != targetPtr)
            system->SoftTarget = targetPtr;
    }

    /// <summary>
    /// 一行行把「为什么不打」摊开。排查问题时直接 /tc combat 看这个。
    /// </summary>
    public List<string> Diagnose(bool allow)
    {
        var lines = new List<string>();
        var player = this.objects.LocalPlayer;

        lines.Add($"阶段允许 {allow} · 最近状态：{this.LastSkip}");
        lines.Add($"上次按出：{this.LastAction}"
                  + (this.lastActionAt == DateTime.MinValue
                      ? string.Empty
                      : $"（{(DateTime.UtcNow - this.lastActionAt).TotalSeconds:F0} 秒前）"));

        if (player == null)
        {
            lines.Add("读不到本地玩家");
            return lines;
        }

        lines.Add($"条件：过图{Flag(ConditionFlag.BetweenAreas)} 过场{Flag(ConditionFlag.OccupiedInCutSceneEvent)}"
                  + $" 制作{Flag(ConditionFlag.Crafting)} 采集{Flag(ConditionFlag.Gathering)}"
                  + $" 死亡{Flag(ConditionFlag.Unconscious)} 坐骑{Flag(ConditionFlag.Mounted)}"
                  + $" 事件{Flag(ConditionFlag.OccupiedInEvent)} 战斗中{Flag(ConditionFlag.InCombat)}");

        var target = this.PickTarget();
        lines.Add(target == null
            ? "目标：25 米内没有可选敌人"
            : $"目标：{target.Name} 距离 {Vector3.Distance(target.Position, player.Position):F1} 米"
              + $" HP {target.CurrentHp}/{target.MaxHp}");

        var module = RaptureHotbarModule.Instance();
        var actions = ActionManager.Instance();
        if (module == null || actions == null)
        {
            lines.Add("读不到热键栏");
            return lines;
        }

        var slots = module->StandardHotbars[0].Slots;
        var sb = new StringBuilder("热键栏1 1-3：");

        for (var i = 0; i < SlotCount && i < slots.Length; i++)
        {
            var slot = slots[i];
            if (slot.CommandId == 0)
            {
                sb.Append($"{i + 1}[空] ");
                continue;
            }

            if ((byte)slot.CommandType != 1)
            {
                sb.Append($"{i + 1}[类型{(byte)slot.CommandType} #{slot.CommandId}] ");
                continue;
            }

            var status = target == null
                ? uint.MaxValue
                : actions->GetActionStatus(ActionType.Action, slot.CommandId, target.GameObjectId);
            sb.Append($"{i + 1}[技能 {slot.CommandId} 状态 {(status == uint.MaxValue ? -1 : (int)status)}] ");
        }

        lines.Add(sb.ToString());
        return lines;

        string Flag(ConditionFlag flag) => this.condition[flag] ? "✓" : "·";
    }
}
