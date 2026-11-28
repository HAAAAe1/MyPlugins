using System;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace TribalCall;

/// <summary>
/// 接完任务之后，把方向盘交给 Questionable。
///
/// 只做「让它开始」这一个动作，具体怎么走、怎么打是它的事——
/// 这里多写一行都是在跟它抢方向盘。
///
/// 优先用 IPC <c>Questionable.StartQuest</c> 点名任务：接了三四个任务时，
/// 不带参数地 start 会让它挑它自己想做的那个，不一定是我们刚接的。
/// IPC 对不上（签名变了 / 老版本没注册）再退到 <c>/qst start</c>。
/// </summary>
public sealed class QuestLauncher
{
    private readonly ICallGateSubscriber<uint, object>? startAction;
    private readonly ICallGateSubscriber<uint, bool>? startFunc;
    private readonly ICallGateSubscriber<bool>? isRunning;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;

    public QuestLauncher(IDalamudPluginInterface pluginInterface, ICommandManager commands, IPluginLog log)
    {
        this.commands = commands;
        this.log = log;

        // 对端是 Action<uint> 还是 Func<uint,bool> 不确定，两个都挂上，谁通走谁
        this.startAction = pluginInterface.GetIpcSubscriber<uint, object>("Questionable.StartQuest");
        this.startFunc = pluginInterface.GetIpcSubscriber<uint, bool>("Questionable.StartQuest");
        this.isRunning = pluginInterface.GetIpcSubscriber<bool>("Questionable.IsRunning");
    }

    /// <summary>Questionable 在不在。</summary>
    public bool Available
        => this.startAction is { HasFunction: true } || this.startFunc is { HasFunction: true };

    /// <summary>Questionable 是不是已经在跑了。</summary>
    public bool Running
    {
        get
        {
            try
            {
                return this.isRunning is { HasFunction: true } running && running.InvokeFunc();
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>让 Questionable 开始做某个任务。questId 为 0 时退化成「开始它自己挑的」。</summary>
    public bool Start(uint questId)
    {
        if (questId != 0)
        {
            try
            {
                if (this.startFunc is { HasFunction: true } func && func.InvokeFunc(questId))
                {
                    this.log.Information($"[TribalCall] Questionable.StartQuest({questId}) 已发出");
                    return true;
                }
            }
            catch (Exception ex)
            {
                this.log.Debug(ex, "[TribalCall] Questionable.StartQuest 走 Func 失败");
            }

            try
            {
                if (this.startAction is { HasFunction: true } action)
                {
                    action.InvokeAction(questId);
                    this.log.Information($"[TribalCall] Questionable.StartQuest({questId}) 已发出（Action）");
                    return true;
                }
            }
            catch (Exception ex)
            {
                this.log.Debug(ex, "[TribalCall] Questionable.StartQuest 走 Action 失败");
            }
        }

        // 兜底：Questionable 的文档命令，不带任务让它自己按队列走
        try
        {
            this.commands.ProcessCommand("/qst start");
            this.log.Information("[TribalCall] 已发 /qst start");
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 叫不动 Questionable");
            return false;
        }
    }

    /// <summary>
    /// 让它停下。只在「这一站超时跳过、要切职业传送去下一站」时用——
    /// 不停它的话，两套逻辑会同时抢移动，人就在原地抖。
    /// </summary>
    public bool Stop()
    {
        try
        {
            this.commands.ProcessCommand("/qst stop");
            this.log.Information("[TribalCall] 已发 /qst stop");
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 停 Questionable 失败");
            return false;
        }
    }
}
