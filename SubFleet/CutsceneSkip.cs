using System;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace SubFleet;

/// <summary>
/// 收潜艇期间跳过潜艇的过场/演出——**只在收取任务运行期间存在**，任务一停或要切角色就整段卸掉。
///
/// 为什么不是「全局跳动画」：
///   游戏判断一段过场能不能跳，走的是 ContentDirector 那几个函数，返回值 1 表示「可跳过」。
///   全局跳过（Skippy / DailyRoutines 的 AutoCutsceneSkip）是把这些函数整段改掉，
///   代价是剧情过场也一起跳。这里改成：detour 里先看「任务在跑」+「人在工房」，
///   两个条件都成立才返回 1，否则原样调用原函数。剧情时段插件没在跑，hook 根本不存在。
///
/// 两条特征码都拿国服 ffxiv_dx11.exe（2026.11.03 构建）离线扫过，各命中 1 处：
///   CustomTalk      0x1A86A60
///   NormalCutscenes 0x17AFDB0
/// </summary>
public sealed unsafe class CutsceneSkip : IDisposable
{
    /// <summary>自定义对话过场：潜艇出航那段走这里。</summary>
    private const string CustomTalkSignature =
        "48 83 EC 58 48 8B D1 48 8D 4C 24 ?? E8 ?? ?? ?? ?? BA ?? ?? ?? ?? 48 8D 4C 24 ?? E8 ?? ?? ?? ?? " +
        "48 8B 4C 24 ?? 4C 8B C0 BA ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B 08 48 85 C9 74 06";

    /// <summary>普通过场：潜艇返航报告那一段走这里。</summary>
    private const string NormalCutscenesSignature =
        "40 53 55 57 41 56 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 8B 59 08";

    private readonly IGameInteropProvider interop;
    private readonly IFramework framework;
    private readonly IPluginLog log;

    private Hook<ContentDirectorDelegate>? customTalkHook;
    private Hook<NormalCutscenesDelegate>? normalCutscenesHook;
    private Hook<UIState.Delegates.IsCutsceneSeen>? cutsceneSeenHook;

    /// <summary>缓存的「人在工房」：detour 里不能再去调游戏函数，只在每帧刷新这个值。</summary>
    private volatile bool inWorkshop;

    private volatile bool installed;

    public CutsceneSkip(IGameInteropProvider interop, IFramework framework, IPluginLog log)
    {
        this.interop = interop;
        this.framework = framework;
        this.log = log;
    }

    private delegate long ContentDirectorDelegate(nint luaState);

    private delegate long NormalCutscenesDelegate(nint luaState1, nint luaState2);

    /// <summary>本次任务累计拦下多少次（写进日志，方便判断到底有没有过场）。</summary>
    public int Hits { get; private set; }

    public bool Installed => this.installed;

    /// <summary>装 hook。任务开始时调，重复调用无副作用。</summary>
    public void Install()
    {
        if (this.installed)
            return;

        this.installed = true;
        this.Hits = 0;
        this.inWorkshop = Workshop.InWorkshop;
        this.framework.Update += this.OnUpdate;

        if (this.customTalkHook == null)
            this.customTalkHook = this.TryHook<ContentDirectorDelegate>(
                CustomTalkSignature, this.CustomTalkDetour, nameof(this.customTalkHook));
        else
            this.customTalkHook.Enable();

        if (this.normalCutscenesHook == null)
            this.normalCutscenesHook = this.TryHook<NormalCutscenesDelegate>(
                NormalCutscenesSignature, this.NormalCutscenesDetour, nameof(this.normalCutscenesHook));
        else
            this.normalCutscenesHook.Enable();

        if (this.cutsceneSeenHook == null)
            this.cutsceneSeenHook = this.TryHookAddress<UIState.Delegates.IsCutsceneSeen>(
                (nint)UIState.MemberFunctionPointers.IsCutsceneSeen, this.CutsceneSeenDetour);
        else
            this.cutsceneSeenHook.Enable();

        var state = this.customTalkHook == null && this.normalCutscenesHook == null ? "全都没挂上" : "已挂上";
        this.log.Information($"[SubFleet] 潜艇跳过场{state}（工房内生效）");
    }

    /// <summary>卸 hook。任务停止 / 切角色之前调，重复调用无副作用。</summary>
    public void Uninstall()
    {
        if (!this.installed)
            return;

        // 先撤掉「生效」标记，再关 hook：万一 detour 正跑在另一条线程上，
        // 它也只会原样调用原函数，不会拿到一个已经释放的 trampoline。
        this.installed = false;
        this.framework.Update -= this.OnUpdate;

        this.customTalkHook?.Disable();
        this.normalCutscenesHook?.Disable();
        this.cutsceneSeenHook?.Disable();

        this.log.Information($"[SubFleet] 潜艇跳过场已卸下（本次拦下 {this.Hits} 次）");
        this.Hits = 0;
    }

    public void Dispose()
    {
        this.Uninstall();

        this.customTalkHook?.Dispose();
        this.customTalkHook = null;

        this.normalCutscenesHook?.Dispose();
        this.normalCutscenesHook = null;

        this.cutsceneSeenHook?.Dispose();
        this.cutsceneSeenHook = null;
    }

    // ───────────────────────── hook 装载 ─────────────────────────

    private Hook<T>? TryHook<T>(string signature, T detour, string name)
        where T : Delegate
    {
        try
        {
            var hook = this.interop.HookFromSignature<T>(signature, detour);
            hook.Enable();
            return hook;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, $"[SubFleet] {name} 特征码没找到，这一路跳过不生效");
            return null;
        }
    }

    private Hook<T>? TryHookAddress<T>(nint address, T detour)
        where T : Delegate
    {
        if (address == nint.Zero)
        {
            this.log.Warning("[SubFleet] IsCutsceneSeen 指针为空，这一路跳过不生效");
            return null;
        }

        try
        {
            var hook = this.interop.HookFromAddress<T>(address, detour);
            hook.Enable();
            return hook;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[SubFleet] IsCutsceneSeen 挂钩失败");
            return null;
        }
    }

    private void OnUpdate(IFramework _)
    {
        try
        {
            this.inWorkshop = Workshop.InWorkshop;
        }
        catch
        {
            this.inWorkshop = false;
        }
    }

    // ───────────────────────── detour ─────────────────────────

    /// <summary>这一拍要不要强制「可跳过」。</summary>
    private bool ShouldSkip()
    {
        try
        {
            return this.installed && this.inWorkshop;
        }
        catch
        {
            return false;
        }
    }

    private long CustomTalkDetour(nint luaState)
    {
        var hook = this.customTalkHook;
        try
        {
            if (this.ShouldSkip())
            {
                this.Hits++;
                return 1L;
            }
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[SubFleet] CustomTalk detour 出错，交给原函数");
        }

        return hook != null ? hook.Original(luaState) : 0L;
    }

    private long NormalCutscenesDetour(nint luaState1, nint luaState2)
    {
        var hook = this.normalCutscenesHook;
        try
        {
            if (this.ShouldSkip())
            {
                this.Hits++;
                return 1L;
            }
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[SubFleet] NormalCutscenes detour 出错，交给原函数");
        }

        return hook != null ? hook.Original(luaState1, luaState2) : 0L;
    }

    /// <summary>
    /// 让游戏认为这段过场「已经看过」。游戏只在看过的过场才允许跳过，
    /// 光让 ContentDirector 返回 1 在部分场景下不够。
    /// </summary>
    private bool CutsceneSeenDetour(UIState* state, uint cutsceneId)
    {
        var hook = this.cutsceneSeenHook;
        try
        {
            if (this.ShouldSkip())
                return true;
        }
        catch (Exception ex)
        {
            this.log.Error(ex, "[SubFleet] IsCutsceneSeen detour 出错，交给原函数");
        }

        return hook != null ? hook.Original(state, cutsceneId) : false;
    }
}
