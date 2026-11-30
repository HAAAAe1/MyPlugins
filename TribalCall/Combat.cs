using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace TribalCall;

/// <summary>
/// 最小输出：按热键栏 1 号栏的 1 / 2 / 3。
///
/// 0.2.0 换了主通道：以前走 GetActionStatus + UseAction 自己拼参数，
/// 那一套在这一局里从头到尾没成功过一次——日志证明连「找到目标」都没走到。
/// 现在直接调 <c>RaptureHotbarModule.ExecuteSlot</c>，就是游戏自己「按下这一格」，
/// 判定（GCD、距离、面向、连击）全部交给游戏，等于真的按了键盘。
///
/// 精确路径保留在后面：先读格子判断状态，能用就 UseAction；
/// 判断不出来（或者全被判不可用）就退回硬按，每 0.8 秒按一次。
///
/// 目标：已经手选的就用它；没选才去附近找战斗 NPC。
/// 以前只认 IBattleNpc，而蛮族任务的怪在对象表里不一定挂这个类型，
/// 结果 60 米内 34 个对象、战斗 NPC 0 个——一个都抓不到。
/// </summary>
public sealed unsafe class Combat
{
    /// <summary>只打这么近的敌人。</summary>
    private const float MaxTargetDistance = 25f;

    /// <summary>每条热键栏读前三个格子。</summary>
    private const int SlotCount = 3;

    /// <summary>最多看 10 条标准热键栏。</summary>
    private const int BarCount = 10;

    /// <summary>两次尝试之间隔多久。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(120);

    /// <summary>硬按（不判状态、直接执行格子）的间隔，避免提示音刷屏。</summary>
    private static readonly TimeSpan HardPressInterval = TimeSpan.FromMilliseconds(800);

    /// <summary>下坐骑的间隔。</summary>
    private static readonly TimeSpan DismountInterval = TimeSpan.FromSeconds(2);

    /// <summary>同一句话最多多久念一次。</summary>
    private static readonly TimeSpan LogThrottle = TimeSpan.FromSeconds(3);

    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IPluginLog log;

    private DateTime nextTryAt = DateTime.MinValue;
    private DateTime lastActionAt = DateTime.MinValue;
    private DateTime lastComplainAt = DateTime.MinValue;
    private DateTime lastHardPressAt = DateTime.MinValue;
    private DateTime lastDismountAt = DateTime.MinValue;
    private string lastTrace = string.Empty;

    public Combat(IObjectTable objects, ICondition condition, IPluginLog log)
    {
        this.objects = objects;
        this.condition = condition;
        this.log = log;
    }

    /// <summary>最近按出去的是哪个键、哪个技能。</summary>
    public string LastAction { get; private set; } = "还没有";

    public DateTime LastActionAt => this.lastActionAt;

    /// <summary>最近一次没按出去的原因。</summary>
    public string LastSkip { get; private set; } = "还没跑过";

    public void Tick(Config config, bool allow)
    {
        if (!config.AutoAttack)
        {
            this.LastSkip = "自动输出开关是关的";
            this.Trace("跳过：自动输出开关关着（/tc attack 打开）");
            return;
        }

        if (!allow)
        {
            this.LastSkip = "当前阶段不打（传送/换装/准备中）";
            this.Trace("跳过：阶段不允许");
            return;
        }

        var now = DateTime.UtcNow;
        if (now < this.nextTryAt)
            return;

        this.nextTryAt = now + Interval;

        var player = this.objects.LocalPlayer;
        if (player == null)
        {
            this.LastSkip = "读不到本地玩家";
            return;
        }

        // 骑在坐骑上什么都按不了：先自己下来。蛮族任务跑图全靠坐骑，
        // 到点被怪围攻时人还挂在坐骑上，是上一批日志里最常见的一条。
        if (this.condition[ConditionFlag.Mounted])
        {
            this.TryDismount();
            this.LastSkip = "骑在坐骑上，正在下坐骑";
            this.Trace(this.LastSkip);
            return;
        }

        if (!this.CanAct(out var blocked))
        {
            this.LastSkip = blocked;
            this.Trace($"跳过：{blocked}");
            return;
        }

        var target = this.PickTarget();
        if (target == null)
        {
            this.LastSkip = $"附近 {MaxTargetDistance:F0} 米内没有可打的敌人";
            this.Trace($"没目标：{this.DescribeNearby()}");
            return;
        }

        var module = RaptureHotbarModule.Instance();
        var actions = ActionManager.Instance();
        if (module == null)
        {
            this.LastSkip = "读不到热键栏（RaptureHotbarModule.Instance() 为 null）";
            this.Trace(this.LastSkip);
            return;
        }

        var hotbars = module->StandardHotbars;
        if (hotbars.Length == 0)
        {
            this.LastSkip = "读不到热键栏（StandardHotbars 长度为 0）";
            this.Trace(this.LastSkip);
            return;
        }

        // 目标没切过去就切一下。已经是它就不再设，免得打断玩家自己切目标。
        if (player.TargetObjectId != target.GameObjectId)
            this.Face(target);

        var diag = new StringBuilder();
        var pressed = false;

        if (actions != null)
        {
            for (var b = 0; b < BarCount && b < hotbars.Length && !pressed; b++)
            {
                var barDiag = new StringBuilder();
                if (this.TryUseAction(actions, hotbars, b, target, now, barDiag))
                {
                    pressed = true;
                    break;
                }

                if (barDiag.Length > 0)
                    diag.Append($"栏{b + 1}[{barDiag.ToString().Trim()}] ");
            }
        }

        if (pressed)
            return;

        // 精确路径一格都按不出去 —— 退到「硬按」：
        // 直接执行热键栏里的那个格子，判定全交给游戏。
        if (this.HardPress(module, hotbars, now, target, out var hardDiag))
            return;

        this.LastSkip = $"目标 {target.Name}，按不了：{diag}{hardDiag}";
        this.Trace($"没按出去：{this.LastSkip}");
    }

    /// <summary>
    /// 精确路径：读格子里的技能 id，问状态，能用就按。
    /// 优点是不产生「技能还没准备好」的提示音。
    /// </summary>
    private bool TryUseAction(
        ActionManager* actions,
        Span<RaptureHotbarModule.Hotbar> hotbars,
        int barIndex,
        IGameObject target,
        DateTime now,
        StringBuilder diag)
    {
        var slots = hotbars[barIndex].Slots;

        for (var i = 0; i < SlotCount && i < slots.Length; i++)
        {
            var slot = slots[i];

            // 1 = HotbarSlotType.Action。只认技能，宏/道具/坐骑不碰。
            if (slot.CommandId == 0 || (byte)slot.CommandType != 1)
                continue;

            var id = actions->GetAdjustedActionId(slot.CommandId);
            if (id == 0)
                id = slot.CommandId;

            var status = actions->GetActionStatus(ActionType.Action, id, target.GameObjectId);
            if (status != 0)
            {
                diag.Append($"{i + 1}:{id} 状态{status} ");
                continue;
            }

            if (!actions->UseAction(ActionType.Action, id, target.GameObjectId))
            {
                diag.Append($"{i + 1}:{id} 按下被拒 ");
                continue;
            }

            this.Record($"精确 栏{barIndex + 1} 格{i + 1}（技能 {id}）", target, now);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 硬按：找到第一条真有技能的热键栏，直接执行第 1 格。
    /// 这就是「假装按了一下」。判状态全失败时的兜底，0.8 秒最多一次。
    /// </summary>
    private bool HardPress(
        RaptureHotbarModule* module,
        Span<RaptureHotbarModule.Hotbar> hotbars,
        DateTime now,
        IGameObject target,
        out string diag)
    {
        diag = string.Empty;

        if ((now - this.lastHardPressAt) < HardPressInterval)
        {
            diag = "（硬按冷却中）";
            return false;
        }

        // 只按 1 号栏的前三格：ExecuteSlotById 的第一个参数语义在客户端版本之间
        // 有 hotbarId / HotbarType 两种解释，传 0 两种都对，传 1 可能按到交叉栏。
        var slots0 = hotbars[0].Slots;

        for (byte i = 0; i < SlotCount && i < slots0.Length; i++)
        {
            var slot = slots0[i];
            if (slot.CommandId == 0 || (byte)slot.CommandType != 1)
                continue;

            this.lastHardPressAt = now;
            module->ExecuteSlotById(0, i);
            this.Record($"硬按 1 号栏 格{i + 1}（格子 {slot.CommandId}）", target, now);
            return true;
        }

        diag = "（热键栏前 3 格没有技能）";
        return false;
    }

    private void Record(string how, IGameObject? target, DateTime now)
    {
        this.lastActionAt = now;
        this.LastAction = $"{how} → {target?.Name ?? "当前目标"}";
        this.LastSkip = "刚刚按出去了";

        var player = this.objects.LocalPlayer;
        var distance = player == null || target == null ? -1f : Vector3.Distance(target.Position, player.Position);
        this.log.Information($"[TribalCall] 按出 {how} → {target?.Name ?? "当前目标"}（{(distance < 0 ? "?" : $"{distance:F1}")} 米）");
    }

    private void TryDismount()
    {
        if ((DateTime.UtcNow - this.lastDismountAt) < DismountInterval)
            return;

        this.lastDismountAt = DateTime.UtcNow;

        var actions = ActionManager.Instance();
        if (actions != null)
        {
            // 9 = 下坐骑（GeneralAction）
            actions->UseAction(ActionType.GeneralAction, 9);
            this.log.Information("[TribalCall] 骑在坐骑上，按了下坐骑");
        }
    }

    /// <summary>过场、制作、采集、死亡这些时候一律不按。</summary>
    private bool CanAct(out string blocked)
    {
        blocked = string.Empty;

        if (this.condition[ConditionFlag.BetweenAreas])
        {
            blocked = "正在过图";
            return false;
        }

        // 故意不放 OccupiedInEvent / OccupiedInQuestEvent：
        // 蛮族任务的战斗大多就是事件战斗，挡掉等于在最该打的时候不打。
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

        return true;
    }

    private IGameObject? PickTarget()
    {
        var player = this.objects.LocalPlayer;
        if (player == null)
            return null;

        // 手选的目标优先，不做类型限制——玩家点谁就打谁。
        // 蛮族任务的怪在对象表里不一定挂 BattleNpc，以前就死在这一步。
        if (player.TargetObjectId != 0)
        {
            var picked = this.objects.SearchById(player.TargetObjectId);
            if (picked != null
                && picked.IsTargetable
                && Vector3.Distance(picked.Position, player.Position) < MaxTargetDistance)
            {
                return picked;
            }
        }

        IGameObject? best = null;
        var bestDistance = MaxTargetDistance;

        foreach (var obj in this.objects)
        {
            if (obj.GameObjectId == player.GameObjectId || !obj.IsTargetable)
                continue;

            // 战斗 NPC 和事件物件都算：事件战斗里的怪常常是 EventObj。
            if (obj.ObjectKind is not (ObjectKind.BattleNpc or ObjectKind.EventObj))
                continue;

            // 只有战斗 NPC 有血条；血空了说明尸体，跳过。
            if (obj is IBattleNpc npc && npc.CurrentHp == 0)
                continue;

            var distance = Vector3.Distance(obj.Position, player.Position);
            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            best = obj;
        }

        return best;
    }

    /// <summary>把目标切过去。转身交给游戏自己的「自动面向目标」。</summary>
    private void Face(IGameObject target)
    {
        var system = TargetSystem.Instance();
        if (system == null)
            return;

        var targetPtr = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Address;
        if (targetPtr == null)
            return;

        system->Target = targetPtr;
    }

    private void Trace(string message)
    {
        if (string.Equals(message, this.lastTrace, StringComparison.Ordinal)
            && (DateTime.UtcNow - this.lastComplainAt) < LogThrottle)
        {
            return;
        }

        this.lastTrace = message;
        this.lastComplainAt = DateTime.UtcNow;
        this.log.Information($"[TribalCall] 战斗：{message}");
    }

    /// <summary>附近对象的类型分布，接不上目标时用。</summary>
    private string DescribeNearby()
    {
        var player = this.objects.LocalPlayer;
        if (player == null)
            return "读不到本地玩家";

        var kinds = new Dictionary<string, int>();
        var nearest = float.MaxValue;
        var nearestText = "无";

        foreach (var obj in this.objects)
        {
            var d = Vector3.Distance(obj.Position, player.Position);
            if (d > 60)
                continue;

            var kind = obj.ObjectKind.ToString();
            kinds[kind] = kinds.TryGetValue(kind, out var c) ? c + 1 : 1;

            if (d < nearest)
            {
                nearest = d;
                var hp = obj is IBattleNpc b ? b.CurrentHp.ToString() : "?";
                nearestText = $"{obj.Name}({kind},{d:F1}米,可选中={obj.IsTargetable},HP={hp})";
            }
        }

        var sb = new StringBuilder($"60 米内 {kinds.Values.Sum()} 个对象 [");
        foreach (var kv in kinds)
            sb.Append($"{kv.Key}={kv.Value} ");

        sb.Append($"] 最近：{nearestText} 当前目标 id={player.TargetObjectId}");
        return sb.ToString();
    }

    /// <summary>一行行把「为什么不打」摊开。/tc combat 直接看这个。</summary>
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

        lines.Add($"附近：{this.DescribeNearby()}");

        var target = this.PickTarget();
        var hpText = target is IBattleNpc bn ? $" HP {bn.CurrentHp}/{bn.MaxHp}" : string.Empty;
        lines.Add(target == null
            ? "目标：没有"
            : $"目标：{target.Name}（{target.ObjectKind}）距离 {Vector3.Distance(target.Position, player.Position):F1} 米{hpText}");

        var module = RaptureHotbarModule.Instance();
        var actions = ActionManager.Instance();
        if (module == null || actions == null)
        {
            lines.Add($"读不到热键栏：module={(module != null)} actions={(actions != null)}");
            return lines;
        }

        var hotbars = module->StandardHotbars;
        lines.Add($"StandardHotbars 长度 {hotbars.Length}");

        for (var b = 0; b < BarCount && b < hotbars.Length; b++)
        {
            var slots = hotbars[b].Slots;
            var sb = new StringBuilder($"栏{b + 1}：");
            var has = false;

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

                has = true;
                var adjusted = actions->GetAdjustedActionId(slot.CommandId);
                var status = target == null
                    ? uint.MaxValue
                    : actions->GetActionStatus(ActionType.Action, adjusted, target.GameObjectId);
                sb.Append($"{i + 1}[{slot.CommandId}→{adjusted} 状态{(status == uint.MaxValue ? -1 : (int)status)}] ");
            }

            if (has || b < 2)
                lines.Add(sb.ToString());
        }

        return lines;

        string Flag(ConditionFlag flag) => this.condition[flag] ? "✓" : "·";
    }
}
