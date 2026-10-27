using System;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace SubFleet;

public enum SweepPhase
{
    Off,
    Idle,
    Running,
    Switching,
    Done,
    Unavailable,
}

/// <summary>
/// 多角色轮换：按名册顺序，一个角色收完切下一个。
///
/// 切号本身交给 Lifestream 的 IPC（它能处理排队、过场、读图），
/// 这边只负责「什么时候该切、切到没到、到了什么时候开工」。
/// 每一步都记时间，超时就给那个角色上冷却跳过，避免整夜卡在登录界面。
/// </summary>
public sealed class Sweep
{
    private const int SwitchTimeoutSeconds = 150;
    private const int FailCooldownMinutes = 30;
    private const int SettleAfterSwitchSeconds = 8;
    private const int SettleAfterStationSeconds = 4;

    /// <summary>
    /// 连续这么多秒一个游戏窗口都没有，才算「关干净了」，才允许发 ChangeCharacter。
    /// 面板菜单和潜艇列表共用同一个 SelectString 窗口，点「取消」关列表后游戏会在
    /// 同一窗口里退回上一级菜单，中间有几帧两层都不存在——按单帧判断就会撞上这个空档。
    /// </summary>
    private const float WindowSettleSeconds = 2f;

    /// <summary>发出 ChangeCharacter 后这么久还没有任何动静，就重发一次。</summary>
    private const int RetrySwitchAfterSeconds = 10;

    /// <summary>ChangeCharacter 最多发几次（含第一次）。</summary>
    private const int MaxSwitchAttempts = 3;

    private readonly Config config;
    private readonly Roster roster;
    private readonly Collector collector;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly Action save;

    private readonly ICallGateSubscriber<string, string, object>? changeCharacter;
    private readonly ICallGateSubscriber<object>? logout;
    private readonly ICallGateSubscriber<object>? isBusy;

    private DateTime nextActionAt = DateTime.MinValue;
    private DateTime settleUntil = DateTime.MinValue;
    private string pendingKey = string.Empty;
    private ulong pendingCid;
    private DateTime pendingSince = DateTime.MinValue;
    private bool notifiedDone;
    private int doneCount;

    public Sweep(
        Config config,
        Roster roster,
        Collector collector,
        IDalamudPluginInterface pluginInterface,
        IClientState clientState,
        ICondition condition,
        IChatGui chat,
        IPluginLog log,
        Action save)
    {
        this.config = config;
        this.roster = roster;
        this.collector = collector;
        this.clientState = clientState;
        this.condition = condition;
        this.chat = chat;
        this.log = log;
        this.save = save;

        try
        {
            this.changeCharacter = pluginInterface.GetIpcSubscriber<string, string, object>("Lifestream.ChangeCharacter");
            this.logout = pluginInterface.GetIpcSubscriber<object>("Lifestream.Logout");
            this.isBusy = pluginInterface.GetIpcSubscriber<object>("Lifestream.IsBusy");
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[SubFleet] 订阅 Lifestream IPC 失败");
        }
    }

    public SweepPhase Phase { get; private set; } = SweepPhase.Off;

    /// <summary>切角色前关窗口的重试计数。</summary>
    private int windowTries;

    /// <summary>窗口从什么时候开始一直是空的（MinValue = 上一帧还有窗口）。</summary>
    private DateTime cleanSince = DateTime.MinValue;

    /// <summary>本次切换第一次发 ChangeCharacter 的时刻，用来算总超时。</summary>
    private DateTime switchFirstAt = DateTime.MinValue;

    /// <summary>本次切换发了几次 ChangeCharacter。</summary>
    private int switchAttempts;

    /// <summary>本次切换是否已经让 Collector.Stop 过（避免每 0.5 秒重复点「取消」）。</summary>
    private bool stoppedForSwitch;

    public bool CanSwitch => this.changeCharacter is { HasFunction: true };

    public string Progress => this.config.Roster.Count == 0
        ? string.Empty
        : $"{Math.Min(this.config.SweepCursor + 1, this.config.Roster.Count)}/{this.config.Roster.Count}";

    public string StatusText => this.Phase switch
    {
        SweepPhase.Off => "轮换未开启",
        SweepPhase.Idle => "等下一站",
        SweepPhase.Running => $"收取中 {this.Progress}",
        SweepPhase.Switching => string.IsNullOrEmpty(this.pendingKey) ? "切角色中" : $"切换到 {this.pendingKey}",
        SweepPhase.Done => $"全部完成（{this.doneCount} 个角色）",
        SweepPhase.Unavailable => "未安装 Lifestream",
        _ => "—",
    };

    public bool Start()
    {
        if (!this.CanSwitch)
        {
            this.chat.Print("[SubFleet] 没找到 Lifestream 的 IPC，切不了角色。先装 Lifestream 并启用。");
            this.Phase = SweepPhase.Unavailable;
            return false;
        }

        if (!this.config.Roster.Any(x => x.Enabled))
        {
            this.chat.Print("[SubFleet] 名册里没有可轮换的角色。先用每个角色登录一次。");
            return false;
        }

        this.config.SweepActive = true;
        this.config.SweepCursor = 0;
        this.pendingKey = string.Empty;
        this.notifiedDone = false;
        this.ResetSwitchState();
        this.doneCount = 0;
        this.nextActionAt = DateTime.UtcNow;
        this.settleUntil = DateTime.MinValue;
        this.Phase = SweepPhase.Idle;
        this.save();

        var first = this.config.Roster.FirstOrDefault(x => x.Enabled);
        this.chat.Print($"[SubFleet] 开始轮换：{this.config.EnabledCount} 个角色，从 {first?.Key ?? "?"} 开始。");
        return true;
    }

    public void Stop()
    {
        this.config.SweepActive = false;
        this.pendingKey = string.Empty;
        this.config.SweepCursor = 0;
        this.Phase = SweepPhase.Off;
        this.collector.Stop();
        this.save();
    }

    /// <summary>当前角色这一站结束了（由 Plugin 在 Collector 从运行变空闲时调用）。</summary>
    public void OnStationFinished(bool success)
    {
        if (!this.config.SweepActive)
            return;

        var current = this.roster.Current;
        if (!success && current != null)
        {
            current.CooldownUntil = CharacterEntry.ToUnix(DateTime.UtcNow.AddMinutes(FailCooldownMinutes));
            this.chat.Print($"[SubFleet] {current.Key} 这一站失败，{FailCooldownMinutes} 分钟内不再尝试。");
        }
        else if (success)
        {
            this.doneCount++;
        }

        this.config.SweepCursor++;
        this.nextActionAt = DateTime.UtcNow.AddSeconds(SettleAfterStationSeconds);
        this.save();
    }

    public void Tick()
    {
        if (!this.config.SweepActive)
        {
            if (this.Phase is SweepPhase.Idle or SweepPhase.Running or SweepPhase.Switching)
                this.Phase = SweepPhase.Off;

            return;
        }

        if (!this.CanSwitch)
        {
            this.Phase = SweepPhase.Unavailable;
            this.config.SweepActive = false;
            this.save();
            this.chat.Print("[SubFleet] 没找到 Lifestream 的 IPC，轮换已停止。");
            return;
        }

        if (this.collector.Running)
        {
            this.Phase = SweepPhase.Running;
            return;
        }

        var now = DateTime.UtcNow;

        if (!string.IsNullOrEmpty(this.pendingKey))
        {
            this.VerifyPending(now);
            return;
        }

        if (now < this.nextActionAt)
            return;

        if (!this.roster.LoggedIn)
        {
            this.Phase = SweepPhase.Switching;
            return;
        }

        if (this.condition[ConditionFlag.BetweenAreas]
            || this.condition[ConditionFlag.OccupiedInCutSceneEvent])
            return;

        if (now < this.settleUntil)
            return;

        if (!this.TryResolveTarget(now, out var target))
        {
            this.Finish();
            return;
        }

        if (this.roster.Current?.ContentId == target.ContentId)
        {
            this.StartStation(target);
            return;
        }

        this.BeginSwitch(target, now);
    }

    private bool TryResolveTarget(DateTime now, out CharacterEntry target)
    {
        target = null!;

        while (this.config.SweepCursor >= 0 && this.config.SweepCursor < this.config.Roster.Count)
        {
            var candidate = this.config.Roster[this.config.SweepCursor];

            string? reason = null;
            if (!candidate.Enabled)
                reason = "已停用";
            else if (candidate.OnCooldown(now))
                reason = $"冷却到 {CharacterEntry.FromUnix(candidate.CooldownUntil).ToLocalTime():HH:mm}";
            else if (this.config.SweepSkipIdle && !candidate.HasDueWork(now, this.config.SweepAdvanceSeconds))
                reason = "没有到港的艇";

            if (reason != null)
            {
                this.chat.Print($"[SubFleet] 跳过 {candidate.Key}（{reason}）");
                this.log.Information($"[SubFleet] 跳过 {candidate.Key}：{reason}");
                this.config.SweepCursor++;
                continue;
            }

            target = candidate;
            return true;
        }

        return false;
    }

    private void StartStation(CharacterEntry target)
    {
        this.Phase = SweepPhase.Running;
        this.nextActionAt = DateTime.UtcNow.AddSeconds(5);
        this.chat.Print($"[SubFleet] {target.Key}（{this.Progress}）开始处理");

        if (this.collector.Start())
            return;

        this.chat.Print("[SubFleet] 启动失败，本轮中止。");
        this.config.SweepActive = false;
        this.Phase = SweepPhase.Off;
        this.save();
    }

    /// <summary>
    /// 关掉所有会挡住切角色的游戏窗口。返回 true 表示「这一拍还在关，下一拍再来」。
    ///
    /// 这里必须要求「连续 WindowSettleSeconds 秒都没有任何窗口」才放行，不能按单帧判断：
    /// 面板菜单和潜艇列表共用同一个 SelectString，点「取消」关掉列表后游戏会在同一窗口
    /// 里退回上一级菜单，中间有短暂几帧两层都不存在。撞上那个空档发 ChangeCharacter，
    /// Lifestream 会因为界面没关干净而内部任务超时（60 秒后 TaskTimeoutException），
    /// 然后白等两分半。
    /// </summary>
    private bool CloseGameWindows()
    {
        if (this.CloseWindowsOnce())
        {
            this.cleanSince = DateTime.MinValue;
            return true;
        }

        var now = DateTime.UtcNow;

        // 第一次发现没窗口：先记时间，下一拍再确认，绝不立刻切
        if (this.cleanSince == DateTime.MinValue)
        {
            this.cleanSince = now;
            return true;
        }

        if ((now - this.cleanSince).TotalSeconds < WindowSettleSeconds)
            return true;

        this.cleanSince = DateTime.MinValue;
        return false;
    }

    /// <summary>
    /// 关一轮窗口，返回「这一轮有没有关到东西」。
    /// 列表框点「取消」；远航报告直接确认并隐藏；出航确认页直接 Close。
    /// 连关 15 拍还关不掉就强制隐藏，宁可界面脏一点也不能卡住整个轮换。
    /// </summary>
    private bool CloseWindowsOnce()
    {
        var any = false;

        if (Addons.Shown(Addons.Detail))
        {
            Addons.Close(Addons.Detail);
            any = true;
        }

        if (Addons.Shown(Addons.Result))
        {
            Addons.Fire(Addons.Result, 1);
            Addons.Hide(Addons.Result);
            any = true;
        }

        if (Addons.Shown(Addons.SelectString))
        {
            if (!Addons.CancelMenu())
                Addons.Close(Addons.SelectString);

            any = true;
        }

        if (!any)
        {
            this.windowTries = 0;
            return false;
        }

        this.windowTries++;
        if (this.windowTries <= 15)
            return true;

        this.log.Warning("[SubFleet] 游戏窗口关不掉，强制隐藏后再切角色");
        Addons.Hide(Addons.SelectString);
        Addons.Hide(Addons.Result);
        Addons.Close(Addons.Detail);
        this.windowTries = 0;
        return true;
    }

    private void BeginSwitch(CharacterEntry target, DateTime now)
    {
        if (this.LifestreamBusy())
        {
            this.Phase = SweepPhase.Switching;
            this.nextActionAt = now.AddSeconds(5);
            return;
        }

        // Stop 会顺手关列表，只做一次；关窗由下面每 0.5 秒一拍接管
        if (!this.stoppedForSwitch)
        {
            this.stoppedForSwitch = true;
            this.collector.Stop();
        }

        // 切角色前必须把游戏窗口关干净：列表框、远航报告、出航确认页还挂着的时候，
        // Lifestream 的 ChangeCharacter 会切不动（表现就是「收完停在潜艇列表，人切不过去」）。
        if (this.CloseGameWindows())
        {
            this.Phase = SweepPhase.Switching;
            this.nextActionAt = now.AddSeconds(0.5);
            return;
        }

        this.SendChangeCharacter(target, now, first: true);
    }

    /// <summary>
    /// 真正发 ChangeCharacter。first = false 是重发；重发失败不再给角色上冷却，交给总超时判。
    /// </summary>
    private bool SendChangeCharacter(CharacterEntry target, DateTime now, bool first)
    {
        try
        {
            var raw = this.changeCharacter!.InvokeFunc(target.Name, target.World);
            this.log.Information($"[SubFleet] ChangeCharacter({target.Key}) → {raw}（第 {this.switchAttempts + 1} 次）");
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[SubFleet] 调用 Lifestream.ChangeCharacter 失败");

            if (!first)
                return false;

            target.CooldownUntil = CharacterEntry.ToUnix(now.AddMinutes(FailCooldownMinutes));
            this.chat.Print($"[SubFleet] 切换 {target.Key} 调用失败，跳过。");
            this.config.SweepCursor++;
            this.pendingKey = string.Empty;
            this.ResetSwitchState();
            this.nextActionAt = now.AddSeconds(5);
            this.save();
            return false;
        }

        this.switchAttempts++;
        this.pendingKey = target.Key;
        this.pendingCid = target.ContentId;
        this.pendingSince = now;

        if (this.switchFirstAt == DateTime.MinValue)
            this.switchFirstAt = now;

        this.Phase = SweepPhase.Switching;
        if (first)
            this.chat.Print($"[SubFleet] 切换到 {target.Key}…");
        else
            this.chat.Print($"[SubFleet] 切角色没动静，第 {this.switchAttempts} 次重发…");

        this.nextActionAt = now.AddSeconds(20);
        return true;
    }

    /// <summary>清掉一次切换用的所有计时与计数。</summary>
    private void ResetSwitchState()
    {
        this.switchAttempts = 0;
        this.switchFirstAt = DateTime.MinValue;
        this.cleanSince = DateTime.MinValue;
        this.windowTries = 0;
        this.stoppedForSwitch = false;
    }

    private void VerifyPending(DateTime now)
    {
        var current = this.roster.Current;

        if (current != null && current.ContentId == this.pendingCid)
        {
            this.chat.Print($"[SubFleet] 已到 {current.Key}，等加载完成");
            this.pendingKey = string.Empty;
            this.ResetSwitchState();
            this.Phase = SweepPhase.Idle;
            this.settleUntil = now.AddSeconds(SettleAfterSwitchSeconds);
            this.nextActionAt = now.AddSeconds(SettleAfterSwitchSeconds);
            return;
        }

        // 发出去没人接：既没进选人界面，Lifestream 也不忙（不忙说明它根本没在干活，
        // 多半是收到指令时界面还开着，任务被吞了）。关一遍窗口，重发。
        if (this.switchAttempts < MaxSwitchAttempts
            && (now - this.pendingSince).TotalSeconds >= RetrySwitchAfterSeconds
            && !this.LifestreamBusy())
        {
            var retryTarget = this.config.FindByName(this.pendingKey);
            if (retryTarget != null)
            {
                this.log.Warning($"[SubFleet] 发了 {RetrySwitchAfterSeconds} 秒没动静，关窗后重发 ChangeCharacter");
                this.CloseWindowsOnce();
                if (this.SendChangeCharacter(retryTarget, now, first: false))
                    return;
            }
        }

        // 总超时从「第一次发指令」算起，不受重发重置影响
        var elapsed = this.switchFirstAt == DateTime.MinValue
            ? (now - this.pendingSince).TotalSeconds
            : (now - this.switchFirstAt).TotalSeconds;

        if (elapsed < SwitchTimeoutSeconds)
            return;

        // Lifestream 还在忙（排队/读图）就继续等，别在人家切到一半时判失败
        if (this.LifestreamBusy() && elapsed < SwitchTimeoutSeconds * 2)
        {
            this.nextActionAt = now.AddSeconds(5);
            return;
        }

        var target = this.config.FindByName(this.pendingKey);
        if (target != null)
            target.CooldownUntil = CharacterEntry.ToUnix(now.AddMinutes(FailCooldownMinutes));

        this.chat.Print($"[SubFleet] 切换 {this.pendingKey} 超时（发了 {this.switchAttempts} 次），跳过。");
        this.pendingKey = string.Empty;
        this.ResetSwitchState();
        this.config.SweepCursor++;
        this.Phase = SweepPhase.Idle;
        this.nextActionAt = now.AddSeconds(5);
        this.save();
    }

    private void Finish()
    {
        this.Phase = SweepPhase.Done;
        this.config.SweepActive = false;
        this.config.SweepCursor = 0;
        this.pendingKey = string.Empty;
        this.ResetSwitchState();
        this.save();

        if (this.notifiedDone)
            return;

        this.notifiedDone = true;
        this.chat.Print($"[SubFleet] 本轮结束：完成 {this.doneCount} 个角色。");

        if (!this.config.SweepLogoutWhenDone || !this.roster.LoggedIn)
            return;

        try
        {
            this.logout?.InvokeFunc();
            this.chat.Print("[SubFleet] 已请求登出。");
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[SubFleet] 调用 Lifestream.Logout 失败");
        }
    }

    private bool LifestreamBusy()
    {
        try
        {
            return this.isBusy is { HasFunction: true } subscriber && Convert.ToBoolean(subscriber.InvokeFunc());
        }
        catch
        {
            return false;
        }
    }

    public void ResetCooldowns()
    {
        foreach (var entry in this.config.Roster)
            entry.CooldownUntil = 0;

        this.notifiedDone = false;
        this.save();
    }

    public bool Waiting => !string.IsNullOrEmpty(this.pendingKey);

    public bool AtTitleScreen => !this.clientState.IsLoggedIn;
}
