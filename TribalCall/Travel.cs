using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TribalCall;

/// <summary>
/// 移动：跨图交给 Lifestream，同图交给 vnavmesh。
///
/// 两个都是可选依赖——没装就退化成「只提示，不动手」，不报错也不妨碍别的功能。
/// IPC 名字在各个版本里改过几轮（<c>Path.MoveTo</c> / <c>SimpleMove.PathfindAndMoveTo</c>），
/// 所以这里两个都试，谁在就用谁，而不是写死一个然后等用户来报错。
/// </summary>
public sealed unsafe class Travel
{
    private readonly IPluginLog log;
    private readonly ICondition condition;

    private readonly ICallGateSubscriber<uint, byte, bool>? teleport;
    private readonly ICallGateSubscriber<string, object>? executeCommand;
    private readonly ICallGateSubscriber<bool>? lifesteamBusy;

    private readonly ICallGateSubscriber<Vector3, bool, bool>? moveToModern;
    private readonly ICallGateSubscriber<Vector3, bool, bool>? moveToLegacy;
    private readonly ICallGateSubscriber<bool>? pathRunning;
    private readonly ICallGateSubscriber<object>? pathStop;
    private readonly ICallGateSubscriber<bool>? navReady;

    public Travel(IDalamudPluginInterface pluginInterface, ICondition condition, IPluginLog log)
    {
        this.log = log;
        this.condition = condition;

        // Lifestream 2.6 的注册表里：Teleport(uint 以太之光行号, byte 子索引) -> bool
        // 比走 /li tp 命令更稳：不用管语言、不用管名字有没有重名。
        this.teleport = pluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        this.executeCommand = pluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand");
        this.lifesteamBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");

        this.moveToModern = pluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
        this.moveToLegacy = pluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.Path.MoveTo");
        this.pathRunning = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        this.pathStop = pluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        this.navReady = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
    }

    /// <summary>Lifestream 在不在（跨图必需）。</summary>
    public bool HasLifestream
        => this.teleport is { HasFunction: true } || this.executeCommand is { HasFunction: true };

    /// <summary>vnavmesh 在不在（同图走路必需）。</summary>
    public bool HasNavmesh
        => this.moveToModern is { HasFunction: true } || this.moveToLegacy is { HasFunction: true };

    /// <summary>
    /// 传送到某个以太之光。
    ///
    /// 优先用 <c>Lifestream.Teleport(行号, 0)</c>——行号是查表算出来的，
    /// 不受语言和名字写法影响；拿不到再退回 <c>ExecuteCommand("tp 名字")</c>。
    /// </summary>
    public bool TeleportToAetheryte(uint aetheryteId, string aetheryteName)
    {
        if (!this.HasLifestream)
            return false;

        try
        {
            if (this.teleport is { HasFunction: true } t && t.InvokeFunc(aetheryteId, 0))
            {
                this.log.Information($"[TribalCall] 传送：{aetheryteName}（#{aetheryteId}）");
                return true;
            }

            if (this.executeCommand is { HasFunction: true } cmd)
            {
                cmd.InvokeAction($"tp {aetheryteName}");
                this.log.Information($"[TribalCall] 传送（命令兜底）：/li tp {aetheryteName}");
                return true;
            }
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] Lifestream 传送失败");
        }

        return false;
    }

    /// <summary>Lifestream 正在跑（传送动画/读图），这时候别去插别的动作。</summary>
    public bool LifestreamBusy
    {
        get
        {
            try
            {
                return this.lifesteamBusy is { HasFunction: true } busy && busy.InvokeFunc();
            }
            catch
            {
                return false;
            }
        }
    }

    public bool NavReady
    {
        get
        {
            try
            {
                return this.navReady is not { HasFunction: true } ready || ready.InvokeFunc();
            }
            catch
            {
                return false;
            }
        }
    }

    public bool PathRunning
    {
        get
        {
            try
            {
                return this.pathRunning is { HasFunction: true } running && running.InvokeFunc();
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 朝世界坐标走过去（站到目标身边约 1m 就停）。
    /// 返回的是 vnavmesh 的真实结果——它拒绝这趟路（导航网格没生成、目标不可达）时是 false，
    /// 以前这里一律当成发出去成功，结果就是站着一动不动还没人知道。
    /// </summary>
    public bool MoveTo(Vector3 destination, bool fly)
    {
        try
        {
            // 新版路径先试；它拒绝（网格没建好、目标点不可达）再试旧入口
            if (this.moveToModern is { HasFunction: true } modern && modern.InvokeFunc(destination, fly))
                return true;

            if (this.moveToLegacy is { HasFunction: true } legacy && legacy.InvokeFunc(destination, fly))
                return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] vnavmesh 寻路失败");
        }

        return false;
    }

    /// <summary>已经骑上了。</summary>
    public bool Mounted
    {
        get
        {
            try
            {
                return this.condition[ConditionFlag.Mounted];
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>战斗中骑不上，也别去按。</summary>
    public bool InCombat
    {
        get
        {
            try
            {
                return this.condition[ConditionFlag.InCombat];
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 上坐骑。走 <c>ActionManager.UseAction(ActionType.Mount, 0)</c>，
    /// 跟按「随机坐骑」是同一个入口——不依赖快捷键和语言。
    /// 骑上要一两秒，这里只负责发出去，别指望返回 true 就已经骑上了。
    /// </summary>
    public bool TryMount()
    {
        if (this.Mounted)
            return true;

        if (this.InCombat)
            return false;

        try
        {
            var manager = ActionManager.Instance();
            if (manager == null)
                return false;

            // 先走「随机坐骑」通用动作（编号 9），这是各家插件都用的一条；
            // 不行再退纯粹的坐骑动作，某些客户端对前者没反应。
            if (manager->UseAction(ActionType.GeneralAction, 9))
                return true;

            return manager->UseAction(ActionType.Mount, 0);
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 上坐骑失败");
            return false;
        }
    }

    public void StopPath()
    {
        try
        {
            if (this.pathStop is { HasFunction: true })
                this.pathStop.InvokeAction();
        }
        catch
        {
            // 没装 vnavmesh
        }
    }
}
