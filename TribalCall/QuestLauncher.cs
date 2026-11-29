using System;
using System.Globalization;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace TribalCall;

/// <summary>
/// 接完任务之后，把方向盘交给 Questionable。
///
/// 这里踩过两个坑，都跟 Questionable 的模式有关：
///
/// 1. <c>StartSingleQuest</c> 对「已经接在身上的任务」根本不管用。
///    它的实现是 SetNextQuest + AutomationType=SingleQuestA，
///    而 SingleQuestA→SingleQuestB 的切换只在「Questionable 自己把这个任务接下来」时才会发生。
///    任务已经在任务栏里，这一步被跳过，它 1 毫秒内就判定「单任务完成」→ 退回 Manual，
///    然后一动不动。日志里就是 SingleQuestA → SingleQuestB → Manual 三条同一毫秒。
///
/// 2. 于是只能退到 Automatic 模式，而 Automatic 会把身上所有能做的任务都做掉——
///    包括以前接过的别的任务。用户要的是「只做刚接的这三个」。
///
/// 现在的做法：Automatic + **优先级列表只留一个任务**。
/// Questionable 取任务时优先看优先级列表（GetNextStep 里那段 LINQ 会覆盖当前任务），
/// 列表里只有我们要的任务，它就只能做这一个。做完一个换下一个，
/// 全部做完就 Stop 并把用户原来的优先级列表原样还回去。
/// </summary>
public sealed class QuestLauncher
{
    private readonly ICallGateSubscriber<string, bool>? startQuest;
    private readonly ICallGateSubscriber<string, bool>? startSingle;
    private readonly ICallGateSubscriber<string, bool>? stop;
    private readonly ICallGateSubscriber<bool>? isRunning;
    private readonly ICallGateSubscriber<string>? currentQuestId;
    private readonly ICallGateSubscriber<string>? exportPriority;
    private readonly ICallGateSubscriber<string, bool>? importPriority;
    private readonly ICallGateSubscriber<bool>? clearPriority;
    private readonly ICallGateSubscriber<string, bool>? addPriority;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;

    public QuestLauncher(IDalamudPluginInterface pluginInterface, ICommandManager commands, IPluginLog log)
    {
        this.commands = commands;
        this.log = log;

        this.startQuest = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.StartQuest");
        this.startSingle = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.StartSingleQuest");
        this.stop = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.Stop");
        this.isRunning = pluginInterface.GetIpcSubscriber<bool>("Questionable.IsRunning");
        this.currentQuestId = pluginInterface.GetIpcSubscriber<string>("Questionable.GetCurrentQuestId");

        this.exportPriority = pluginInterface.GetIpcSubscriber<string>("Questionable.ExportQuestPriority");
        this.importPriority = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.ImportQuestPriority");
        this.clearPriority = pluginInterface.GetIpcSubscriber<bool>("Questionable.ClearQuestPriority");
        this.addPriority = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.AddQuestPriority");
    }

    /// <summary>Questionable 在不在。</summary>
    public bool Available
        => this.startQuest is { HasFunction: true }
           || this.startSingle is { HasFunction: true }
           || this.isRunning is { HasFunction: true };

    /// <summary>能不能锁死「只做一个」——需要优先级列表那一组接口。</summary>
    public bool CanPin
        => this.exportPriority is { HasFunction: true }
           && this.importPriority is { HasFunction: true }
           && this.clearPriority is { HasFunction: true }
           && this.addPriority is { HasFunction: true }
           && this.startQuest is { HasFunction: true };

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

    /// <summary>它现在在做哪个任务。0 = 没在做 / 读不到。</summary>
    public uint CurrentQuest
    {
        get
        {
            try
            {
                if (this.currentQuestId is not { HasFunction: true } ipc)
                    return 0;

                var text = ipc.InvokeFunc();
                return uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// 把用户的优先级列表导出来，改动前先存一份，跑完还回去。
    /// 导不出来就返回空串，之后不会去动它。
    /// </summary>
    public string ExportPriority()
    {
        try
        {
            return this.exportPriority is { HasFunction: true } ipc ? ipc.InvokeFunc() ?? string.Empty : string.Empty;
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "[TribalCall] 导出 Questionable 优先级失败");
            return string.Empty;
        }
    }

    /// <summary>把用户的优先级列表还回去。</summary>
    public void RestorePriority(string backup)
    {
        if (string.IsNullOrWhiteSpace(backup))
            return;

        this.ClearPriority();

        try
        {
            if (this.importPriority is { HasFunction: true } ipc)
                ipc.InvokeFunc(backup);
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 还原 Questionable 优先级失败");
        }
    }

    public void ClearPriority()
    {
        try
        {
            if (this.clearPriority is { HasFunction: true } ipc)
                ipc.InvokeFunc();
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "[TribalCall] 清空 Questionable 优先级失败");
        }
    }

    /// <summary>
    /// 只做这一个任务：清空优先级 → 只放它 → 用普通模式启动。
    /// 返回是否真的发出去了。
    /// </summary>
    public bool Pin(uint questId)
    {
        if (questId == 0)
            return false;

        var text = questId.ToString(CultureInfo.InvariantCulture);

        if (this.CanPin)
        {
            try
            {
                this.ClearPriority();

                var added = this.addPriority is { HasFunction: true } add && add.InvokeFunc(text);
                var started = this.startQuest is { HasFunction: true } start && start.InvokeFunc(text);

                if (started)
                {
                    this.log.Information($"[TribalCall] 锁定任务 {text}（优先级只留它）+ 启动（added={added}）");
                    return true;
                }

                this.log.Warning($"[TribalCall] 锁定任务 {text} 但启动没成功，退回单任务接口");
            }
            catch (Exception ex)
            {
                this.log.Warning(ex, "[TribalCall] 锁定任务失败，退回单任务接口");
            }
        }

        return this.StartSingle(questId);
    }

    /// <summary>只做这一个，做完停下（Questionable 自己接的任务才有效，留着兜底）。</summary>
    public bool StartSingle(uint questId)
    {
        if (questId == 0)
            return false;

        var text = questId.ToString(CultureInfo.InvariantCulture);

        try
        {
            if (this.startSingle is { HasFunction: true } ipc && ipc.InvokeFunc(text))
            {
                this.log.Information($"[TribalCall] Questionable.StartSingleQuest({text}) 已发出");
                return true;
            }
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "[TribalCall] Questionable.StartSingleQuest 调用失败");
        }

        // 老版本没这个 IPC：先点名再 start。命令行的参数解析走同一个 ElementId
        try
        {
            this.commands.ProcessCommand($"/qst next {text}");
            this.commands.ProcessCommand("/qst start");
            this.log.Information($"[TribalCall] 退回命令 /qst next {text} + /qst start");
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 叫不动 Questionable");
            return false;
        }
    }

    /// <summary>让它停下。做完这一批、或者要切职业去下一站之前都要停。</summary>
    public bool Stop()
    {
        try
        {
            if (this.stop is { HasFunction: true } ipc && ipc.InvokeFunc("TribalCall"))
            {
                this.log.Information("[TribalCall] Questionable.Stop 已发出");
                return true;
            }
        }
        catch (Exception ex)
        {
            this.log.Debug(ex, "[TribalCall] Questionable.Stop 调用失败");
        }

        try
        {
            this.commands.ProcessCommand("/qst stop");
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 停 Questionable 失败");
            return false;
        }
    }
}
