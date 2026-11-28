using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace TribalCall;

/// <summary>
/// 窗口读写。只保留状态机用得上的三个动作：看它开没开、节点齐没齐、按下标点。
///
/// 「节点齐没齐」这条不能省：窗口刚弹出来那一帧 IsReady 已经是 true，
/// 但 ULD 节点还在加载，这时候发的回调会被游戏**静默丢掉**——
/// 表现就是「明明点了菜单第一项，任务列表却没往下走」。
/// </summary>
public static unsafe class Addons
{
    /// <summary>当天可接任务的列表（点了之后弹任务详情）。</summary>
    public const string SelectIconString = "SelectIconString";

    /// <summary>任务详情页，带「接受」按钮。</summary>
    public const string JournalAccept = "JournalAccept";

    private static IGameGui? gui;
    private static IPluginLog? log;

    private static readonly Dictionary<string, DateTime> blockedSince = new();

    public static void Initialize(IGameGui gameGui, IPluginLog pluginLog)
    {
        gui = gameGui;
        log = pluginLog;
    }

    private static AtkUnitBase* Raw(string name)
    {
        if (gui == null)
            return null;

        var addon = gui.GetAddonByName<AtkUnitBase>(name);
        return addon == null ? null : addon;
    }

    public static bool Shown(string name)
    {
        var addon = Raw(name);
        return addon != null && addon->IsVisible;
    }

    public static bool NodesReady(string name)
    {
        var addon = Raw(name);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;

        var state = (byte)addon->UldManager.LoadedState;
        return state is 3 or 4;
    }

    /// <summary>
    /// 按下标触发回调。节点没加载完就先等着，等超过 2 秒还没齐就照发，
    /// 免得个别窗口状态卡在 2 让整个流程永远不动。
    /// </summary>
    public static bool Fire(string name, int index)
    {
        var addon = Raw(name);
        if (addon == null || !addon->IsVisible)
        {
            blockedSince.Remove(name);
            return false;
        }

        if (!NodesReady(name))
        {
            if (!blockedSince.TryGetValue(name, out var since))
            {
                blockedSince[name] = DateTime.UtcNow;
                return false;
            }

            if ((DateTime.UtcNow - since).TotalSeconds < 2.0 || !addon->IsReady)
                return false;

            blockedSince.Remove(name);
            log?.Warning($"[TribalCall] {name} 的节点 2 秒都没 Loaded，按「可见 + IsReady」照发");
            return addon->FireCallbackInt(index);
        }

        blockedSince.Remove(name);
        return addon->FireCallbackInt(index);
    }
}
