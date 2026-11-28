using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TribalCall;

/// <summary>
/// 移动：跨图交给 Lifestream，同图交给 vnavmesh。
///
/// 同图走路分三档，代价从低到高：
/// <list type="number">
/// <item><see cref="TryFollowCached"/> —— 这条路由上次算过，折线从盘上读出来直接走，零 A*。</item>
/// <item><see cref="RequestPath"/> —— 没算过，异步寻路一次，结果存进 <see cref="PathCache"/>。</item>
/// <item><see cref="MoveTo"/> —— 以上都不行时退回 <c>SimpleMove.PathfindAndMoveTo</c>（它内部每次重算）。</item>
/// </list>
///
/// 两个都是可选依赖——没装就退化成「只提示，不动手」，不报错也不妨碍别的功能。
///
/// 泛型签名照抄 vnavmesh 1.2.3.15 的注册表：<c>Path.MoveTo</c> 只有一个重载
/// <c>(List&lt;Vector3&gt;, bool)</c>，返回 void。上一版这里按单点
/// <c>(Vector3, bool) -&gt; bool</c> 去订，订阅一直是空的，所以每次都落到
/// <c>PathfindAndMoveTo</c> 上——那才是「每次都要重新生成一遍导航」的原因。
/// </summary>
public sealed unsafe class Travel
{
    /// <summary>缓存折线离当前位置多远算「接不上」。传送落点会有一两米浮动，20 米足够宽松。</summary>
    private const float MaxJoinGap = 20f;

    private static readonly TimeSpan PathfindTimeout = TimeSpan.FromSeconds(5);

    private readonly IPluginLog log;
    private readonly ICondition condition;
    private readonly PathCache cache;

    private readonly ICallGateSubscriber<uint, byte, bool>? teleport;
    private readonly ICallGateSubscriber<string, object>? executeCommand;
    private readonly ICallGateSubscriber<bool>? lifesteamBusy;

    private readonly ICallGateSubscriber<Vector3, bool, bool>? moveToModern;
    private readonly ICallGateSubscriber<List<Vector3>, bool, object>? moveAlong;
    private readonly ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>? pathfind;
    private readonly ICallGateSubscriber<bool>? pathRunning;
    private readonly ICallGateSubscriber<object>? pathStop;
    private readonly ICallGateSubscriber<bool>? navReady;

    private Task<List<Vector3>>? pending;
    private CancellationTokenSource? pendingCts;
    private DateTime pendingSince = DateTime.MinValue;
    private Vector3 pendingTarget;
    private bool pendingFly;

    /// <summary>当前正在跟随的折线。</summary>
    private List<Vector3>? issued;

    public Travel(IDalamudPluginInterface pluginInterface, ICondition condition, IPluginLog log, PathCache cache)
    {
        this.log = log;
        this.condition = condition;
        this.cache = cache;

        // Lifestream 2.6 的注册表里：Teleport(uint 以太之光行号, byte 子索引) -> bool
        // 比走 /li tp 命令更稳：不用管语言、不用管名字有没有重名。
        this.teleport = pluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        this.executeCommand = pluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand");
        this.lifesteamBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");

        this.moveToModern = pluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
        this.moveAlong = pluginInterface.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");
        this.pathfind = pluginInterface
            .GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>("vnavmesh.Nav.PathfindCancelable");
        this.pathRunning = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        this.pathStop = pluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
        this.navReady = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
    }

    /// <summary>Lifestream 在不在（跨图必需）。</summary>
    public bool HasLifestream
        => this.teleport is { HasFunction: true } || this.executeCommand is { HasFunction: true };

    /// <summary>vnavmesh 在不在（同图走路必需）。</summary>
    public bool HasNavmesh
        => this.moveAlong is { HasFunction: true } || this.moveToModern is { HasFunction: true };

    /// <summary>有 A* 正在算。</summary>
    public bool Busy => this.pending != null;

    /// <summary>本次运行命中了几次缓存 / 实算了几次 A*，界面上看得见。</summary>
    public int CacheHits { get; private set; }

    public int Pathfinds { get; private set; }

    public int CacheCount => this.cache.Count;

    public void ResetCounters()
    {
        this.CacheHits = 0;
        this.Pathfinds = 0;
    }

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
    /// 用上次算好的折线走。命中返回 true，一次 A* 都不做。
    ///
    /// 折线是上次从别的位置（通常是同一个水晶的落点）算出来的，所以先找离当前
    /// 位置最近的顶点，从那里接着走；接不上（被传送到另一头、落点差太远）返回 false。
    /// </summary>
    public bool TryFollowCached(uint territory, Vector3 from, Vector3 destination, bool fly)
    {
        var path = this.cache.Get(territory, destination, fly);
        if (path == null)
            return false;

        var tail = this.Crop(path, from, MaxJoinGap);
        if (tail == null)
        {
            this.cache.Forget(territory, destination, fly);
            return false;
        }

        if (!this.Follow(tail))
            return false;

        this.CacheHits++;
        return true;
    }

    /// <summary>把一条折线整条交给 vnavmesh 跟完，中途不重算。</summary>
    public bool Follow(List<Vector3> path)
    {
        if (path.Count == 0 || this.moveAlong is not { HasFunction: true } along)
            return false;

        this.pending = null;

        try
        {
            along.InvokeAction(path, false);
            this.issued = path;
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 折线下发失败");
            return false;
        }
    }

    /// <summary>
    /// 发起一次异步 A*。返回 true 表示这次真发出去了，结果下一帧用 <see cref="PollPath"/> 取。
    /// 算出来的折线会存进缓存，下次走同一条路就零开销了。
    /// </summary>
    public bool RequestPath(Vector3 from, Vector3 to, bool fly)
    {
        if (this.pending != null || this.pathfind is not { HasFunction: true } finder)
            return false;

        this.pendingCts = new CancellationTokenSource();
        this.pendingSince = DateTime.UtcNow;
        this.pendingTarget = to;
        this.pendingFly = fly;
        this.issued = null;

        try
        {
            this.pending = finder.InvokeFunc(from, to, false, this.pendingCts.Token);
            this.Pathfinds++;
            return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 发起寻路失败");
            this.pending = null;
            this.pendingCts?.Dispose();
            this.pendingCts = null;
            return false;
        }
    }

    /// <summary>
    /// 每帧调一次。算完了就下发折线并存进缓存，返回 true；还在算返回 false。
    /// </summary>
    public bool PollPath(uint territory)
    {
        var task = this.pending;
        if (task == null)
            return false;

        if (!task.IsCompleted)
        {
            if ((DateTime.UtcNow - this.pendingSince) > PathfindTimeout)
                this.CancelPath();

            return false;
        }

        this.pending = null;
        this.pendingCts?.Dispose();
        this.pendingCts = null;

        if (task.IsCanceled)
            return false;

        List<Vector3> result;
        try
        {
            result = task.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] 寻路异常");
            return false;
        }

        if (result.Count == 0)
        {
            this.log.Information($"[TribalCall] 到 {this.pendingTarget} 没有可达路径");
            this.cache.Forget(territory, this.pendingTarget, this.pendingFly);
            return false;
        }

        this.cache.Put(territory, this.pendingTarget, this.pendingFly, result);
        this.cache.Flush();
        this.Follow(result);
        return true;
    }

    public void CancelPath()
    {
        try
        {
            this.pendingCts?.Cancel();
        }
        catch
        {
            // 已经取消了
        }

        this.pendingCts?.Dispose();
        this.pendingCts = null;
        this.pending = null;
    }

    /// <summary>
    /// 兜底：直接问 <c>SimpleMove.PathfindAndMoveTo</c>。它内部每次都重算 A*，
    /// 所以只在前两档都不成立（老版 vnavmesh、缓存接不上且异步接口缺失）时才走这里。
    /// </summary>
    public bool MoveTo(Vector3 destination, bool fly)
    {
        try
        {
            if (this.moveToModern is { HasFunction: true } modern && modern.InvokeFunc(destination, fly))
                return true;
        }
        catch (Exception ex)
        {
            this.log.Warning(ex, "[TribalCall] vnavmesh 寻路失败");
        }

        return false;
    }

    public void FlushCache() => this.cache.Flush(true);

    public void ClearCache() => this.cache.ClearAll();

    /// <summary>这条缓存对这个落点不准了（地图改过、上次录在别的高度），删掉重算。</summary>
    public void ForgetCached(uint territory, Vector3 destination, bool fly)
        => this.cache.Forget(territory, destination, fly);

    // ── 内部 ───────────────────────────────────────────────

    /// <summary>裁掉已经走过的部分。离折线太远返回 null。</summary>
    private List<Vector3>? Crop(List<Vector3> path, Vector3 from, float maxGap)
    {
        var bestIndex = 0;
        var bestDistance = float.MaxValue;

        for (var i = 0; i < path.Count; i++)
        {
            var d = Vector3.Distance(from, path[i]);
            if (d < bestDistance)
            {
                bestDistance = d;
                bestIndex = i;
            }
        }

        var segmentDistance = float.MaxValue;
        for (var i = 1; i < path.Count; i++)
        {
            var d = DistanceToSegment(from, path[i - 1], path[i]);
            if (d < segmentDistance)
                segmentDistance = d;
        }

        if (MathF.Min(bestDistance, segmentDistance) > maxGap)
            return null;

        var tail = path.GetRange(bestIndex, path.Count - bestIndex);
        if (tail.Count == 0)
            return null;

        if (Vector3.Distance(from, tail[0]) > 1f)
            tail.Insert(0, from);

        return tail.Count >= 2 ? tail : null;
    }

    private static float DistanceToSegment(Vector3 point, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        var lengthSq = ab.LengthSquared();

        if (lengthSq < 1e-6f)
            return Vector3.Distance(point, a);

        var t = Math.Clamp(Vector3.Dot(point - a, ab) / lengthSq, 0f, 1f);
        return Vector3.Distance(point, a + (ab * t));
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
        this.CancelPath();
        this.issued = null;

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
