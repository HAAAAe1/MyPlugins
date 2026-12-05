using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace TribalCall;

/// <summary>
/// 插件入口。整件事只有三段：<see cref="Travel"/> 负责过去，<see cref="Runner"/> 负责到点和接任务，
/// <see cref="Ui"/> 负责点选。任务过程不在这里——那是 Questionable 的活。
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    public const string CommandName = "/tribal";
    public const string AliasName = "/tc";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IChatGui chat;
    private readonly ICondition condition;
    private readonly IPluginLog log;

    private readonly Config config;
    private readonly Allowance allowance;
    private readonly Aetherytes aetherytes;
    private readonly Jobs jobs;
    private readonly QuestLauncher quests;
    private readonly Combat combat;
    private readonly Travel travel;
    private readonly Runner runner;
    private readonly Ui ui;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IFramework framework,
        IObjectTable objects,
        IClientState clientState,
        IDataManager data,
        IGameGui gui,
        IChatGui chat,
        ICondition condition,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.framework = framework;
        this.chat = chat;
        this.condition = condition;
        this.log = log;

        Addons.Initialize(gui, log);

        this.config = pluginInterface.GetPluginConfig() as Config ?? new Config();
        this.allowance = new Allowance(clientState, objects);
        this.aetherytes = new Aetherytes(data, log);
        this.jobs = new Jobs(objects, log);
        this.quests = new QuestLauncher(pluginInterface, commands, log);
        this.combat = new Combat(objects, condition, log);
        this.travel = new Travel(
            pluginInterface, condition, log,
            new PathCache(pluginInterface.GetPluginConfigDirectory(), log));
        this.runner = new Runner(
            this.config, this.travel, this.allowance, this.aetherytes, this.jobs, this.quests,
            objects, clientState, this.condition, chat, log);
        this.ui = new Ui(this.config, this.runner, this.travel, this.allowance, this.aetherytes, this.quests, this.combat, this.Save);

        this.commands.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "蛮族召集：/tribal | start | stop | status | allow | aetheryte | cache | attack | combat | guard | job | tp",
        });

        this.commands.AddHandler(AliasName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "同 /tribal",
            ShowInHelp = false,
        });

        pluginInterface.UiBuilder.Draw += this.ui.Draw;
        pluginInterface.UiBuilder.OpenConfigUi += this.ui.Toggle;
        pluginInterface.UiBuilder.OpenMainUi += this.ui.Toggle;

        this.framework.Update += this.OnUpdate;

        this.log.Information("[TribalCall] 已加载");
    }

    public string Name => "TribalCall";

    public void Dispose()
    {
        this.framework.Update -= this.OnUpdate;

        this.pluginInterface.UiBuilder.Draw -= this.ui.Draw;
        this.pluginInterface.UiBuilder.OpenConfigUi -= this.ui.Toggle;
        this.pluginInterface.UiBuilder.OpenMainUi -= this.ui.Toggle;

        this.commands.RemoveHandler(CommandName);
        this.commands.RemoveHandler(AliasName);

        this.runner.Stop();
        this.travel.FlushCache();
        this.Save();
    }

    private void Save() => this.pluginInterface.SavePluginConfig(this.config);

    private void OnUpdate(IFramework _)
    {
        try
        {
            this.runner.Tick();

            // 主动索敌只看阶段：到任务点、任务做起来、或者已经打起来了才找怪。
            // 跑图（Walking）不找，路边有怪也不理，坐骑能一路骑过去；
            // 以前只看「进战斗」，而任务点的怪大多站桩不咬人，于是到点也不打。
            var stage = this.runner.CurrentStage;
            var hunting = this.condition[ConditionFlag.InCombat]
                          || stage is Stage.AtSpot or Stage.Questing;

            this.combat.Tick(this.config, this.CombatAllowed(), hunting);
        }
        catch (Exception ex)
        {
            // 一拍出错不能把整个插件带下去，但要被看见
            this.log.Error(ex, "[TribalCall] Tick 出错");
            this.runner.Stop();
        }
    }

    /// <summary>
    /// 现在这个阶段该不该按技能。
    /// 传送/换装/准备三秒内不按；走路时只有已经进战斗才还手（免得为了路边怪停下来）；
    /// 其余时候（接任务、做任务、插件空闲）都可以，因为手动做任务时最需要它。
    /// </summary>
    /// <summary>是不是在副本里（副本 / 讨伐 / 大型任务 / 深层迷宫 / 特殊场景）。</summary>
    private bool InDuty()
    {
        return this.condition[ConditionFlag.BoundByDuty]
               || this.condition[ConditionFlag.BoundByDuty56]
               || this.condition[ConditionFlag.BoundByDuty95]
               || this.condition[ConditionFlag.WaitingForDuty];
    }

    private bool CombatAllowed()
    {
        // 副本里一律不按，没有任何例外。
        // 不管插件在跑什么、怪咬得多狠、是不是事件战斗，只要身上带着副本绑定就交给你自己打。
        // 放在白名单之前，是因为这条要压过其它一切判断。
        if (this.InDuty())
            return false;

        // 只有插件自己在跑蛮族的时候才允许碰键盘。
        //
        // 以前是「除了传送/换装/准备，其余都允许」，于是你打本的时候插件明明闲着（Idle），
        // 它照样把进战斗当成可以出手，一路 1/2/3、连发个不停。
        // 现在反过来列白名单：只有到任务点、任务进行中，才按。
        var stage = this.runner.CurrentStage;

        return stage switch
        {
            Stage.AtSpot or Stage.Questing => true,

            // 跑图路上被咬可以还手，但不能主动找怪
            Stage.Walking => this.condition[ConditionFlag.InCombat],

            _ => false,
        };
    }

    private void OnCommand(string command, string arguments)
    {
        var arg = arguments.Trim();

        // 套装号对不上的时候要能单独验证一次，不用等整轮跑起来
        if (arg.StartsWith("job", StringComparison.OrdinalIgnoreCase))
        {
            var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            this.ReportGearset(parts.Length > 1 ? parts[1] : null);
            return;
        }

        switch (arg.ToLowerInvariant())
        {
            case "":
                this.ui.Toggle();
                break;
            case "start":
                this.runner.Start();
                break;
            case "stop":
                this.runner.Stop();
                break;
            case "status":
                this.chat.Print($"[蛮族召集] {this.runner.Status} {this.runner.Progress}");
                this.chat.Print($"[蛮族召集] 今日剩余限额：{(this.allowance.Remaining < 0 ? "读不到" : $"{this.allowance.Remaining}/{Allowance.Max}")}（{Allowance.ResetText}）");
                this.chat.Print($"[蛮族召集] Lifestream：{(this.travel.HasLifestream ? "有" : "没有")}"
                                + $" · vnavmesh：{(this.travel.HasNavmesh ? "有" : "没有")}");
                this.chat.Print($"[蛮族召集] 已存路线 {this.travel.CacheCount} 条 · 本次命中 {this.travel.CacheHits}"
                                + $" · 实算 A* {this.travel.Pathfinds}");
                break;
            case "cache":
                this.chat.Print($"[蛮族召集] 已存路线 {this.travel.CacheCount} 条 · 本次命中 {this.travel.CacheHits}"
                                + $" · 实算 A* {this.travel.Pathfinds}");
                break;
            case "job":
            case "gearset":
                this.chat.Print($"[蛮族召集] 当前索引 #{this.jobs.CurrentGearsetIndex + 1}"
                                + $" · 当前职业 {this.jobs.PlayerJobId} · 共 {this.jobs.GearsetCount} 套");
                this.chat.Print($"[蛮族召集] 战斗 {this.jobs.Describe(this.config.CombatGearset)}"
                                + $" / 采集 {this.jobs.Describe(this.config.GatherGearset)}"
                                + $" / 生产 {this.jobs.Describe(this.config.CraftGearset)}");
                break;
            case "cache clear":
                this.travel.ClearCache();
                this.chat.Print("[蛮族召集] 寻路缓存已清空，下次会重新算。");
                break;
            case "attack":
            case "fight":
                this.config.AutoAttack = !this.config.AutoAttack;
                this.Save();
                this.chat.Print($"[蛮族召集] 自动按热键栏 1/2/3：{(this.config.AutoAttack ? "开" : "关")}");
                break;
            case "guard":
                this.config.GuardAfterFinish = !this.config.GuardAfterFinish;
                this.Save();
                this.chat.Print(this.config.GuardAfterFinish
                    ? $"[蛮族召集] 跑完后盯着 Questionable：开（{this.config.GuardMinutes} 分钟，谁启动它都按停）"
                    : "[蛮族召集] 跑完后盯着 Questionable：关");
                break;
            case "guard off":
                this.config.GuardAfterFinish = false;
                this.Save();

                // 当场解除，不用等下一轮
                if (this.runner.GuardActive)
                    this.runner.Stop();

                this.chat.Print("[蛮族召集] 不盯了。Questionable 现在归你自己管。");
                break;
            case "guard on":
                this.config.GuardAfterFinish = true;
                this.Save();
                this.chat.Print($"[蛮族召集] 跑完后盯着 Questionable：开（{this.config.GuardMinutes} 分钟）");
                break;
            case "attack why":
            case "combat":
                this.chat.Print($"[蛮族召集] 自动输出：{(this.config.AutoAttack ? "开" : "关")}");
                foreach (var line in this.combat.Diagnose(this.CombatAllowed()))
                    this.chat.Print($"[蛮族召集] {line}");

                this.chat.Print($"[蛮族召集] 阶段：{this.runner.CurrentStage} · {this.runner.Status}");
                break;
            case "allow":
            case "quota":
                var raw = this.allowance.Remaining;
                this.chat.Print($"[蛮族召集] 限额读数 {(raw < 0 ? "读不到" : raw.ToString())} / {Allowance.Max}"
                                + "（跟游戏里「今日剩余限额」对一下，不对就告诉我）");
                this.chat.Print($"[蛮族召集] {Allowance.ResetText}");
                break;
            case "aetheryte":
            case "tp":
                this.chat.Print("[蛮族召集] 每个部族会传送到哪块大水晶：");
                foreach (var tribe in Tribes.All)
                {
                    var choice = this.aetherytes.Resolve(tribe);

                    this.chat.Print(choice == null
                        ? $"[蛮族召集] {tribe.ShortName} · {tribe.PlaceName} → 查表失败，用内置 #{tribe.AetheryteId} {tribe.AetheryteName}"
                        : choice.Value.Pinned
                            ? $"[蛮族召集] {tribe.ShortName} → #{choice.Value.Id} {choice.Value.Name}（清单钉死）"
                            : $"[蛮族召集] {tribe.ShortName} → #{choice.Value.Id} {choice.Value.Name}（约 {choice.Value.Distance:F0} 米）");
                }

                break;
            default:
                this.chat.Print("[蛮族召集] 可用：start | stop | status | allow | aetheryte | job 编号 | cache | cache clear | attack | combat | guard [on|off] | tp");
                break;
        }
    }

    /// <summary>
    /// 套装号的单点验证：不带参数只报当前是第几套，带参数就当场切一次。
    /// 编号用的是游戏「套装列表」里显示的那个数字（1 起）。
    /// </summary>
    private void ReportGearset(string? spec)
    {
        var current = this.jobs.CurrentGearsetIndex;
        var count = this.jobs.GearsetCount;
        this.chat.Print($"[蛮族召集] 当前套装 #{(current < 0 ? "未知" : (current + 1).ToString())}"
                        + (count > 0 ? $"（共 {count} 套）" : string.Empty));

        if (spec == null || !int.TryParse(spec, out var id) || id <= 0)
        {
            this.chat.Print("[蛮族召集] 用法：/tc job 编号 —— 编号跟游戏套装列表里显示的一致");
            return;
        }

        if (!this.jobs.Equip(id))
        {
            this.chat.Print($"[蛮族召集] 切 #{id} 没发出去：没进游戏，或这个号超出套装数量。");
            return;
        }

        this.chat.Print($"[蛮族召集] 已发切套装 #{id}，看游戏里实际切到的是不是这一套。");
    }
}
