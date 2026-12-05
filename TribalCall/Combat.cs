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

    /// <summary>同一句话最多多久念一次。</summary>
    private static readonly TimeSpan LogThrottle = TimeSpan.FromSeconds(3);

    private readonly IObjectTable objects;
    private readonly ICondition condition;
    private readonly IPluginLog log;

    private DateTime nextTryAt = DateTime.MinValue;
    private DateTime lastActionAt = DateTime.MinValue;
    private DateTime lastComplainAt = DateTime.MinValue;
    private DateTime lastHardPressAt = DateTime.MinValue;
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

    /// <summary>
    /// 每帧调一次。
    /// </summary>
    /// <param name="config">用户配置。</param>
    /// <param name="allow">这个阶段能不能碰技能（传送/换装/准备时不能）。</param>
    /// <param name="hunting">
    /// 允不允许主动索敌。由插件阶段决定：到了任务点（AtSpot）、任务做起来（Questing）
    /// 或者已经进战斗，都算。跑图（Walking）不算——那时候要能骑坐骑。
    ///
    /// 以前这里只看 ConditionFlag.InCombat，而任务点的怪大多是站桩的，
    /// 不主动咬人就永远不算进战斗，于是站在怪面前一动不动。
    /// </param>
    public void Tick(Config config, bool allow, bool hunting)
    {
        if (!config.AutoAttack)
        {
            this.LastSkip = "自动输出开关是关的";
            this.Trace("跳过：自动输出开关关着（/tc attack 打开）");
            return;
        }

        // 副本里一律不按。这里再挡一次：哪怕哪天有人把 allow 传成 true，
        // 只要身上有副本绑定，一格都不许按。
        if (this.condition[ConditionFlag.BoundByDuty]
            || this.condition[ConditionFlag.BoundByDuty56]
            || this.condition[ConditionFlag.BoundByDuty95]
            || this.condition[ConditionFlag.WaitingForDuty])
        {
            this.LastSkip = "在副本里，插件不按键";
            this.Trace("跳过：在副本里（插件一律不按）");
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

        // 骑在坐骑上一律不碰：不按技能，也不主动下马。
        // 跑图全靠坐骑，之前这里自动下马，人刚上马就被拽下来，一趟任务下来能下十几次。
        // 真被怪打了游戏会自己把人弄下来，轮不到我们管。
        if (this.condition[ConditionFlag.Mounted])
        {
            this.LastSkip = "骑在坐骑上，不打";
            return;
        }

        if (!this.CanAct(out var blocked))
        {
            this.LastSkip = blocked;
            this.Trace($"跳过：{blocked}");
            return;
        }

        // 到任务点、任务做起来、或者已经打起来了，才主动找怪。
        // 跑图时 hunting 是 false，附近有怪也不碰，坐骑能一直骑。
        var target = this.PickTarget(hunting, !config.FightOnlyInCombat);
        if (target == null)
        {
            this.LastSkip = hunting
                ? $"附近 {MaxTargetDistance:F0} 米内没有可打的敌人"
                : "还没到任务点，不动手";

            if (hunting)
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
        var hardDiag = string.Empty;
        if (actions != null && this.HardPress(actions, module, hotbars, now, target, out hardDiag))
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
    /// 硬按：找到 1 号栏里第一个不在冷却的技能，直接执行那一格。
    /// 这就是「假装按了一下」。判状态全失败时的兜底，0.8 秒最多一次。
    /// </summary>
    private bool HardPress(
        ActionManager* actions,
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
        var cooling = new StringBuilder();

        for (byte i = 0; i < SlotCount && i < slots0.Length; i++)
        {
            var slot = slots0[i];
            if (slot.CommandId == 0 || (byte)slot.CommandType != 1)
                continue;

            // 冷却中（含 GCD）就别按：按了也是白按，还会「叮」一声。
            var id = actions->GetAdjustedActionId(slot.CommandId);
            if (id == 0)
                id = slot.CommandId;

            if (actions->IsRecastTimerActive(ActionType.Action, id))
            {
                cooling.Append($"{i + 1}:{id} 冷却中 ");
                continue;
            }

            this.lastHardPressAt = now;
            module->ExecuteSlotById(0, i);
            this.Record($"硬按 1 号栏 格{i + 1}（格子 {slot.CommandId}）", target, now);
            return true;
        }

        diag = cooling.Length > 0
            ? $"（{cooling.ToString().Trim()}）"
            : "（热键栏前 3 格没有技能）";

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

    /// <summary>
    /// 挑一个能打的目标。
    ///
    /// 主动索敌只在 hunting 为真时做——到任务点、任务做起来、或者已经打起来了。
    /// 跑图（Walking）时 hunting 是 false，路边有怪也不理，坐骑能一路骑过去。
    /// 玩家亲手点中的怪任何时候都算，那是明确想打了。
    /// </summary>
    /// <param name="hunting">允不允许主动去找怪。</param>
    /// <param name="autoWhenIdle">关掉「只在打起来以后自动找怪」时，任何时候都自动找。</param>
    private IGameObject? PickTarget(bool hunting, bool autoWhenIdle)
    {
        var player = this.objects.LocalPlayer;
        if (player == null)
            return null;

        // 玩家亲手点的怪优先：点谁打谁，说明是想打了。
        var manual = this.ManualTarget(player);
        if (manual != null)
            return manual;

        // 没到任务点、又没亲手点：不碰。走到哪儿打到哪儿是上一版最大的毛病。
        if (!hunting && !autoWhenIdle)
            return null;

        IGameObject? best = null;
        var bestDistance = MaxTargetDistance;

        foreach (var obj in this.objects)
        {
            if (obj.GameObjectId == player.GameObjectId || !obj.IsTargetable)
                continue;

            if (!this.IsEnemy(obj))
                continue;

            var distance = Vector3.Distance(obj.Position, player.Position);
            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            best = obj;
        }

        return best;
    }

    /// <summary>玩家自己选中、并且确实该打的目标。选中任务 NPC 不算。</summary>
    private IGameObject? ManualTarget(IGameObject player)
    {
        if (player.TargetObjectId == 0)
            return null;

        var obj = this.objects.SearchById(player.TargetObjectId);
        if (obj == null || !obj.IsTargetable)
            return null;

        if (Vector3.Distance(obj.Position, player.Position) >= MaxTargetDistance)
            return null;

        return this.IsEnemy(obj) ? obj : null;
    }

    /// <summary>
    /// 是不是敌人：战斗 NPC 且还有血。
    ///
    /// 事件物件只在真的打起来以后才算（事件战斗的怪挂 EventObj），
    /// 平时地图上的任务标记、交互点也挂 EventObj，不能无条件当敌人——
    /// 否则站在任务点上对着任务物件按技能。
    /// </summary>
    private bool IsEnemy(IGameObject obj)
    {
        if (obj is IBattleNpc npc)
            return npc.CurrentHp > 0;

        return this.condition[ConditionFlag.InCombat] && obj.ObjectKind == ObjectKind.EventObj;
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

        var target = this.PickTarget(true, true);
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
