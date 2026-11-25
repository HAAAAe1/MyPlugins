using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace SubFleet;

public enum RunOutcome
{
    Idle,
    Running,
    Success,
    Failed,
}

/// <summary>
/// 收潜艇。整个流程照 DailyRoutines 的 AutoSubmarineCollect 抄，只是把它的
/// TaskHelper 换成了这里的 <see cref="TaskQueue"/>（同样是「一步做完才做下一步」）。
///
/// DailyRoutines 的顺序：
/// <code>
/// 进屋/进工房 → 开航行管制面板 → 选「管理潜水艇」
///   → 列表里挑一艘已返航的 → 等远航报告（自动确认收取）
///   → 出航确认页：读 4 个零件，耐久 0 的逐个下发修理，修到没有坏件
///   → 点「出发」→ 等 2 秒 → 回到列表
///   → 没有待收的了就退出
/// </code>
///
/// 关键点（也是之前一直出错的地方）：
/// ① 「该收哪艘」只看游戏里的返航时间，不看「点过什么」；
/// ② 「修没修好」只看零件耐久，读不到数据就当没读到（一直等），绝不盲点出发；
/// ③ 已经在面板前就不许再瞬移，避免围着面板转圈。
/// </summary>
public sealed unsafe class Collector
{
    /// <summary>
    /// 点完「再次出发」后，等旅程详情（AirShipExplorationDetail）弹出来的上限（秒）。
    /// 点 48 正常会立刻叠出详情页；超过这个时间还没出来就补点一次。
    /// </summary>
    private const float ReportCloseWaitSeconds = 4f;

    /// <summary>
    /// 远航报告打开后必须静置这么久才许点「再次出发」。
    /// 报告窗口刚弹出时 AtkValues/节点还在填，立刻发回调会被游戏静默丢弃。
    /// </summary>
    private const float ReportSettleSeconds = 1f;

    public const uint HouseEntranceDataId = 2002737;
    private const uint RoomSelectEventId = 721074;
    private const uint PanelEventId = 3276843;

    private readonly Config config;
    private readonly Move move;
    private readonly ICondition condition;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly CutsceneSkip cutscene;

    private readonly TaskQueue queue = new();

    private DateTime nextActionAt = DateTime.MinValue;
    private DateTime yesnoAt = DateTime.MinValue;
    private DateTime resultAt = DateTime.MinValue;
    private DateTime lastTeleportAt = DateTime.MinValue;
    private string yesnoKey = string.Empty;
    private int yesnoCount;

    private readonly HashSet<int> handled = new();
    private int selectedIndex = -1;
    private string selectedName = string.Empty;
    private bool expectList;

    private int panelTries;
    private int panelMenuFires;
    private int pickFires;
    private int roomFires;
    private DateTime roomFirstFireAt = DateTime.MinValue;

    /// <summary>远航报告确认连续失败次数。</summary>
    private int resultFires;

    /// <summary>点下「再次出发」的时刻（MinValue = 还没点过）。只等出航确认页，不做别的事。</summary>
    private DateTime resultFiredAt = DateTime.MinValue;

    /// <summary>在菜单里点「上次的远航报告」的时刻（2 秒静置从这里开始算）。</summary>
    private DateTime reportOpenAt = DateTime.MinValue;

    /// <summary>报告窗口第一次可见的时刻（万一不是我们点的报告，用它兜底计时）。</summary>
    private DateTime resultShownAt = DateTime.MinValue;

    /// <summary>
    /// 「再次出发」点完、报告刚收起的时刻。
    /// 报告收起后游戏会退回这艘艇的菜单，中间有一小段「什么窗口都没有」的空窗；
    /// 这段时间内只许等，绝不许去重开面板。
    /// </summary>
    private DateTime reportClosedAt = DateTime.MinValue;

    /// <summary>单艘艇菜单（出发 / 上次的远航报告 / 更换配件 / 修理配件 / 退出）点了第几次。</summary>
    private int vesselMenuFires;

    /// <summary>这一艘的「上次的远航报告」点过没有。</summary>
    private bool vesselReportTried;

    /// <summary>这艘艇在菜单阶段已经查过零件并修过了（A 方案：先修 → 报告 → 再次出发）。</summary>
    private bool menuRepaired;

    /// <summary>出航页「出发」点了第几次。</summary>
    private int detailFires;
    private DateTime detailFiredAt = DateTime.MinValue;

    /// <summary>刚点过出发的潜艇等下要核对（-1 = 没有待核对的）。</summary>
    private int pendingDepartSlot = -1;
    private DateTime pendingDepartAt = DateTime.MinValue;
    private int departFails;

    /// <summary>维修确认完之后等耐久回写的时刻。</summary>
    private DateTime departSettleAt = DateTime.MinValue;

    /// <summary>上次点潜艇列表项的时间，用来判断「点了没反应」。</summary>
    private DateTime menuClickAt = DateTime.MinValue;
    private int quietClicks;
    private int stuckRecoveries;

    /// <summary>「什么都没开」连续等了几拍（给刚关掉的窗口一点时间）。</summary>
    private int idleTicks;
    private int doorTries;
    private int approachTries;
    private int repairTicks;
    private int reopenTries;
    private int exitTries;
    private int plotHops;
    private int teleportTries;
    private int departures;

    /// <summary>本轮有没有真的看到过潜艇列表。没看到过就不能断言「没有待收的」。</summary>
    private bool listSeen;

    /// <summary>潜艇数据还没加载时等了几拍（别一读不到就收工）。</summary>
    private int dataWaits;

    /// <summary>这个时间之前不许瞬移：刚进屋/刚进工房时区域还在读，瞬移会被判「正在加载区域」。</summary>
    private DateTime moveGateUntil = DateTime.MinValue;

    public Collector(Config config, Move move, ICondition condition, IChatGui chat, CutsceneSkip cutscene, IPluginLog log)
    {
        this.config = config;
        this.move = move;
        this.condition = condition;
        this.chat = chat;
        this.cutscene = cutscene;
        this.log = log;
    }

    public RunOutcome Outcome { get; private set; } = RunOutcome.Idle;

    public string Status { get; private set; } = "待机";

    public string FailReason { get; private set; } = string.Empty;

    public string Summary { get; private set; } = string.Empty;

    public bool Running => this.Outcome == RunOutcome.Running;

    public string StepText => this.queue.Running ? $"{this.queue.Progress} {this.queue.CurrentStep}" : string.Empty;

    public int HandledCount => this.handled.Count;

    // ───────────────────────── 控制 ─────────────────────────

    public bool Start()
    {
        if (this.Running)
            return false;

        this.handled.Clear();
        this.selectedIndex = -1;
        this.selectedName = string.Empty;
        this.expectList = false;
        this.panelTries = 0;
        this.panelMenuFires = 0;
        this.pickFires = 0;
        this.roomFires = 0;
        this.roomFirstFireAt = DateTime.MinValue;
        this.resultFires = 0;
        this.resultFiredAt = DateTime.MinValue;
        this.reportOpenAt = DateTime.MinValue;
        this.resultShownAt = DateTime.MinValue;
        this.vesselMenuFires = 0;
        this.vesselReportTried = false;
        this.menuRepaired = false;
        this.detailFires = 0;
        this.detailFiredAt = DateTime.MinValue;
        this.pendingDepartSlot = -1;
        this.pendingDepartAt = DateTime.MinValue;
        this.departFails = 0;
        this.departSettleAt = DateTime.MinValue;
        this.menuClickAt = DateTime.MinValue;
        this.quietClicks = 0;
        this.stuckRecoveries = 0;
        this.idleTicks = 0;
        this.doorTries = 0;
        this.approachTries = 0;
        this.repairTicks = 0;
        this.reopenTries = 0;
        this.exitTries = 0;
        this.plotHops = 0;
        this.teleportTries = 0;
        this.departures = 0;
        this.listSeen = false;
        this.dataWaits = 0;
        this.moveGateUntil = DateTime.MinValue;
        this.nextActionAt = DateTime.MinValue;
        this.Outcome = RunOutcome.Running;
        this.FailReason = string.Empty;
        this.Summary = string.Empty;

        if (!this.move.HasVnavmesh)
            this.Say("提示：没检测到 vnavmesh，瞬移时只能沿用当前高度，遇到台阶请手动走一下。");

        // 背包还没加载时两个数都是 0，别拿它当「没材料」吓人。
        var (ceruleum, material) = Workshop.Materials();
        if (ceruleum > 0 || material > 0)
        {
            if (this.config.ReDispatch && ceruleum < 15)
                this.Say($"桶装青磷水只剩 {ceruleum} 个（一艇一趟要 15 个），不足的艇会出不了港。");

            if (this.config.AutoRepair && material < 20)
                this.Say($"魔导机械修理材料只剩 {material} 个，零件坏了可能修不上。");
        }

        this.queue.Reset(900);
        this.queue.Add("等待场景就绪", this.StepWaitFree, 180);
        this.queue.Add("前往部队工房", this.StepGotoWorkshop, 360);
        this.queue.Add("打开航行管制面板", this.StepOpenPanel, 120);
        this.queue.Add("收取潜水艇", this.StepCollect, 600);
        this.queue.Add("退出工房", this.StepExit, 60);
        this.queue.Start();

        // 只在收取任务运行期间挂「潜艇过场可跳过」的钩子，任务一停就整段卸掉。
        this.cutscene.Install();

        this.Status = "开始";
        return true;
    }

    public void Stop()
    {
        if (this.Running)
            this.Say("已手动停止");

        // 手动停、切角色前停，都要把跳过场的钩子卸掉：任务不跑了就不该碰过场判定。
        this.cutscene.Uninstall();

        // 不管是手动停还是切角色前停，都顺手把潜艇列表关掉：
        // 之前切角色时窗户还挂在屏幕上，切完留在那儿，看着就像「收完不取消」。
        this.CloseList();

        this.queue.Reset();
        this.Outcome = RunOutcome.Idle;
        this.Status = "已停止";
    }

    public void Tick()
    {
        if (!this.Running)
            return;

        var now = DateTime.UtcNow;

        // 确认框和远航报告优先级最高，不受各步自己的节奏限制。
        if (this.HandleYesno(now))
            return;

        if (this.HandleResult(now))
            return;

        if (now < this.nextActionAt)
            return;

        this.queue.Tick();

        if (this.queue.Failed)
        {
            this.Fail(this.queue.Failure);
            return;
        }

        if (!this.queue.Running)
            this.Succeed();
    }

    // ───────────────────────── 全局窗口处理 ─────────────────────────

    private bool HandleYesno(DateTime now)
    {
        if (!Addons.Shown(Addons.SelectYesno))
        {
            this.yesnoKey = string.Empty;
            this.yesnoCount = 0;
            return false;
        }

        if ((now - this.yesnoAt).TotalMilliseconds < 250)
            return true;

        this.yesnoAt = now;

        var strings = Addons.Strings(Addons.SelectYesno);
        var text = strings.Count > 0 ? strings[0] : string.Empty;

        if (text != this.yesnoKey)
        {
            this.yesnoKey = text;
            this.yesnoCount = 0;
            this.Say("确认框：" + text);
        }

        this.yesnoCount++;
        if (this.yesnoCount > 8)
        {
            this.log.Warning($"[SubFleet] 确认框点了 8 次还在：{text}");
            Addons.Close(Addons.SelectYesno);
            return true;
        }

        Addons.Yesno(out _);
        return true;
    }

    /// <summary>
    /// 远航报告：点「再次出发」= node48 = callback 1，然后照 DR 把报告窗口藏掉。
    ///
    /// 这是本插件 1.0.0（提交 6add5be）的原样做法，也是 DailyRoutines 的做法
    /// （dr_AutoSubmarineCollect.cs:372-383）：
    ///     AirShipExplorationResult->Callback(1);
    ///     AirShipExplorationResult->IsVisible = false;
    ///
    /// 点 1 之后游戏自己叠出旅程详情(AirShipExplorationDetail)，下一拍交给 HandleDetail 点「出发」。
    /// 没有静置、没有等报告收起、没有补点，也不重开面板。
    /// </summary>
    private bool HandleResult(DateTime now)
    {
        if (!Addons.Shown(Addons.Result))
        {
            // 已经点过「再次出发」并把它藏了：记下时刻，给 StepCollect 几秒宽限等详情页
            if (this.resultFiredAt != DateTime.MinValue && this.reportClosedAt == DateTime.MinValue)
                this.reportClosedAt = now;

            this.resultFires = 0;
            this.resultFiredAt = DateTime.MinValue;
            this.reportOpenAt = DateTime.MinValue;
            this.resultShownAt = DateTime.MinValue;
            return false;
        }

        // 出航确认页已经叠出来了：报告交给它，由 HandleDetail 点「出发」
        if (Addons.Shown(Addons.Detail))
            return false;

        if ((now - this.resultAt).TotalMilliseconds < 300)
            return true;

        this.resultAt = now;

        if (!Addons.NodesReady(Addons.Result))
        {
            this.SetStatus("远航报告加载中…");
            return true;
        }

        Addons.Fire(Addons.Result, 1);   // node48「再次出发」
        Addons.Hide(Addons.Result);      // 照 DR：点完立刻藏起来

        this.resultFires = 0;
        this.resultFiredAt = now;
        this.pickFires = 0;
        this.Say("确认远航报告并再次出发");
        this.SetStatus("等出航确认页…");
        return true;
    }

    // ───────────────────────── 第一步：到工房 ─────────────────────────

    private bool StepWaitFree()
    {
        if (this.condition[ConditionFlag.BetweenAreas]
            || this.condition[ConditionFlag.OccupiedInCutSceneEvent]
            || this.condition[ConditionFlag.WatchingCutscene])
        {
            this.SetStatus("等待场景切换…");
            this.Wait(0.4);
            return false;
        }

        if (this.move.Player == null)
        {
            this.SetStatus("等待角色加载…");
            this.Wait(0.4);
            return false;
        }

        return true;
    }

    private bool StepGotoWorkshop()
    {
        if (Workshop.InWorkshop)
            return true;

        // 室内：只有部队房屋才继续选工房；个人房屋 / 别人家 / 部队个人房间一律先传送到部队房区。
        if (Workshop.InHouse)
            return Housing.AtFcHouse() ? this.StepRoomSelect() : this.StepTeleportToEstate();

        // 室外：只有站在部队房区里才走门；个人房区、别人家院子都要先传送。
        if (Workshop.Outdoors)
            return Housing.AtFcHouse() ? this.StepHouseEntrance() : this.StepTeleportToEstate();

        return this.StepTeleportToEstate();
    }

    private bool StepTeleportToEstate()
    {
        if (!Housing.TryGetFcEstate(out var estate))
        {
            this.Fail("这个角色没有部队房屋（或读不到部队房屋信息）");
            return false;
        }

        // 注意：这里**不能**用「Territory 相同」当作「已经到部队房区」。
        // 个人房屋、部队房屋经常在同一个住宅区，只看 Territory 会在这里无限等待，
        // 于是从个人房区按开始永远不传送。真正到没到由 AtFcHouse 决定（上层已分流），
        // 走到这里的都是「同区但不在部队房」，继续往下传送。
        if (this.move.Territory == estate.TerritoryId && this.teleportTries == 0)
        {
            this.log.Information(
                $"[SubFleet] 当前在住宅区 T{estate.TerritoryId} 但不在部队房屋"
                + $"（{estate.WardIndex + 1}区{estate.PlotIndex + 1}号），传送到部队房区");
        }

        if ((DateTime.UtcNow - this.lastTeleportAt).TotalSeconds < 5)
        {
            this.SetStatus("传送中…");
            return false;
        }

        this.lastTeleportAt = DateTime.UtcNow;

        if (this.teleportTries++ >= 6)
        {
            this.Fail("传送到部队房屋失败（住宅区以太之光没调谐？）");
            return false;
        }

        if (!Housing.TeleportToEstateZone(estate.TerritoryId))
        {
            this.SetStatus("传送失败，重试…");
            this.Wait(1.5);
            return false;
        }

        this.SetStatus("传送到住宅区…");
        this.Wait(1.2);
        return false;
    }

    private bool StepHouseEntrance()
    {
        // 读图过程中瞬移会被丢掉（还会被记成一次「没站住」），先等图读完再算距离。
        if (this.condition[ConditionFlag.BetweenAreas])
        {
            this.SetStatus("等区域加载…");
            this.Wait(0.4);
            return false;
        }

        var hasEstate = Housing.TryGetFcEstate(out var estate);

        // 房屋入口的 DataId 全住宅区共用，按「离自家地块最近」挑，别跑去点别人家的门。
        var door = hasEstate && estate.HasPlotPosition
            ? this.move.NearestByBaseIdTo(HouseEntranceDataId, estate.PlotPosition, 120f)
            : this.move.NearestByBaseId(HouseEntranceDataId, 120f);

        if (door == null)
        {
            // 以太之光离地块可能上百米，先按地块坐标跳过去
            if (hasEstate && estate.HasPlotPosition && this.plotHops++ < 6)
            {
                this.SetStatus("前往部队房屋…");
                this.log.Information(
                    $"[SubFleet] 附近没看到房屋入口，先跳到地块 {Move.Fmt(estate.PlotPosition)}"
                    + $"（人在 {Move.Fmt(this.move.PlayerPosition)}，第 {this.plotHops} 次）");
                this.move.Teleport(estate.PlotPosition);
                this.Wait(0.8);
                return false;
            }

            this.SetStatus("等房屋入口出现…");
            this.Wait(0.6);
            return false;
        }

        this.plotHops = 0;

        if (this.doorTries == 0)
        {
            this.log.Information(
                $"[SubFleet] 房屋入口：门 {Move.Fmt(door.Position)} · 玩家 {Move.Fmt(this.move.PlayerPosition)}"
                + $" · 距离 {this.move.DistanceTo(door.Position):F1}m"
                + (hasEstate && estate.HasPlotPosition
                    ? $" · 地块 {Move.Fmt(estate.PlotPosition)}"
                    : " · 读不到地块坐标，按离玩家最近挑门（可能是别人的门）"));
        }

        if (!this.TryApproach(door.Position, 2.0f, "房屋入口"))
            return false;

        if (this.doorTries++ > 12)
        {
            this.Fail("点了 12 次房屋入口都没进去");
            return false;
        }

        this.move.Interact(door);
        this.SetStatus("进入房屋…");

        // 进屋之后客户端还要读室内场景。这时候马上瞬移，系统会判「正在加载区域」
        // （人卡在原地、提示刷屏）。给一段静默期：至少 2 秒，且读图标志消失后再多等 0.5 秒。
        this.moveGateUntil = DateTime.UtcNow.AddSeconds(2.0);
        this.Wait(1.6);
        return false;
    }

    /// <summary>
    /// 区域是否加载完、可以瞬移了。
    ///
    /// 只要还在 BetweenAreas，就把静默期往后推；读图结束后再多等 0.5 秒，
    /// 避免「刚进图那一帧」瞬移被判成「正在加载区域」。
    /// </summary>
    private bool GateZoneLoaded()
    {
        if (this.condition[ConditionFlag.BetweenAreas])
        {
            this.moveGateUntil = DateTime.UtcNow.AddSeconds(0.5);
            this.SetStatus("等区域加载…");
            this.Wait(0.3);
            return false;
        }

        if (DateTime.UtcNow < this.moveGateUntil)
        {
            this.SetStatus("等区域加载…");
            this.Wait(0.25);
            return false;
        }

        return true;
    }

    private bool StepRoomSelect()
    {
        // 房间菜单已经弹出：按文字挑「工房」
        if (Addons.Shown(Addons.SelectString))
        {
            // 已经点过了就等窗口自己关，别再点第二次（会重复进房间／把菜单顶回来）；
            // 但等了 6 秒还挂着，说明这一下没点上，允许再点。
            if (this.roomFires >= 3)
            {
                if ((DateTime.UtcNow - this.roomFirstFireAt).TotalSeconds > 6)
                {
                    this.roomFires = 0;
                }
                else
                {
                    this.SetStatus("进入工房…");
                    this.Wait(0.5);
                    return false;
                }
            }

            var entries = Addons.MenuEntries();
            if (entries.Count == 0)
            {
                this.Wait(0.3);
                return false;
            }

            var index = Addons.FindEntry(entries, "潜水艇工房", "工房", "Workshop", "Submarine");
            if (index < 0)
                index = Math.Clamp(this.config.RoomMenuIndex, 0, entries.Count - 1);

            if (this.roomFires == 0)
                this.roomFirstFireAt = DateTime.UtcNow;

            if (!Addons.Fire(Addons.SelectString, index))
            {
                this.SetStatus("房间菜单加载中…");
                this.Wait(0.25);
                return false;
            }

            this.roomFires++;
            this.SetStatus($"进入工房（第 {index + 1} 项）");

            // 进工房又是一次读图，同样先别瞬移。
            this.moveGateUntil = DateTime.UtcNow.AddSeconds(2.0);
            this.Wait(1.6);
            return false;
        }

        if (!this.GateZoneLoaded())
            return false;

        if (!this.move.TryFindEvent(RoomSelectEventId, out var position, out var address))
        {
            this.SetStatus("等房间入口加载…");
            this.Wait(0.5);
            return false;
        }

        if (!this.TryApproach(position, 1.8f, "房间入口"))
            return false;
        this.move.InteractRaw(address);
        this.SetStatus("打开房间列表…");
        this.Wait(1.2);
        return false;
    }

    // ───────────────────────── 第二步：开面板 ─────────────────────────

    private bool StepOpenPanel()
    {
        if (Addons.Shown(Addons.SelectString))
            return true;

        if (!this.GateZoneLoaded())
            return false;

        if (!this.move.TryFindEvent(PanelEventId, out var position, out var address))
        {
            this.SetStatus("等航行管制面板加载…");
            this.Wait(0.5);
            return false;
        }

        if (!this.TryApproach(position, 2.2f, "航行管制面板"))
            return false;

        if (this.panelTries++ > 12)
        {
            this.Fail("点了 12 次航行管制面板都没弹出菜单");
            return false;
        }

        this.move.InteractRaw(address);
        this.expectList = false;
        this.SetStatus($"打开航行管制面板…（第 {this.panelTries} 次）");
        this.Wait(1.2);
        return false;
    }

    /// <summary>
    /// 靠到目标旁边，带统一的重试/放弃策略。
    ///
    /// 以前四个调用点各写一遍 `if (!Approach(...)) { approachTries++; Wait(0.25); }`，
    /// 问题是 <see cref="Move.Approach"/> 只有 true/false：瞬移连续落不下去时也返回 false，
    /// 于是外面看起来跟「正在路上」一模一样，只能靠步骤超时兜底（进屋那步是 6 分钟）。
    /// 现在区分出 Blocked，连落不下去 9 次就明确失败，别再围着房子左右弹。
    /// </summary>
    private bool TryApproach(Vector3 position, float standOff, string what)
    {
        if (this.approachTries == 0)
        {
            this.log.Information(
                $"[SubFleet] 靠近{what}：目标 {Move.Fmt(position)} · 玩家 {Move.Fmt(this.move.PlayerPosition)}"
                + $" · 距离 {this.move.DistanceTo(position):F1}m");
        }

        var result = this.move.Approach(position, standOff, this.approachTries / 3);

        if (result == ApproachResult.Arrived)
        {
            if (this.approachTries > 0)
                this.log.Information($"[SubFleet] 已到{what}旁边（{this.move.DistanceTo(position):F1}m）");

            this.approachTries = 0;
            return true;
        }

        this.approachTries++;

        if (result == ApproachResult.Blocked && this.approachTries > 9)
        {
            this.Fail(
                $"到不了{what}：瞬移连续 {this.approachTries} 次没落地"
                + $"（目标 {Move.Fmt(position)}，人在 {Move.Fmt(this.move.PlayerPosition)}）。"
                + "先手动走到目标旁边再点「收取当前角色」。");
            return false;
        }

        this.SetStatus(result == ApproachResult.Blocked
            ? $"靠近{what}…（落点站不住，第 {this.approachTries} 次）"
            : $"靠近{what}…");

        this.Wait(result == ApproachResult.Blocked ? 0.5 : 0.25);
        return false;
    }

    // ───────────────────────── 第三步：收 ─────────────────────────
    private bool StepCollect()
    {
        // 上一艘点了出发：先核对到底走没走，再继续下一艘
        if (!this.CheckDepart())
            return false;

        // 出航确认页
        if (Addons.Shown(Addons.Detail))
            return this.HandleDetail();

        // 菜单
        if (Addons.Shown(Addons.SelectString))
            return this.HandleMenu();

        // 刚点完「再次出发」、报告收起了，但这艘艇的菜单还没回来：
        // 这里绝不能往下走——往下走就是「重开面板」，也就是「点完报告又把潜艇面板点出来」。
        if (this.reportClosedAt != DateTime.MinValue)
        {
            if ((DateTime.UtcNow - this.reportClosedAt).TotalSeconds < 4.0)
            {
                this.SetStatus("等这艘艇的菜单回来（要点「出发」）…");
                this.Wait(0.2);
                return false;
            }

            this.reportClosedAt = DateTime.MinValue;
        }

        // 什么都没开：还有待收的就重新开面板，没有就收工
        //
        // 注意：刚进屋那一两帧潜艇数据可能还没加载（4 个槽位都是 Rank 0），
        // 这时候不能当成「没有待收的」。必须真的见过列表，且数据确实读到了，才允许收工。
        if (this.listSeen)
        {
            var pending = this.NextPending(out var diagnostic);

            if (pending != PendingUnknown)
                this.dataWaits = 0;

            if (pending == PendingDone)
            {
                this.SetStatus("没有待收取的潜艇");
                this.Say($"本轮处理 {this.handled.Count} 艘，再次出航 {this.departures} 艘");

                // 收工前把列表关掉：不然列表还挂在屏幕上，切角色会被挡住。
                this.CloseList();
                return true;
            }

            if (pending == PendingUnknown)
            {
                // 读不到 ≠ 没有。等几拍再说，别一读不到就整轮收工。
                if (this.dataWaits++ < 24)
                {
                    this.SetStatus($"读潜艇数据…（{diagnostic}）");
                    this.Wait(0.25);
                    return false;
                }

                this.dataWaits = 0;
                this.log.Warning($"[SubFleet] 6 秒读不到潜艇数据（{diagnostic}），重新开面板再读");
            }
        }

        // 刚点完「出发」那一两秒，列表可能还在回来的路上。先等两秒再重新开面板，
        // 否则会抢在列表出现前把面板又点一遍，把刚回来的列表关掉。
        if (this.idleTicks++ < 4)
        {
            this.SetStatus("等界面…");
            this.Wait(0.5);
            return false;
        }

        if (this.reopenTries++ > 12)
        {
            this.Fail("面板反复关闭，收不下去");
            return false;
        }

        if (!this.move.TryFindEvent(PanelEventId, out var position, out var address))
        {
            this.SetStatus("等航行管制面板…");
            this.Wait(0.5);
            return false;
        }

        if (!this.TryApproach(position, 2.2f, "航行管制面板"))
            return false;

        this.move.InteractRaw(address);
        this.expectList = false;   // 面板重新打开后又是主菜单，别把主菜单当成潜艇列表
        this.SetStatus("重新打开面板…");
        this.Wait(1.2);
        return false;
    }

    private bool HandleMenu()
    {
        this.idleTicks = 0;
        var entries = Addons.MenuEntries();
        if (entries.Count == 0)
        {
            this.Wait(0.3);
            return false;
        }

        // ① 单艘艇菜单（出发 / 上次的远航报告 / 更换配件 / 修理配件 / 退出）。
        //    这一层以前完全没写：菜单一出现就被当成「收工」，于是去重开面板，
        //    一头撞在还开着的窗口上 —— 表现就是状态永远停在「重新打开面板…」。
        //    注意要放在「潜艇列表」前面判：expectList 刚被置 true，否则会被误判成列表。
        if (this.IsVesselMenu(entries))
        {
            this.HandleVesselMenu(entries);
            return false;
        }

        var looksLikePanelMenu = Addons.FindEntry(entries, "管理潜水艇") >= 0;
        if (this.IsSubmarineList(entries) && !looksLikePanelMenu)
        {
            this.listSeen = true;

            var pending = this.NextPending(out var diagnostic);
            var entry = -1;
            var name = string.Empty;

            if (pending != PendingUnknown)
                this.dataWaits = 0;

            if (pending == PendingUnknown)
            {
                // 潜艇数据还没填进来：等。等不到就退回「看菜单文字」——
                // 还没回来的艇，菜单那行一定带「正在探索 / 剩余时间」。
                if (this.dataWaits++ < 24)
                {
                    this.SetStatus($"读潜艇数据…（{diagnostic}）");
                    this.Wait(0.25);
                    return false;
                }

                this.dataWaits = 0;
                this.log.Warning($"[SubFleet] 6 秒读不到潜艇数据（{diagnostic}），改用菜单文字判断");
                this.Say($"读不到潜艇数据（{diagnostic}），改看菜单文字");

                entry = this.PickByMenuText(entries);
                if (entry < 0)
                {
                    this.SetStatus("没有待收取的潜艇");
                    this.Say("菜单里没有可收的（全部还在探索），收工");
                    this.CloseList();
                    return true;
                }

                // 槽位先按「第几项」算，到出航页再用游戏内下标纠正
                pending = entry;
                name = EntryName(entries[entry]);
            }
            else if (pending == PendingDone)
            {
                this.SetStatus("没有待收取的潜艇");
                this.Say($"本轮处理 {this.handled.Count} 艘，再次出航 {this.departures} 艘");

                // 收完必须点「取消」把列表关掉。
                // 只调 Close(true) 的话，游戏那边还认为菜单开着，下一帧又摆回来——
                // 这就是「潜艇收完了，列表还挂在屏幕上不消失」。
                this.CloseList();
                return true;
            }
            else
            {
                name = this.SlotName(pending);
                for (var i = 0; i < entries.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(name) && entries[i].Contains(name, StringComparison.OrdinalIgnoreCase))
                    {
                        entry = i;
                        break;
                    }
                }

                if (entry < 0)
                    entry = Math.Clamp(pending, 0, entries.Count - 1);
            }

            // 点了列表项却一直没有窗口弹出：连续两次就说明游戏那边卡住了
            // （典型情况是「远航报告」被藏掉了、游戏还以为它开着），先自救再说。
            if (this.quietClicks >= 2)
            {
                this.RecoverStuckMenu(entries);
                return false;
            }

            if (this.pickFires++ > 8)
            {
                this.Fail($"点了 8 次「{name}」都没弹出窗口，菜单项：{string.Join(" | ", entries)}");
                return false;
            }

            if (!Addons.Fire(Addons.SelectString, entry))
            {
                // 列表节点还没就绪：这一下不算数，等会再点
                this.pickFires--;
                this.SetStatus("潜艇列表加载中…");
                this.Wait(0.25);
                return false;
            }

            this.quietClicks++;
            this.menuClickAt = DateTime.UtcNow;
            this.selectedIndex = pending;
            this.selectedName = name;
            this.expectList = true;

            // 新的一艘：单艘艇菜单/报告/航海图的计数全部归零
            this.vesselMenuFires = 0;
            this.vesselReportTried = false;
            this.menuRepaired = false;
            this.reportOpenAt = DateTime.MinValue;
            this.resultShownAt = DateTime.MinValue;
            this.resultFiredAt = DateTime.MinValue;
            this.reportClosedAt = DateTime.MinValue;
            this.SetStatus($"选择 {name}（第 {entry + 1} 项）");
            this.Say($"选择 {name}");
            this.Wait(1.6);
            return false;
        }

        // 面板主菜单 → 「管理潜水艇」
        if (this.panelMenuFires++ > 8)
        {
            this.Fail($"点了 8 次「管理潜水艇」都没进潜艇列表，菜单项：{string.Join(" | ", entries)}");
            return false;
        }

        var index = Addons.FindEntry(entries, "管理潜水艇", "潜水艇", "Submarine", "Manage");
        if (index < 0)
            index = Math.Clamp(this.config.PanelMenuIndex, 0, entries.Count - 1);

        if (this.panelMenuFires == 1)
            this.log.Information($"[SubFleet] 面板菜单：{string.Join(" | ", entries)} → 选第 {index + 1} 项");

        if (!Addons.Fire(Addons.SelectString, index))
        {
            // 菜单节点还没加载完：这一下会被游戏丢掉，不能算一次尝试
            this.panelMenuFires = Math.Max(0, this.panelMenuFires - 1);
            this.SetStatus("面板菜单加载中…");
            this.Wait(0.25);
            return false;
        }

        this.expectList = true;
        this.SetStatus($"进入潜艇列表（{entries[index]}）");
        this.Wait(1.2);
        return false;
    }

    /// <summary>
    /// 单艘艇菜单：点列表里某一艘之后弹出来的那个菜单
    /// （出发 / 上次的远航报告 / 更换配件 / 修理配件 / … / 退出）。
    /// 特征很明确：一定带「出发」或「远航报告」。
    /// </summary>
    private bool IsVesselMenu(IReadOnlyList<string> entries)
        => Addons.FindEntry(entries, "出发", "出航", "Depart") >= 0
           || Addons.FindEntry(entries, "远航报告", "航海报告", "Report") >= 0;

    /// <summary>
    /// 单艘艇菜单。A 方案的固定顺序，一步都不能换：
    ///   ① 先查零件：AutoRepair 开着就读 4 个零件，耐久 0 的下发修理，修到没有坏件为止；
    ///   ② 点「上次的远航报告」——没有航线也能出航的关键，报告里的「再次出发」会复用上次目的地；
    ///   ③ 报告由 HandleResult 点 node48（callback 1）；
    ///   ④ 详情页由 HandleDetail 点 node26（callback 0）并 Close。
    /// 菜单里没有「上次的远航报告」= 这艘从没出过航、没有可复用目的地，跳过这艘。
    /// 绝不去点菜单里的「出发」——那一步会弹选择航海图，本插件不处理那个窗口。
    /// </summary>
    private void HandleVesselMenu(IReadOnlyList<string> entries)
    {
        this.idleTicks = 0;
        this.expectList = false;

        var report = Addons.FindEntry(entries, "上次的远航报告", "远航报告", "航海报告", "Report");
        var quit = Addons.FindEntry(entries, "退出", "返回", "取消", "Cancel", "Exit");

        // 菜单点太多次还没动静：退出这艘，别把整轮拖死
        if (this.vesselMenuFires > 8)
        {
            if (quit >= 0)
                Addons.Fire(Addons.SelectString, quit);

            this.MarkCurrentSkipped("菜单里点了 8 次都没反应");
            this.Wait(1.0);
            return;
        }

        // ① 先查/修零件（DR 的做法：读内存 + 下发 RepairSubmarinePart，不逛配件菜单）
        if (this.config.AutoRepair && !this.menuRepaired)
        {
            var slot = this.ResolveIndex();
            if (slot < 0)
            {
                if (quit >= 0)
                    Addons.Fire(Addons.SelectString, quit);

                this.MarkCurrentSkipped("读不到当前潜艇下标");
                this.Wait(1.0);
                return;
            }

            var state = this.EnsureRepaired(slot);
            if (state == RepairState.Waiting)
                return;                        // 还在读/还在修，下一拍接着来

            if (state == RepairState.Skipped)
            {
                if (quit >= 0)
                    Addons.Fire(Addons.SelectString, quit);

                this.MarkCurrentSkipped("零件修不好或读不到耐久");
                this.Wait(1.0);
                return;
            }

            this.menuRepaired = true;
        }

        // ② 没有「上次的远航报告」：没有可复用目的地，跳过这艘
        if (report < 0)
        {
            if (quit >= 0)
                Addons.Fire(Addons.SelectString, quit);

            this.MarkCurrentSkipped("菜单里没有「上次的远航报告」（没有可复用的航线）");
            this.Wait(1.0);
            return;
        }

        // ③ 点报告，每艘只点一次
        if (!this.vesselReportTried)
        {
            if (Addons.Fire(Addons.SelectString, report))
            {
                this.vesselReportTried = true;
                this.vesselMenuFires++;
                this.reportOpenAt = DateTime.UtcNow;
                this.resultShownAt = DateTime.MinValue;
                this.resultFiredAt = DateTime.MinValue;
                this.SetStatus("打开上次的远航报告…");
                this.Say("打开上次的远航报告");
                this.Wait(1.4);
                return;
            }

            this.SetStatus("潜艇菜单加载中…");
            this.Wait(0.3);
            return;
        }

        // ④ 点过报告但窗口一直没出来：等 3 秒，再不出来就跳过这艘
        if (this.reportOpenAt != DateTime.MinValue
            && (DateTime.UtcNow - this.reportOpenAt).TotalSeconds < 3.0)
        {
            this.SetStatus("等远航报告…");
            this.Wait(0.2);
            return;
        }

        this.log.Warning("[SubFleet] 点了「上次的远航报告」但窗口没出来，跳过这艘");
        if (quit >= 0)
            Addons.Fire(Addons.SelectString, quit);

        this.MarkCurrentSkipped("点了「上次的远航报告」但报告没出来");
        this.Wait(1.0);
    }
    /// <summary>把当前这艘记成「跳过」，并在聊天框说明原因。</summary>
    private void MarkCurrentSkipped(string reason)
    {
        var slot = this.selectedIndex >= 0 ? this.selectedIndex : this.ResolveIndex();
        if (slot < 0)
            return;

        if (this.handled.Add(slot))
        {
            var name = this.SlotName(slot);
            this.Say($"{name} 跳过：{reason}");
            this.log.Warning($"[SubFleet] {name}（槽位 {slot}）跳过：{reason}");
        }

        this.vesselMenuFires = 0;
        this.vesselReportTried = false;
        this.menuRepaired = false;
        this.reportOpenAt = DateTime.MinValue;
        this.resultShownAt = DateTime.MinValue;
        this.resultFiredAt = DateTime.MinValue;
        this.reportClosedAt = DateTime.MinValue;
        this.selectedIndex = -1;
        this.expectList = false;
    }


    /// <summary>
    /// 点了列表项、但游戏一点反应都没有时的自救。
    ///
    /// 最常见的成因：之前把「远航报告」藏掉了（IsVisible = false），
    /// 但游戏那边仍认为报告还开着，于是：
    ///   · 列表还在屏幕上，怎么点都没反应；
    ///   · 远航报告也不会再弹（游戏觉得它已经开着）。
    /// 这时候必须先把报告窗口**恢复出来**并真正确认掉，再重开面板，
    /// 否则点多少次都是白点。
    /// </summary>
    private void RecoverStuckMenu(IReadOnlyList<string> entries)
    {
        this.stuckRecoveries++;

        this.log.Warning(
            $"[SubFleet] 连续 2 次点菜单项都没弹窗口（第 {this.stuckRecoveries} 次自救），"
            + $"当前菜单：{string.Join(" | ", entries)}");

        if (this.stuckRecoveries > 3)
        {
            this.Fail("潜艇列表点了没反应，游戏界面卡住了（手动关一下列表再试）");
            return;
        }

        // 把可能被藏掉的远航报告摆回来，交给 HandleResult 正常确认
        if (Addons.ForceShow(Addons.Result))
            this.Say("恢复被隐藏的远航报告");

        // 按 ESC 的方式结束这个菜单，然后重开面板
        Addons.Fire(Addons.SelectString, -1);
        Addons.Close(Addons.SelectString);

        this.quietClicks = 0;
        this.menuClickAt = DateTime.MinValue;
        this.pickFires = 0;
        this.idleTicks = 4;      // 跳过「等界面」的缓冲，直接去重开面板
        this.reopenTries++;
        this.Wait(1.0);
    }

    private bool IsSubmarineList(IReadOnlyList<string> entries)
    {
        if (this.expectList)
            return true;

        // 菜单里出现潜艇名 → 一定是列表
        var subs = Workshop.Read();
        foreach (var sub in subs)
        {
            if (!sub.Enabled || string.IsNullOrWhiteSpace(sub.Name))
                continue;

            if (entries.Any(x => x.Contains(sub.Name, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        var title = Addons.MenuTitle();
        if (string.IsNullOrEmpty(title))
            return false;

        // 潜艇列表的标题是「请选择潜水艇。」（后面跟着机体数/燃料数那几行）
        return title.Contains("潜水艇", StringComparison.Ordinal)
               || title.Contains("潛水艇", StringComparison.Ordinal)
               || title.Contains("Submarine", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>出航确认页：先修再出发。返回 true 只在「没有潜艇可处理了」时才用不到，这里固定 false。</summary>
    private bool HandleDetail()
    {
        if (!Addons.NodesReady(Addons.Detail))
        {
            this.SetStatus("出航页加载中…");
            this.Wait(0.2);
            return false;
        }

        this.pickFires = 0;
        this.quietClicks = 0;
        this.stuckRecoveries = 0;

        var index = this.ResolveIndex();
        if (index < 0)
        {
            this.Fail("拿不到当前潜艇下标（特征码没扫到，菜单里也没选中）");
            return false;
        }

        var gameIndex = Workshop.CurrentIndex;
        if (gameIndex >= 0 && this.selectedIndex >= 0 && gameIndex != this.selectedIndex)
            this.log.Warning($"[SubFleet] 下标不一致：菜单选的是 {this.selectedIndex}，游戏内是 {gameIndex}，按游戏内的来");

        if (this.config.AutoRepair)
        {
            var state = this.EnsureRepaired(index);
            if (state != RepairState.Ready)
                return false;

            // 修完别立刻点出发：刚下发过修理命令，游戏还在回写耐久，
            // 这一拍发出去的出发回调容易被丢掉（「收过但没再次出发」）。
            if (this.departSettleAt == DateTime.MinValue)
            {
                this.departSettleAt = DateTime.UtcNow.AddSeconds(0.45);
                this.SetStatus("等耐久回写…");
                this.Wait(0.45);
                return false;
            }

            if (DateTime.UtcNow < this.departSettleAt)
            {
                this.Wait(0.2);
                return false;
            }
        }

        if (!this.config.ReDispatch)
        {
            if (!Addons.Fire(Addons.Detail, -1))
            {
                this.SetStatus("关闭出航页…");
                this.Wait(0.2);
                return false;
            }

            Addons.Close(Addons.Detail);
            this.handled.Add(index);
            this.departSettleAt = DateTime.MinValue;
            this.Say($"{this.SlotName(index)} 已收取（不再次出航）");
            this.Wait(1.5);
            return false;
        }

        // 出发：照 DR（也是本插件 1.0.0）——点 node26「出发」= callback 0，然后立刻 Close。
        var (ceruleum, _) = Workshop.Materials();
        if (ceruleum is > 0 and < 15)
        {
            this.Say($"桶装青磷水只有 {ceruleum} 个（一艇一趟要 15 个），这艘出不了港，跳过。");
            Addons.Fire(Addons.Detail, -1);
            Addons.Close(Addons.Detail);
            this.handled.Add(index);
            this.departSettleAt = DateTime.MinValue;
            this.Wait(1.2);
            return false;
        }

        if (!Addons.Fire(Addons.Detail, 0))
        {
            this.SetStatus("发送出发指令…");
            this.Wait(0.2);
            return false;
        }

        Addons.Close(Addons.Detail);     // 照 DR：点完立刻关窗
        this.detailFires = 0;
        this.departSettleAt = DateTime.MinValue;
        this.pendingDepartSlot = index;
        this.pendingDepartAt = DateTime.UtcNow;
        this.SetStatus($"{this.SlotName(index)} 出发…");
        this.Say($"{this.SlotName(index)} 已收取并再次出航");
        this.Wait(2.0);
        return false;
    }

    /// <summary>
    /// 出发之后核对结果：返航时间必须跳到未来，否则就是「收过了但没再出发」。
    ///
    /// 以前点完出发就直接记成「已出航」，可回调可能被游戏丢掉（窗口没就绪、
    /// 或者刚好在忙），于是四艘艇全部收完、一艘都没派出去，界面上还写着成功。
    /// 现在按返航时间核对，没走成会重试，重试还不行就明说哪艘没走成。
    /// </summary>
    private bool CheckDepart()
    {
        if (this.pendingDepartSlot < 0)
            return true;

        if ((DateTime.UtcNow - this.pendingDepartAt).TotalSeconds < 2.0)
        {
            this.SetStatus("等待出航…");
            this.Wait(0.3);
            return false;
        }

        var slot = this.pendingDepartSlot;
        this.pendingDepartSlot = -1;
        this.departSettleAt = DateTime.MinValue;
        this.detailFires = 0;

        // 这艘处理完了，把「这一艘」的菜单/报告状态清掉，下一艘从头走
        this.vesselMenuFires = 0;
        this.vesselReportTried = false;
        this.menuRepaired = false;
        this.reportOpenAt = DateTime.MinValue;
        this.resultShownAt = DateTime.MinValue;
        this.resultFiredAt = DateTime.MinValue;
        this.reportClosedAt = DateTime.MinValue;

        if (!Workshop.TryRead(out var subs, out var diagnostic))
        {
            // 读不到就没法核对。不能因此重复点出发——那会白烧燃料。
            this.handled.Add(slot);
            this.departures++;
            this.Say($"{this.SlotName(slot)} 出发指令已发送（{diagnostic}，无法核对）");
            return true;
        }

        var sub = subs.FirstOrDefault(x => x.Slot == slot);
        var exploring = sub.Enabled && sub.ReturnTime > Workshop.Now.AddMinutes(2);

        if (exploring)
        {
            this.handled.Add(slot);
            this.departures++;
            this.Say($"{this.SlotName(slot)} 已收取并再次出航");
            return true;
        }

        this.departFails++;
        this.log.Warning($"[SubFleet] {slot + 1} 号艇出发没生效（返航时间还是过去），第 {this.departFails} 次");
        this.Say($"{this.SlotName(slot)} 出发没生效，重试（第 {this.departFails} 次）");

        if (this.departFails >= 3)
        {
            this.handled.Add(slot);
            this.Say($"{this.SlotName(slot)} 出发 3 次都没生效，这艘先跳过。");
            this.departFails = 0;
        }

        return true;
    }

    /// <summary>
    /// 修到没有坏件为止。返回 Ready 才允许点「出发」。
    ///
    /// DailyRoutines 的做法：读 4 个零件 → 耐久为 0 的全部下发 RepairSubmarinePart(1153)
    /// → 下一拍重新读 → 还是 0 就继续下发，直到一个坏件都没有。
    ///
    /// 读不到零件数据时一直等；等太久（15 秒）就**跳过这艘、绝不盲点出发**——
    /// 数据读不到还要点出发，等于赌它没坏，赌输就是「点了出发却出不去」。
    /// </summary>
    private RepairState EnsureRepaired(int index)
    {
        if (!Workshop.TryReadDamagedParts(index, out var damaged, out var diagnostic))
        {
            this.repairTicks++;
            this.SetStatus($"读零件…（{diagnostic}）");

            if (this.repairTicks == 1 || this.repairTicks % 20 == 0)
                this.log.Warning($"[SubFleet] {index + 1} 号艇读不到零件：{diagnostic}");

            if (this.repairTicks < 60)
            {
                this.Wait(0.25);
                return RepairState.Waiting;
            }

            this.Say($"{this.SlotName(index)}：读不到零件耐久（{diagnostic}），这艘不出发。");
            this.log.Warning($"[SubFleet] {index + 1} 号艇 15 秒读不到零件，跳过该艇");
            Addons.Fire(Addons.Detail, -1);
            Addons.Close(Addons.Detail);
            this.handled.Add(index);
            this.repairTicks = 0;
            this.Wait(1.5);
            return RepairState.Skipped;
        }

        if (damaged.Count == 0)
        {
            if (this.repairTicks > 0)
                this.Say($"{this.SlotName(index)} 耐久已确认，出发");

            this.repairTicks = 0;
            return RepairState.Ready;
        }

        var sent = 0;
        foreach (var part in damaged)
        {
            if (Workshop.RepairPart(index, part))
                sent++;
        }

        this.repairTicks++;
        this.SetStatus($"修理 {index + 1} 号艇（坏 {damaged.Count} 个，下发 {sent} 条，第 {this.repairTicks} 次）");

        if (this.repairTicks == 1 || this.repairTicks % 10 == 0)
        {
            this.Say($"{this.SlotName(index)} 有 {damaged.Count} 个零件耐久为 0，下发 {sent} 条修理命令（第 {this.repairTicks} 次）");
            this.log.Information($"[SubFleet] 修理 {index + 1} 号艇：坏件 [{string.Join(",", damaged)}]，下发 {sent}（{diagnostic}）");
        }

        if (this.repairTicks > 120)
        {
            this.Say($"{this.SlotName(index)} 修了 30 秒还是坏的，这艘先跳过。");
            Addons.Fire(Addons.Detail, -1);
            Addons.Close(Addons.Detail);
            this.handled.Add(index);
            this.repairTicks = 0;
            this.Wait(1.5);
            return RepairState.Skipped;
        }

        this.Wait(0.2);
        return RepairState.Waiting;
    }

    private enum RepairState
    {
        Waiting,
        Ready,
        Skipped,
    }

    // ───────────────────────── 第四步：退出 ─────────────────────────

    private bool StepExit()
    {
        if (Addons.Shown(Addons.Detail))
        {
            Addons.Close(Addons.Detail);
            this.Wait(0.8);
            return false;
        }

        if (Addons.Shown(Addons.Result))
        {
            Addons.Fire(Addons.Result, 1);
            this.Wait(0.6);
            return false;
        }

        if (Addons.Shown(Addons.SelectString))
        {
            if (this.exitTries >= 10)
            {
                // 连「取消」都点不掉：最后手段直接隐藏。整轮其实已经收完了，
                // 不能因为这个判失败、把角色打进 30 分钟冷却。
                this.log.Warning("[SubFleet] 点了 10 次取消都没关掉潜艇列表，改为直接隐藏");
                Addons.Hide(Addons.SelectString);
                this.Wait(0.5);
                this.expectList = false;
                return true;
            }

            if (this.exitTries == 0 || this.exitTries == 5)
                this.log.Information($"[SubFleet] 关闭列表（第 {this.exitTries + 1} 次）：{string.Join(" | ", Addons.MenuEntries())}");

            this.exitTries++;
            this.SetStatus("关闭潜艇列表…");
            this.CloseList();
            this.Wait(0.7);
            return false;
        }

        this.expectList = false;
        return true;
    }

    // ───────────────────────── 小工具 ─────────────────────────

    private int ResolveIndex()
    {
        var index = Workshop.CurrentIndex;
        if (index is >= 0 and <= 3)
            return index;

        return this.selectedIndex;
    }

    /// <summary>该收哪一艘。-1 ＝ 都收完了，-2 ＝ 潜艇数据读不到（还没加载）。</summary>
    private const int PendingDone = -1;
    private const int PendingUnknown = -2;

    private int NextPending(out string diagnostic)
    {
        if (!Workshop.TryRead(out var subs, out diagnostic))
            return PendingUnknown;

        var now = Workshop.Now;
        foreach (var sub in subs)
        {
            if (!sub.Enabled)
                continue;

            if (this.handled.Contains(sub.Slot))
                continue;

            if (!sub.IsReady(now))
                continue;

            return sub.Slot;
        }

        return PendingDone;
    }

    /// <summary>
    /// 数据读不到时的兜底：按菜单文字挑一行。
    /// 还在外面的艇，菜单里一定带「正在探索」和剩余时间；已返航的不会带。
    /// </summary>
    private int PickByMenuText(IReadOnlyList<string> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var text = entries[i];
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (text.Contains("取消", StringComparison.Ordinal)
                || text.Contains("キャンセル", StringComparison.Ordinal)
                || text.Contains("返回", StringComparison.Ordinal)
                || text.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
                continue;

            if (text.Contains("正在探索", StringComparison.Ordinal)
                || text.Contains("探索中", StringComparison.Ordinal)
                || text.Contains("剩余时间", StringComparison.Ordinal)
                || text.Contains("剩餘時間", StringComparison.Ordinal))
                continue;

            return i;
        }

        return -1;
    }

    /// <summary>「泡芙一号 [99级] [正在探索: …]」→「泡芙一号」。</summary>
    private static string EntryName(string entry)
    {
        var cut = entry.IndexOf(" [", StringComparison.Ordinal);
        return cut > 0 ? entry[..cut].Trim() : entry.Trim();
    }

    /// <summary>点「取消」把潜艇列表关掉（不能只 Close，游戏会把窗口摆回来）。</summary>
    private void CloseList()
    {
        if (!Addons.Shown(Addons.SelectString))
            return;

        if (Addons.CancelMenu())
            this.Say("关闭潜艇列表（取消）");
        else
            Addons.Close(Addons.SelectString);
    }

    private string SlotName(int index)
    {
        if (!string.IsNullOrWhiteSpace(this.selectedName) && index == this.selectedIndex)
            return this.selectedName;

        var sub = Workshop.Read().FirstOrDefault(x => x.Slot == index);
        return string.IsNullOrWhiteSpace(sub.Name) ? $"{index + 1} 号艇" : sub.Name;
    }

    private void Succeed()
    {
        this.Outcome = RunOutcome.Success;

        var skipped = this.config.ReDispatch ? Math.Max(0, this.handled.Count - this.departures) : 0;
        this.Summary = this.config.ReDispatch
            ? $"收取 {this.handled.Count} 艘，再次出航 {this.departures} 艘" + (skipped > 0 ? $"（{skipped} 艘没走成，见日志）" : string.Empty)
            : $"收取 {this.handled.Count} 艘";

        this.Status = "完成：" + this.Summary;
        this.Say("完成：" + this.Summary);
    }

    private void Fail(string reason)
    {
        this.queue.Reset();
        this.Outcome = RunOutcome.Failed;
        this.FailReason = reason;
        this.Status = "失败：" + reason;
        this.Say("失败：" + reason);
        this.log.Warning("[SubFleet] " + reason);
    }

    private void Wait(double seconds) => this.nextActionAt = DateTime.UtcNow.AddSeconds(seconds);

    private void SetStatus(string text) => this.Status = text;

    private void Say(string message)
    {
        if (this.config.VerboseChat)
            this.chat.Print($"[SubFleet] {message}");

        this.log.Information("[SubFleet] " + message);
    }
}
