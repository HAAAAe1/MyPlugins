using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Configuration;

namespace TribalCall;

[Serializable]
public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>勾选的部族全名。按勾选顺序执行。</summary>
    public List<string> Selected { get; set; } = new();

    /// <summary>
    /// 到点之后自己发起交互。
    /// 关掉就只把人送过去，接任务全靠手动——查问题的时候用得上。
    /// </summary>
    public bool AutoInteract { get; set; } = true;

    /// <summary>同图走路时允许飞行（能飞的地图会快很多）。</summary>
    public bool AllowFly { get; set; } = true;

    /// <summary>
    /// 出门前按部族类型切职业。蛮族分战斗、生产、采集三类，
    /// 走错门连任务都接不到——穿生产职业去战斗部族，NPC 直接不给接。
    /// </summary>
    public bool AutoSwitchGearset { get; set; } = true;

    // 默认全 0（不切），由玩家自己填自己那三套的编号。
    // 游戏「友好部族」窗口里同一行并不都是同一类：3.x、4.x 各有两个战斗部族，
    // 第二个（骨颌、阿难陀）被挤到第二行，所以不能拿行号当类型用。

    /// <summary>战斗套装号（1 起，对应游戏「角色 → 套装列表」从上往下第几个）。0 = 不切。</summary>
    public int CombatGearset { get; set; }

    /// <summary>采集套装号。0 = 不切。</summary>
    public int GatherGearset { get; set; }

    /// <summary>生产套装号。0 = 不切。</summary>
    public int CraftGearset { get; set; }

    /// <summary>这个部族该穿第几套。0 = 不切。</summary>
    public int GearsetFor(Tribe tribe) => tribe.Kind switch
    {
        TribeKind.Combat => this.CombatGearset,
        TribeKind.Crafting => this.CraftGearset,
        TribeKind.Gathering => this.GatherGearset,

        // 鲶鱼精族两种都能接：优先生产，生产没配就退采集
        TribeKind.Either => this.CraftGearset > 0 ? this.CraftGearset : this.GatherGearset,
        _ => 0,
    };

    /// <summary>接完之后直接叫 Questionable 开始做，不用再手动点它的播放键。</summary>
    public bool AutoStartQuestionable { get; set; } = true;

    /// <summary>
    /// 每个部族接完任务后，先等 Questionable 把这一批做完、交掉，再切职业去下一站。
    ///
    /// 这是默认行为：接任务和交任务都要求对应职业，刚接完就换套装，
    /// 切职业这件事就白做了；而且一趟只接任务不做，任务栏里会越堆越多。
    /// 关掉就恢复成「一路接完再统一交给 Questionable」。
    /// </summary>
    public bool QuestBeforeNext { get; set; } = true;

    /// <summary>
    /// 附近有敌人时，按热键栏第一页的 1 / 2 / 3 打两下。
    ///
    /// 不是循环，也不判断连击——123 本身连击由游戏判定，只负责「能按就按」。
    /// 装了 RotationSolver 之类的话，请把它们自己的自动关掉，否则两边抢同一个 GCD。
    /// </summary>
    public bool AutoAttack { get; set; } = true;

    /// <summary>
    /// 只在真的打起来以后才自动找怪。
    ///
    /// 关掉的话，跑图路上只要 25 米内有个战斗 NPC 就会停下开打——骑坐骑、赶路、
    /// 路过别人的 FATE 都会被拽下来。所以默认开：没进战斗时，只打玩家自己选中的怪。
    /// </summary>
    public bool FightOnlyInCombat { get; set; } = true;

    /// <summary>
    /// 跑完之后继续盯一会儿 Questionable。
    ///
    /// 它不是我们的插件：只要有人点了它窗口里的「开始」，它就会按普通模式
    /// 把身上所有能做的任务都做一遍——包括几年前接的主线。收工之后我们本来
    /// 就不管它了，日志里那次「做完三个又去做皇都受伤的灵魂」就是这么来的。
    /// 打开这个，收工后一段时间内谁启动它，我们都按停并说一声。
    /// </summary>
    public bool GuardAfterFinish { get; set; } = true;

    /// <summary>盯多久（分钟）。想自己接着用 Questionable 就 /tc guard off。</summary>
    public int GuardMinutes { get; set; } = 15;

    /// <summary>屏幕上挂一个小的额度浮窗，跟潜水艇那个一样：左键开合、右键拖动。</summary>
    public bool ShowFloatIcon { get; set; } = true;

    public Vector2 FloatIconPos { get; set; } = new(60f, 368f);

    public bool IsSelected(Tribe tribe) => this.Selected.Contains(tribe.Name);

    /// <summary>
    /// 勾选/取消。最多三个——一天要跑的就是三个，多了只是站队。
    /// </summary>
    public bool Toggle(Tribe tribe)
    {
        if (this.Selected.Contains(tribe.Name))
        {
            this.Selected.Remove(tribe.Name);
            return true;
        }

        if (this.Selected.Count >= 3)
            return false;

        this.Selected.Add(tribe.Name);
        return true;
    }

    /// <summary>按清单顺序把勾选的名字还原成部族对象，顺便丢掉已经不存在的条目。</summary>
    public List<Tribe> Resolve()
        => this.Selected
            .Select(Tribes.Find)
            .Where(t => t != null)
            .Select(t => t!)
            .ToList();
}
