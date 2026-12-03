using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace TribalCall;

public enum Stage
{
    Idle,

    /// <summary>正在切套装，等换装动作落地。</summary>
    SwitchingJob,

    /// <summary>看着这一站该做什么：换图还是走过去。</summary>
    Preparing,

    /// <summary>等 Lifestream 把图换过去。</summary>
    Teleporting,

    /// <summary>vnavmesh 正在走。</summary>
    Walking,

    /// <summary>到点了，正在对话/接任务。</summary>
    AtSpot,

    /// <summary>任务交给 Questionable 了，等这一批做完、交掉。</summary>
    Questing,

    /// <summary>
    /// 收工了，但还在盯着 Questionable。
    ///
    /// 这玩意儿只要被启动（窗口按钮、别的插件、手滑）就走普通模式，
    /// 把身上所有任务挨个做一遍。收工之后不管它，用户就会以为是我们干的。
    /// </summary>
    Guard,

    /// <summary>全部跑完。</summary>
    Done,
}

/// <summary>
/// 跑腿状态机。把玩家送到每个部族的接取点、把任务接下来，
/// 再（默认）等 Questionable 把这一批做完、交掉，才切下一个职业去下一站。
///
/// 任务过程本身仍然不碰——接了之后怎么做是 Questionable 的事，
/// 这里只负责「什么时候可以走了」。
/// </summary>
public sealed class Runner
{
    private const float ArriveDistance = 4.5f;
    private const float TeleportTimeoutSeconds = 120f;
    private const float WalkTimeoutSeconds = 480f;
    private const float InteractTimeoutSeconds = 25f;

    /// <summary>单个任务给 Questionable 的预算。蛮族日常一般 2~5 分钟，25 分钟已经非常宽松。</summary>
    private const double QuestMinutesPerTask = 25;

    private readonly Config config;
    private readonly Travel travel;
    private readonly Allowance allowance;
    private readonly Aetherytes aetherytes;
    private readonly Jobs jobs;
    private readonly QuestLauncher quests;
    private readonly IObjectTable objects;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IChatGui chat;
    private readonly IPluginLog log;

    private List<Tribe> queue = new();
    private int index;

    private Stage stage = Stage.Idle;
    private DateTime stageSince = DateTime.MinValue;
    private DateTime lastMoveCommand = DateTime.MinValue;

    /// <summary>上一次往聊天框写过程提示的时间，用来压住刷屏。</summary>
    private DateTime lastHintAt = DateTime.MinValue;

    /// <summary>坐骑重试计数，别一拍一次地按。</summary>
    private DateTime lastMountAt = DateTime.MinValue;
    private int mountTries;

    private HashSet<uint> knownQuests = new();
    private int interactTries;
    private int listTries;

    /// <summary>正在切的套装号（1 起）。</summary>
    private int switchTarget;

    /// <summary>上一次重发「切套装」的时间。</summary>
    private DateTime lastSwitchRetryAt = DateTime.MinValue;

    /// <summary>当前目标发起过几次异步寻路。到 3 次还走不到就交给即时寻路兜底。</summary>
    private int pathTries;

    /// <summary>当前目标重接了几次缓存折线。到 4 次还到不了说明这条缓存不准了，删掉重算。</summary>
    private int followTries;

    /// <summary>这一轮接到的任务，交给 Questionable 时按顺序点名。</summary>
    private readonly List<uint> acceptedQuestIds = new();

    /// <summary>当前这一站接到的任务，用来等它们全部做完。</summary>
    private readonly List<uint> tribeQuestIds = new();

    /// <summary>本站已经点名给 Questionable 的任务，避免同一秒反复 start 同一个。</summary>
    private readonly HashSet<uint> questHanded = new();

    /// <summary>当前锁给 Questionable 的那一个任务。0 = 还没锁。</summary>
    private uint pinnedQuest;

    /// <summary>动优先级列表之前备份的用户原列表，跑完要原样还回去。</summary>
    private string priorityBackup = string.Empty;

    /// <summary>上一次把任务交给 Questionable 的时间。</summary>
    private DateTime lastQuestStartAt = DateTime.MinValue;

    /// <summary>上一次叫 Questionable 停下的时间。刚停过就别连着停，免得两边打架。</summary>
    private DateTime lastQuestStopAt = DateTime.MinValue;

    /// <summary>上一次查任务列表 / 问 Questionable 在不在跑的时间。每秒一次就够，不必逐帧。</summary>
    private DateTime questPollAt = DateTime.MinValue;

    /// <summary>收工后看着 Questionable 的截止时间。</summary>
    private DateTime guardUntil = DateTime.MinValue;

    /// <summary>上次检查 Questionable 的时间（守门阶段）。</summary>
    private DateTime guardCheckAt = DateTime.MinValue;

    /// <summary>这一批到底是哪几个任务。守门的时候拿它判断「是不是别的任务」。</summary>
    private readonly List<uint> guardBatch = new();

    /// <summary>这一个部族已经接到几个任务。</summary>
    private int acceptedThisTribe;

    public Runner(
        Config config,
        Travel travel,
        Allowance allowance,
        Aetherytes aetherytes,
        Jobs jobs,
        QuestLauncher quests,
        IObjectTable objects,
        IClientState clientState,
        ICondition condition,
        IChatGui chat,
        IPluginLog log)
    {
        this.config = config;
        this.travel = travel;
        this.allowance = allowance;
        this.aetherytes = aetherytes;
        this.jobs = jobs;
        this.quests = quests;
        this.objects = objects;
        this.clientState = clientState;
        this.condition = condition;
        this.chat = chat;
        this.log = log;
    }

    public bool Running => this.stage is not (Stage.Idle or Stage.Done);

    public Stage CurrentStage => this.stage;

    /// <summary>收工了但还在看着 Questionable。</summary>
    public bool GuardActive => this.stage == Stage.Guard;

    /// <summary>守门还剩几分钟。0 = 没在守。</summary>
    public int GuardMinutesLeft
        => this.stage != Stage.Guard ? 0 : Math.Max(0, (int)Math.Ceiling((this.guardUntil - DateTime.UtcNow).TotalMinutes));

    public string Status { get; private set; } = "空闲";

    public string Progress => this.queue.Count == 0
        ? string.Empty
        : $"{Math.Min(this.index + 1, this.queue.Count)}/{this.queue.Count}";

    public Tribe? Current => this.index >= 0 && this.index < this.queue.Count ? this.queue[this.index] : null;

    public void Start()
    {
        var tribes = this.config.Resolve();
        if (tribes.Count == 0)
        {
            this.chat.Print("[蛮族召集] 先勾几个部族再开始。");
            return;
        }

        if (!this.travel.HasLifestream)
            this.chat.Print("[蛮族召集] 没检测到 Lifestream，跨图传送会失败。");

        // 额度先看一眼，只做提示。读数还没在实机上跟游戏里的数字对过，
        // 所以不让它决定「跑不跑」——宁可多跑一趟，也不能因为读错而罢工。
        var remaining = this.allowance.Remaining;
        if (remaining == 0)
            this.chat.Print($"[蛮族召集] 今日剩余限额 0/{Allowance.Max}，可能一个都接不到。{Allowance.ResetText}。");

        var want = tribes.Count * 3;
        if (remaining > 0)
        {
            this.chat.Print(remaining >= want
                ? $"[蛮族召集] 今日剩余限额 {remaining}/{Allowance.Max}，够跑这 {tribes.Count} 个部族。"
                : $"[蛮族召集] 今日只剩 {remaining} 个限额，接到用完就停。");
        }

        this.queue = tribes;
        this.index = 0;
        this.acceptedQuestIds.Clear();
        this.guardBatch.Clear();
        this.guardUntil = DateTime.MinValue;
        this.travel.ResetCounters();

        if (this.config.AutoStartQuestionable && !this.quests.Available)
            this.chat.Print("[蛮族召集] 没检测到 Questionable 的 IPC，接完后会退回 /qst start。");

        if (this.config.QuestBeforeNext)
        {
            this.chat.Print(this.quests.Available
                ? "[蛮族召集] 每一站接完会一个一个做完、交掉，再切下一个职业。"
                : "[蛮族召集] 没检测到 Questionable，做不了任务，会退回「接完就走」。");

            if (this.quests.Available && !this.quests.CanPin)
                this.chat.Print("[蛮族召集] Questionable 版本偏老，没有优先级接口，只能用单任务模式（对已接的任务可能不动）。建议更新。");
        }

        this.chat.Print($"[蛮族召集] 开始，共 {tribes.Count} 个部族。");
        this.BeginTribe();
    }

    /// <summary>
    /// 开始跑当前这一站：先换成这个部族要求的套装，再出发。
    ///
    /// 换装放在传送前，不是到达后——传送动画那几秒正好用来换，
    /// 到了就能直接接任务，不用站在原地等换装动作做完。
    /// </summary>
    private void BeginTribe()
    {
        var tribe = this.Current;
        if (tribe == null)
        {
            this.Finish();
            return;
        }

        var gearset = this.config.GearsetFor(tribe);

        if (!this.config.AutoSwitchGearset || gearset <= 0)
        {
            this.BeginPreparing();
            return;
        }

        this.switchTarget = gearset;

        // 索引对上不代表穿在身上：玩家手动换过职业，CurrentGearsetIndex 还停在旧值。
        // 这里连职业一起比，不然「做完战斗部族换采集部族」会被判成「已经穿着」直接跳过。
        if (this.jobs.IsWearing(gearset))
        {
            this.log.Information($"[TribalCall] {tribe.ShortName}：已穿套装 #{gearset}（职业 {this.jobs.PlayerJobId}），直接出发");
            this.chat.Print($"[蛮族召集] {tribe.ShortName} 已经是套装 #{gearset}，直接出发。");
            this.BeginPreparing();
            return;
        }

        this.log.Information(
            $"[TribalCall] {tribe.ShortName}（{tribe.KindText}）需要套装 #{gearset}："
            + $"当前索引 {this.jobs.CurrentGearsetIndex + 1}、当前职业 {this.jobs.PlayerJobId}，开始切");

        this.chat.Print($"[蛮族召集] {tribe.ShortName}（{tribe.KindText}）：切套装 #{gearset}");
        this.stage = Stage.SwitchingJob;
        this.stageSince = DateTime.UtcNow;
        this.lastHintAt = DateTime.MinValue;
        this.lastSwitchRetryAt = DateTime.MinValue;
        this.Status = $"{tribe.ShortName}：切套装 #{gearset}";

        if (!this.jobs.Equip(gearset))
        {
            this.chat.Print($"[蛮族召集] {tribe.ShortName} 切套装 #{gearset} 没发出去，按当前职业跑。");
            this.BeginPreparing();
        }
    }

    private void BeginPreparing()
    {
        this.stage = Stage.Preparing;
        this.stageSince = DateTime.UtcNow;
        this.Status = this.queue.Count > 0 ? $"准备去 {this.queue[this.index].ShortName}" : "空闲";
    }

    public void Stop()
    {
        this.ReleaseQuestionable();
        this.travel.StopPath();
        this.stage = Stage.Idle;
        this.guardBatch.Clear();
        this.guardUntil = DateTime.MinValue;
        this.queue.Clear();
        this.index = 0;
        this.Status = "已停止";
    }

    public void Tick()
    {
        if (this.stage is Stage.Idle or Stage.Done)
            return;

        // 守门阶段没有「当前部族」了，必须单独走——否则会落到下面 Current == null 的 Finish 里打转
        if (this.stage == Stage.Guard)
        {
            this.TickGuard();
            return;
        }

        var tribe = this.Current;
        if (tribe == null)
        {
            this.Finish();
            return;
        }

        switch (this.stage)
        {
            case Stage.SwitchingJob:
                this.TickSwitchingJob();
                break;
            case Stage.Preparing:
                this.TickPreparing(tribe);
                break;
            case Stage.Teleporting:
                this.TickTeleporting(tribe);
                break;
            case Stage.Walking:
                this.TickWalking(tribe);
                break;
            case Stage.AtSpot:
                this.TickAtSpot(tribe);
                break;
            case Stage.Questing:
                this.TickQuesting(tribe);
                break;
        }
    }

    // ── 各阶段 ──────────────────────────────────────────────

    private void TickSwitchingJob()
    {
        var elapsed = (DateTime.UtcNow - this.stageSince).TotalSeconds;

        // 索引和职业都对才算切完。只比索引的话，手动换过职业以后会一直误判成「已切好」。
        if (this.jobs.IsWearing(this.switchTarget))
        {
            this.chat.Print($"[蛮族召集] 已切到套装 #{this.switchTarget}，准备传送。");
            this.BeginPreparing();
            return;
        }

        // 过图、战斗中、骑在坐骑上换不了装。15 秒内每 3 秒重发一次，
        // 不给一次失败就放弃的机会——上一次就是被拒一次然后「按当前职业跑」跑到最后。
        var waitSeconds = this.condition[ConditionFlag.BetweenAreas] ? 45 : 15;
        if (elapsed < waitSeconds)
        {
            if ((DateTime.UtcNow - this.lastSwitchRetryAt).TotalSeconds > 3)
            {
                this.lastSwitchRetryAt = DateTime.UtcNow;
                this.jobs.Equip(this.switchTarget);
            }

            return;
        }

        this.log.Warning(
            $"[TribalCall] 套装 #{this.switchTarget} 切不过去："
            + $"当前索引 {this.jobs.CurrentGearsetIndex + 1}、当前职业 {this.jobs.PlayerJobId}");
        this.chat.Print($"[蛮族召集] 没切到套装 #{this.switchTarget}（现在是 #{this.jobs.CurrentGearsetIndex + 1}），按当前职业跑。");
        this.BeginPreparing();
    }

    private void TickPreparing(Tribe tribe)
    {
        if (this.clientState.TerritoryType == tribe.TerritoryId)
        {
            this.chat.Print($"[蛮族召集] 已经在 {tribe.PlaceName}，直接走去接取点。");
            this.log.Information($"[TribalCall] 已经在 {tribe.PlaceName}，直接走");
            this.BeginWalk(tribe);
            return;
        }

        if (!this.travel.HasLifestream)
        {
            this.Fail($"{tribe.ShortName}：没装 Lifestream，传不过去");
            return;
        }

        if (this.travel.LifestreamBusy)
        {
            this.Hint("Lifestream 还在忙（上一条传送没结束），等它空出来再发。", 10);
            return;
        }

        // 传送点用查表算出来的「同图最近大水晶」，内置行号只当兜底
        var nearest = this.aetherytes.For(tribe);
        var aetheryteId = nearest?.Id ?? tribe.AetheryteId;
        var aetheryteName = nearest?.Name ?? tribe.AetheryteName;

        if (!this.travel.TeleportToAetheryte(aetheryteId, aetheryteName))
        {
            this.Fail($"{tribe.ShortName}：Lifestream 传送没发出去");
            return;
        }

        this.chat.Print($"[蛮族召集] 传送去 {tribe.PlaceName}（{aetheryteName}），读条中…");
        this.stage = Stage.Teleporting;
        this.stageSince = DateTime.UtcNow;
        this.lastHintAt = DateTime.MinValue;
        this.Status = $"传送去 {tribe.PlaceName}（{aetheryteName}）";
    }

    private void TickTeleporting(Tribe tribe)
    {
        if (this.clientState.TerritoryType == tribe.TerritoryId && this.objects.LocalPlayer != null)
        {
            // 刚落地时人物还没站住，等一小会儿再算路线
            if ((DateTime.UtcNow - this.stageSince).TotalSeconds < 1.5)
                return;

            this.BeginWalk(tribe);
            return;
        }

        var waited = (DateTime.UtcNow - this.stageSince).TotalSeconds;

        if (waited > TeleportTimeoutSeconds)
        {
            this.Fail($"{tribe.ShortName}：等传送超时（{TeleportTimeoutSeconds:F0} 秒）");
            return;
        }

        // 读条那十几秒本来就安静，隔一会儿报一句，别让人以为卡死了
        if (waited > 8)
            this.Hint($"等读条 / 过图中…已 {waited:F0} 秒", 12);
    }

    private void BeginWalk(Tribe tribe)
    {
        if (!this.travel.HasNavmesh)
        {
            this.Fail($"{tribe.ShortName}：没装 vnavmesh，走不过去");
            return;
        }

        var player = this.objects.LocalPlayer;
        var distance = player == null ? -1f : Flat(player.Position, tribe.Position);
        this.chat.Print(distance >= 0
            ? $"[蛮族召集] 开始走，离接取点还有 {distance:F0} 米。"
            : "[蛮族召集] 开始走。");

        // 传送落地是站着的，vnavmesh 只管走不管骑。远路先上坐骑，能飞才飞得起来。
        this.mountTries = 0;
        this.lastMountAt = DateTime.UtcNow;
        if (distance > 20)
        {
            this.chat.Print(this.travel.TryMount()
                ? "[蛮族召集] 上坐骑，骑马过去。"
                : "[蛮族召集] 坐骑没上成（战斗中或没解锁），先跑。");
        }

        this.stage = Stage.Walking;
        this.stageSince = DateTime.UtcNow;
        this.lastHintAt = DateTime.MinValue;
        this.lastMoveCommand = DateTime.MinValue;
        this.pathTries = 0;
        this.followTries = 0;

        // 上一站可能还有没算完的寻路，先掐掉，免得算完把折线发到这一站来
        this.travel.CancelPath();
        this.Status = $"走去 {tribe.ShortName} 的接取点";
    }

    private void TickWalking(Tribe tribe)
    {
        var player = this.objects.LocalPlayer;
        if (player == null)
            return;

        // 判到位只看平面距离 + 一个高度容差。
        // NPC 站在台阶/平台上时，它的 Y 比脚下地面高一截，用 3D 距离会永远差那么一米到不了，
        // 表现就是「在旁边来来回回走个不停」。这个坑在潜水艇插件上踩过一次。
        var flat = Flat(player.Position, tribe.Position);
        var heightGap = MathF.Abs(player.Position.Y - tribe.Position.Y);

        if (flat <= ArriveDistance && heightGap <= 10f)
        {
            this.travel.StopPath();
            this.BeginAtSpot(tribe);
            return;
        }

        if ((DateTime.UtcNow - this.stageSince).TotalSeconds > WalkTimeoutSeconds)
        {
            this.Fail($"{tribe.ShortName}：走了 {WalkTimeoutSeconds:F0} 秒还没到（平面还差 {flat:F0} 米）");
            return;
        }

        // 走不动了但已经很近：vnavmesh 遇到台阶、门槛会放弃，剩下这十几米自己凑过去就行
        // 接任务时按 20 米内找 NPC，够得着
        if (flat <= 12f
            && this.lastMoveCommand != DateTime.MinValue
            && !this.travel.PathRunning
            && (DateTime.UtcNow - this.lastMoveCommand).TotalSeconds > 1.5)
        {
            this.chat.Print($"[蛮族召集] 剩下 {flat:F0} 米 vnavmesh 不肯走，就地找 NPC。");
            this.travel.StopPath();
            this.BeginAtSpot(tribe);
            return;
        }

        // 走路阶段一路盯着坐骑：被打下马、飞行落地断坐骑，都要重新骑
        if (flat > 20 && !this.travel.Mounted && !this.travel.InCombat && this.mountTries < 8
            && (DateTime.UtcNow - this.lastMountAt).TotalSeconds > 3)
        {
            this.lastMountAt = DateTime.UtcNow;
            this.mountTries++;
            this.travel.TryMount();
        }

        var territory = this.clientState.TerritoryType;

        // 上一条异步寻路算完了就自动下发折线；没算完就先等着，别叠第二条命令上去
        if (this.travel.Busy)
        {
            if (!this.travel.PollPath(territory))
            {
                this.Hint("没走过这条，正在算路…", 6);
                return;
            }

            this.lastMoveCommand = DateTime.UtcNow;
        }

        // 上一段路断了（被击退、被别的插件抢走、刚上坐骑中断）才重发。
        // 正常在走的时候一次都不发——以前是无条件每 2.5 秒问一遍 vnavmesh，
        // 那个接口每次都重跑完整 A*，同一条路一天要被算几十遍。
        if (!this.travel.PathRunning
            && (DateTime.UtcNow - this.lastMoveCommand).TotalSeconds > 2.5)
        {
            this.lastMoveCommand = DateTime.UtcNow;

            // 只有骑上坐骑才值得尝试飞行；飞不了就退回地面跑，别死磕
            var fly = this.config.AllowFly && this.travel.Mounted;

            // 一档：这条路以前算过，折线就在盘上，直接交回去走，零 A*。
            // 但同一条缓存连着接 4 次还没走到，说明它对这个落点已经不准了（地图改动、
            // 上次录在别的高度），删掉重算，别一直拿一条废折线来回蹭。
            if (this.followTries < 4
                && this.travel.TryFollowCached(territory, player.Position, tribe.Position, fly))
            {
                this.followTries++;
                this.Hint($"沿上次存的路线过去…还差 {flat:F0} 米", 15);
                return;
            }

            if (this.followTries >= 4)
            {
                this.travel.ForgetCached(territory, tribe.Position, fly);
                this.followTries = 0;
            }

            // 二档：真没算过，异步算一次，算出来的折线会被记住。
            // 同一个点最多算 3 次，再算不出来就交给三档的即时寻路兜底。
            if (this.pathTries < 3 && this.travel.RequestPath(player.Position, tribe.Position, fly))
            {
                this.pathTries++;
                this.Hint("没走过这条，正在算路…", 6);
                return;
            }

            // 三档：vnavmesh 太老没有异步接口，或者上面两档都不成，退回每次重算的那个
            if (!this.travel.MoveTo(tribe.Position, fly) && fly)
                this.travel.MoveTo(tribe.Position, false);
        }

        // 走路是最安静的阶段，隔十几秒报一次剩多远，卡住了也能立刻看出来
        if (this.travel.PathRunning)
            this.Hint($"走过去中…还差 {flat:F0} 米", 15);
        else if (!this.travel.NavReady)
            this.Hint("导航网格还在生成，等它好了会自动走。", 10);
        else
            this.Hint($"vnavmesh 没接下这趟路（离接取点 {flat:F0} 米），正在重试", 8);
    }

    private void BeginAtSpot(Tribe tribe)
    {
        var npc = this.NearestQuestNpc(tribe);
        this.chat.Print(npc == null
            ? $"[蛮族召集] 到位置了，附近没找到可交互的 NPC，先按自动交互试试。"
            : $"[蛮族召集] 到位置了，找 {npc.Name} 接任务。");

        this.stage = Stage.AtSpot;
        this.stageSince = DateTime.UtcNow;
        this.lastHintAt = DateTime.MinValue;
        this.knownQuests = SnapshotQuests();
        this.interactTries = 0;
        this.listTries = 0;
        this.acceptedThisTribe = 0;

        // 每站单独记账：等到这一批全交掉，才算这一站结束
        this.tribeQuestIds.Clear();
        this.questHanded.Clear();
        this.lastQuestStartAt = DateTime.MinValue;
        this.Status = $"在 {tribe.ShortName} 接任务";
    }

    private void TickAtSpot(Tribe tribe)
    {
        // 接没接上，看任务列表里有没有多出新 id。这个信号比「窗口关了」可靠：
        // 窗口会被别的插件关掉、会被动画挡掉，但任务列表不会骗人。
        // 记 id 而不是只数个数——等下要把这些 id 交给 Questionable 点名做。
        var current = SnapshotQuests();
        var fresh = current.Where(id => !this.knownQuests.Contains(id)).ToList();

        if (fresh.Count > 0)
        {
            this.acceptedThisTribe += fresh.Count;
            this.acceptedQuestIds.AddRange(fresh);
            this.tribeQuestIds.AddRange(fresh);
            this.knownQuests = current;

            var left = this.allowance.Remaining;
            this.chat.Print(left >= 0
                ? $"[蛮族召集] {tribe.ShortName} 接到第 {this.acceptedThisTribe} 个，今日剩余限额 {left}/{Allowance.Max}。"
                : $"[蛮族召集] {tribe.ShortName} 接到第 {this.acceptedThisTribe} 个。");

            if (left == 0)
                this.chat.Print($"[蛮族召集] 限额看起来已经用完。{Allowance.ResetText}。");

            // 一个部族一天能接三个，接完一个还得接着接，别急着走
            this.listTries = 0;
            this.interactTries = 0;
            this.stageSince = DateTime.UtcNow;
            this.Status = $"{tribe.ShortName}：已接 {this.acceptedThisTribe} 个，继续";
            return;
        }

        // 一个部族一天就三个，接到三个就收手，去把这一批做掉
        if (this.acceptedThisTribe >= 3)
        {
            this.chat.Print($"[蛮族召集] {tribe.ShortName} 三个都接了。");
            this.LeaveTribe(tribe);
            return;
        }

        // 任务列表（当天有哪几个可接）——选第一个
        if (Addons.Shown(Addons.SelectIconString) && this.listTries < 6)
        {
            if (Addons.Fire(Addons.SelectIconString, 0))
            {
                this.listTries++;
                this.log.Information($"[TribalCall] 任务列表选第 1 项（第 {this.listTries} 次）");
            }

            return;
        }

        // 任务详情页的「接受」。DR 的自动接任务会点这个，没装 DR 时由我们兜底。
        if (Addons.Shown(Addons.JournalAccept) && this.listTries < 6)
        {
            if (Addons.Fire(Addons.JournalAccept, 0))
                this.listTries++;

            return;
        }

        var waited = (DateTime.UtcNow - this.stageSince).TotalSeconds;

        // 已经接到手的，多给一点时间等下一个——当天只剩一两个可接的时候，
        // 列表刷得慢一点，25 秒会误判成「接完了」。
        var interactBudget = this.acceptedThisTribe == 0 ? InteractTimeoutSeconds : InteractTimeoutSeconds + 15;

        if (waited > interactBudget)
        {
            if (this.acceptedThisTribe == 0)
            {
                this.chat.Print($"[蛮族召集] {tribe.ShortName} 没接到任务（今天可能已经接完了）。");
                this.Advance();
                return;
            }

            this.chat.Print($"[蛮族召集] {tribe.ShortName} 一共接了 {this.acceptedThisTribe} 个。");
            this.LeaveTribe(tribe);
            return;
        }

        // 站在 NPC 面前半天没动静，是最容易被当成「卡死」的一段，报一句现在在点哪个窗口
        if (waited > 8)
        {
            var waiting = Addons.Shown(Addons.SelectIconString) ? "在任务列表里选任务"
                : Addons.Shown(Addons.JournalAccept) ? "在任务详情页点接受"
                : "在点 NPC 对话（可能被别的窗口挡着）";
            this.Hint($"还没接到任务，{waiting}…已 {waited:F0} 秒", 8);
        }

        if (!this.config.AutoInteract || this.interactTries >= 3)
            return;

        if ((DateTime.UtcNow - this.stageSince).TotalSeconds < 1.0 + (this.interactTries * 4))
            return;

        var npc = this.NearestQuestNpc(tribe);
        if (npc == null)
            return;

        this.interactTries++;
        this.Interact(npc);
        this.log.Information($"[TribalCall] 交互 {npc.Name}（第 {this.interactTries} 次）");
    }

    // ── 做完这一批再走 ──────────────────────────────────────

    /// <summary>
    /// 这一站的任务接完了。默认先把这一批做完、交掉，再切职业去下一站——
    /// 刚接完就换职业的话，为了接任务才切的那套装备等于白切，
    /// 而且做任务、交任务同样要穿对应职业。
    /// </summary>
    private void LeaveTribe(Tribe tribe)
    {
        if (!this.config.QuestBeforeNext || this.tribeQuestIds.Count == 0)
        {
            this.Advance();
            return;
        }

        if (!this.quests.Available)
        {
            this.chat.Print("[蛮族召集] 没检测到 Questionable，没法自动做任务，直接去下一个部族。");
            this.Advance();
            return;
        }

        this.BeginQuesting(tribe);
    }

    private void BeginQuesting(Tribe tribe)
    {
        this.travel.StopPath();
        this.stage = Stage.Questing;
        this.stageSince = DateTime.UtcNow;
        this.lastHintAt = DateTime.MinValue;
        this.lastQuestStartAt = DateTime.MinValue;
        this.lastQuestStopAt = DateTime.MinValue;
        this.questPollAt = DateTime.MinValue;
        this.questHanded.Clear();
        this.pinnedQuest = 0;

        // 记下这一轮交给它的所有任务：收工守门时靠它区分「我们的」和「身上别的老任务」
        foreach (var id in this.tribeQuestIds)
        {
            if (!this.guardBatch.Contains(id))
                this.guardBatch.Add(id);
        }

        // 待会儿要改 Questionable 的优先级列表，先把用户自己那份存起来
        this.priorityBackup = this.quests.CanPin ? this.quests.ExportPriority() : string.Empty;

        this.chat.Print($"[蛮族召集] {tribe.ShortName} 的 {this.tribeQuestIds.Count} 个任务交给 Questionable，一个一个做，做完再切下一个职业。");
        this.Status = $"{tribe.ShortName}：等 Questionable 做完 {this.tribeQuestIds.Count} 个任务";

        // 先锁第一个，Tick 里再兜底
        this.pinnedQuest = this.tribeQuestIds[0];
        this.PinQuest(this.pinnedQuest);
    }

    /// <summary>
    /// 把一个任务锁成「唯一目标」再启动。
    ///
    /// 不能用 Questionable 的「单任务」接口：任务已经在任务栏里的时候，
    /// 它 1 毫秒就判定完成并退回手动模式，一步都不做（日志里能直接看到）。
    /// 所以走普通模式 + 优先级列表只留这一个任务——它取任务时优先级优先，
    /// 于是只能做这一个，不会顺手去翻以前接过的别的任务。
    /// </summary>
    private void PinQuest(uint questId)
    {
        this.lastQuestStartAt = DateTime.UtcNow;
        this.questHanded.Add(questId);

        if (this.quests.Pin(questId))
            this.log.Information($"[TribalCall] 已把任务 {questId} 锁给 Questionable");
        else
            this.log.Warning($"[TribalCall] 任务 {questId} 锁不住（Questionable 没接住）");
    }

    private void StopQuestionable()
    {
        this.lastQuestStopAt = DateTime.UtcNow;
        this.quests.Stop();
    }

    /// <summary>
    /// 收工：停下 Questionable，把用户的优先级列表原样还回去。
    /// 不还的话，用户自己的优先级列表会被我们改成「只剩一个蛮族任务」。
    /// </summary>
    private void ReleaseQuestionable()
    {
        // 这一站根本没交给它，就别去碰它——用户可能自己正开着 Questionable 在做别的
        if (this.pinnedQuest == 0 && string.IsNullOrEmpty(this.priorityBackup))
            return;

        this.StopQuestionable();
        this.pinnedQuest = 0;
        this.questHanded.Clear();

        if (!string.IsNullOrEmpty(this.priorityBackup))
        {
            this.quests.RestorePriority(this.priorityBackup);
            this.log.Information("[TribalCall] 已还原 Questionable 的优先级列表");
        }

        this.priorityBackup = string.Empty;
    }

    private void TickQuesting(Tribe tribe)
    {
        // 0.2 秒一次：做完一个任务后 Questionable 会立刻挑下一个，
        // 一秒一次的话它已经能跑出去好几步了。
        if ((DateTime.UtcNow - this.questPollAt).TotalSeconds < 0.2)
            return;

        this.questPollAt = DateTime.UtcNow;

        // 交掉的任务会从任务列表里消失，这是「做完了」最可靠的信号。
        // 窗口、提示、日志都可能骗人，任务列表不会。
        var alive = this.AliveTribeQuests();

        if (alive.Count == 0)
        {
            this.chat.Print($"[蛮族召集] {tribe.ShortName} 的 {this.tribeQuestIds.Count} 个任务都做完了。");
            this.ReleaseQuestionable();
            this.Advance();
            return;
        }

        // 锁着的那个交掉了：立刻停，别让它自己挑下一个
        if (this.pinnedQuest != 0 && !alive.Contains(this.pinnedQuest))
        {
            this.log.Information($"[TribalCall] 任务 {this.pinnedQuest} 已交，停下换下一个");
            this.StopQuestionable();
            this.pinnedQuest = 0;
        }

        // 还没锁，或者上一个已经收掉：锁下一个还挂着的
        if (this.pinnedQuest == 0)
        {
            this.pinnedQuest = alive[0];
            this.PinQuest(this.pinnedQuest);
        }

        // 它跑去做别的任务了（以前接过的）：立刻掐掉。
        // 这是这次要根治的那个问题——优先级列表有时候会被它自己的优先级操作顶掉，
        // 所以这里再加一道硬拦。
        var doing = this.quests.CurrentQuest;
        if (doing != 0 && doing != this.pinnedQuest
            && (DateTime.UtcNow - this.lastQuestStopAt).TotalSeconds > 1.0)
        {
            this.log.Information($"[TribalCall] Questionable 在做 {doing}，不是锁定的 {this.pinnedQuest}，掐掉");
            this.StopQuestionable();
            this.Hint($"Questionable 跑去做别的任务了（{doing}），已掐掉，回到 {this.pinnedQuest}。", 15);
            return;
        }

        // 停着不动（被我们停过、或者自己退出手动模式）：过几秒重新拉起来
        if (!this.quests.Running
            && this.pinnedQuest != 0
            && (DateTime.UtcNow - this.lastQuestStartAt).TotalSeconds > 5
            && (DateTime.UtcNow - this.lastQuestStopAt).TotalSeconds > 2)
        {
            this.PinQuest(this.pinnedQuest);
        }

        var waited = (DateTime.UtcNow - this.stageSince).TotalSeconds;
        var budget = ((this.tribeQuestIds.Count * QuestMinutesPerTask) + 5) * 60;

        if (waited > budget)
        {
            this.chat.Print($"[蛮族召集] {tribe.ShortName} 等了 {waited / 60:F0} 分钟还剩 {alive.Count} 个没做完，先跳过这个部族。");
            this.ReleaseQuestionable();
            this.Advance();
            return;
        }

        var done = this.tribeQuestIds.Count - alive.Count;
        this.Status = $"{tribe.ShortName}：任务 {done}/{this.tribeQuestIds.Count} 完成，正在做 {this.pinnedQuest}";
        this.Hint(
            $"{tribe.ShortName} 任务 {done}/{this.tribeQuestIds.Count}，"
            + (this.quests.Running ? $"正在做 {this.pinnedQuest}" : "等 Questionable 接住")
            + "…",
            45);
    }

    /// <summary>这一站接的任务里，现在还挂在身上的那些。</summary>
    private List<uint> AliveTribeQuests()
    {
        var now = SnapshotQuests();
        return this.tribeQuestIds.Where(now.Contains).ToList();
    }

    // ── 工具 ────────────────────────────────────────────────

    /// <summary>
    /// 阶段内的进度提示。同一类提示最多每 <paramref name="everySeconds"/> 秒一条，
    /// 既不刷屏，也不会让人对着一行「开始」干等几分钟不知道在干嘛。
    /// </summary>
    private void Hint(string text, double everySeconds)
    {
        if ((DateTime.UtcNow - this.lastHintAt).TotalSeconds < everySeconds)
            return;

        this.lastHintAt = DateTime.UtcNow;
        this.chat.Print($"[蛮族召集] {text}");
    }

    /// <summary>接取点附近最近的可交互 NPC。</summary>
    private IGameObject? NearestQuestNpc(Tribe tribe)
    {
        return this.objects
            .Where(o => o.IsValid() && o.ObjectKind is ObjectKind.EventNpc or ObjectKind.EventObj)
            .Select(o => (Obj: o, Distance: Vector3.Distance(o.Position, tribe.Position)))
            .Where(x => x.Distance <= 20f)
            .OrderBy(x => x.Distance)
            .Select(x => (IGameObject?)x.Obj)
            .FirstOrDefault();
    }

    private unsafe bool Interact(IGameObject obj)
    {
        if (obj == null || !obj.IsValid())
            return false;

        var system = TargetSystem.Instance();
        if (system == null)
            return false;

        return system->InteractWithObject(
            (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address, true) != 0;
    }

    /// <summary>当前身上已接的普通任务 id。接任务前后的差集就是「新接了几个」。</summary>
    private static unsafe HashSet<uint> SnapshotQuests()
    {
        var set = new HashSet<uint>();
        var manager = QuestManager.Instance();
        if (manager == null)
            return set;

        foreach (var quest in manager->NormalQuests)
        {
            if (quest.QuestId != 0)
                set.Add(quest.QuestId);
        }

        return set;
    }

    private static float Flat(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt((dx * dx) + (dz * dz));
    }

    private void Advance()
    {
        // 离开这一站之前一定把 Questionable 收掉、优先级列表还回去，
        // 否则它会跟着我们去下一张图继续做别的任务。
        this.ReleaseQuestionable();
        this.travel.StopPath();
        this.index++;
        this.stageSince = DateTime.UtcNow;
        this.lastMoveCommand = DateTime.MinValue;

        if (this.index >= this.queue.Count)
        {
            this.Finish();
            return;
        }

        // 下一站可能要求另一种职业（战斗/生产/采集），走之前先换
        this.BeginTribe();
    }

    private void Finish(string? note = null)
    {
        this.ReleaseQuestionable();

        this.Status = "全部跑完";
        this.chat.Print(note == null
            ? $"[蛮族召集] 跑完了，这轮一共接到 {this.acceptedQuestIds.Count} 个任务。"
            : $"[蛮族召集] {note}。{Allowance.ResetText}。");

        // 正常情况下每一站都是做完才走，只有用户关掉「做完再切」或某一站超时，
        // 身上才会剩下没做的。这里不再替用户启动 Questionable——
        // 一启动它就是普通模式，会把以前接过的任务全做一遍，那是另一个坑。
        var pending = this.AliveAccepted();
        if (pending.Count > 0)
            this.chat.Print($"[蛮族召集] 还剩 {pending.Count} 个任务没做（不是这一批没做完，就是被跳过了），要做得自己开 Questionable。");

        // 收工之后如果还有人（或者自己手滑）去点 Questionable 的开始，
        // 它同样会拿普通模式把身上几年前接的任务全做一遍。
        // 守一会儿，拦住第一次，并且说清楚是谁启动的。
        if (this.config.GuardAfterFinish && this.guardBatch.Count > 0 && this.quests.Available)
        {
            this.BeginGuard(note);
            return;
        }

        // 回到 Idle 之前留个 Done 状态，UI 上能看出「刚刚跑完」而不是「没启动过」
        this.stage = Stage.Idle;
        this.Status = note == null ? "全部跑完" : note;
    }

    /// <summary>
    /// 收工后守门：这一批都交掉了，Questionable 只要还在跑，
    /// 就一定是被外部启动去做别的任务了。拦一次，然后收手。
    /// </summary>
    private void BeginGuard(string? note)
    {
        var minutes = Math.Clamp(this.config.GuardMinutes, 1, 180);

        this.stage = Stage.Guard;
        this.stageSince = DateTime.UtcNow;
        this.guardUntil = DateTime.UtcNow.AddMinutes(minutes);
        this.guardCheckAt = DateTime.MinValue;
        this.Status = (note == null ? "全部跑完" : note) + $" · 盯着 Questionable（{minutes} 分钟）";

        this.chat.Print(
            $"[蛮族召集] 这一批做完了。接下来 {minutes} 分钟我盯着 Questionable："
            + "它只要被启动（不管是谁点的开始），它就会去接做身上别的老任务，我直接按停。"
            + "要自己接着用它做别的，输入 /tc guard off。");
    }

    private void TickGuard()
    {
        var now = DateTime.UtcNow;

        if (now >= this.guardUntil)
        {
            this.EndGuard();
            return;
        }

        if ((now - this.guardCheckAt).TotalSeconds < 0.5)
            return;

        this.guardCheckAt = now;

        var left = (int)Math.Ceiling((this.guardUntil - now).TotalMinutes);
        this.Status = $"全部跑完 · 盯着 Questionable（剩 {left} 分钟）";

        if (!this.quests.Running)
            return;

        // 这一批已经全交掉了，它还在跑，只可能是有人点了开始。
        var doing = this.quests.CurrentQuest;
        this.quests.Stop();

        var what = doing == 0 ? "身上别的任务" : $"任务 {doing}";
        this.chat.Print(
            $"[蛮族召集] Questionable 被启动了，要去做{what}——那不是这一批，已经按停。"
            + "要自己用它做别的，输入 /tc guard off 再点开始。");
        this.log.Information($"[TribalCall] 守门拦下一次 Questionable 启动（当前任务 {doing}）");

        this.EndGuard();
    }

    private void EndGuard()
    {
        this.stage = Stage.Idle;
        this.guardBatch.Clear();
        this.guardUntil = DateTime.MinValue;
        this.Status = "全部跑完";
    }

    /// <summary>这一轮接的任务里，现在还挂在身上的那些。</summary>
    private List<uint> AliveAccepted()
    {
        var now = SnapshotQuests();
        return this.acceptedQuestIds.Where(now.Contains).ToList();
    }

    private void Fail(string reason)
    {
        this.travel.StopPath();
        this.chat.Print($"[蛮族召集] {reason}");
        this.Advance();
    }
}
