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
/// 只用 <c>Questionable.StartSingleQuest</c>：它做完这一个就停，
/// 不会自己顺着往下接以前接过的别的任务——那正是「做完蛮族还在乱做」的根源。
///
/// 参数是 <c>string</c> 不是 <c>uint</c>。Questionable 这边的签名是
/// <c>Func&lt;string, bool&gt;</c>，字符串走 <c>ElementId.FromString</c>，
/// 纯数字就是普通任务 ID（<c>QuestId.ToString()</c> 出来的就是十进制数字）。
/// 以前按 &lt;uint&gt; 订阅，签名对不上，IPC 一直是空的，
/// 每次都静默退到了不带参数的 <c>/qst start</c>——那个会让它自己挑任务做。
/// </summary>
public sealed class QuestLauncher
{
    private readonly ICallGateSubscriber<string, bool>? startSingle;
    private readonly ICallGateSubscriber<string, bool>? stop;
    private readonly ICallGateSubscriber<bool>? isRunning;
    private readonly ICallGateSubscriber<string>? currentQuestId;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;

    public QuestLauncher(IDalamudPluginInterface pluginInterface, ICommandManager commands, IPluginLog log)
    {
        this.commands = commands;
        this.log = log;

        this.startSingle = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.StartSingleQuest");
        this.stop = pluginInterface.GetIpcSubscriber<string, bool>("Questionable.Stop");
        this.isRunning = pluginInterface.GetIpcSubscriber<bool>("Questionable.IsRunning");
        this.currentQuestId = pluginInterface.GetIpcSubscriber<string>("Questionable.GetCurrentQuestId");
    }

    /// <summary>
    /// Questionable 在不在。优先看「只做一个」的接口，
    /// 老版本没有它也可以靠 /qst next + /qst start 走命令行，所以 IsRunning 能通也算在。
    /// </summary>
    public bool Available
        => this.startSingle is { HasFunction: true } || this.isRunning is { HasFunction: true };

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

    /// <summary>只做这一个，做完停下。返回是否真的交过去了。</summary>
    public bool Start(uint questId)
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
