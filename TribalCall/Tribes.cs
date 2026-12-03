namespace TribalCall;

/// <summary>
/// 部族任务要什么职业。三类，不是随便分的：
/// 战斗类给战职、制作类给生产、采集类给采集，走错门连任务都接不到。
/// </summary>
public enum TribeKind
{
    /// <summary>战斗精英 / 魔法导师。</summary>
    Combat,

    /// <summary>能工巧匠（制作）。</summary>
    Crafting,

    /// <summary>大地使者（采集）。</summary>
    Gathering,

    /// <summary>
    /// 生产和采集都能接（鲶鱼精族：DoH / DoL 都可以，经验按当前职业算）。
    /// 切职业时优先用生产套装，没配再用采集。
    /// </summary>
    Either,
}

/// <summary>
/// 一个蛮族部族的接取点信息。
///
/// 坐标是从游戏数据里算出来的，不是踩点踩的：
/// <c>Quest.IssuerLocation</c> 直接指向 <c>Level</c> 表，而 Level 表带 X/Y/Z。
/// 同一个部族往往有好几个接取 NPC（不同等级段由不同人发任务），这里取任务数最多的那一个。
/// </summary>
/// <param name="Name">部族全名，游戏里显示的就是这个。</param>
/// <param name="TerritoryId">接取点所在地图。</param>
/// <param name="X">接取 NPC 的世界坐标。</param>
/// <param name="Y">接取 NPC 的世界坐标（高度）。</param>
/// <param name="Z">接取 NPC 的世界坐标。</param>
/// <param name="AetheryteId">内置的以太之光行号，只在查表失败时兜底。</param>
/// <param name="AetheryteName">内置的以太之光名字，同上。</param>
/// <param name="PlaceName">地图名，只用来显示。</param>
/// <param name="Kind">这个部族要什么职业。</param>
/// <param name="AetheryteOverride">
/// 指定传送点，0 表示按距离自动挑最近的大水晶。
/// 有些部族「直线最近」不等于「走过去最近」（隔山、隔河、要绕城墙），
/// 自动挑会挑错，这种就手动钉死一个。
/// </param>
public sealed record Tribe(
    string Name,
    uint TerritoryId,
    float X,
    float Y,
    float Z,
    uint AetheryteId,
    string AetheryteName,
    string PlaceName,
    TribeKind Kind,
    uint AetheryteOverride = 0)
{
    public System.Numerics.Vector3 Position => new(this.X, this.Y, this.Z);

    /// <summary>部族名前面那截（「瓦努族：美艳的衮杜」→「瓦努族」），列表里显示得下。</summary>
    public string ShortName
    {
        get
        {
            var colon = this.Name.IndexOf('：');
            return colon > 0 ? this.Name[..colon] : this.Name;
        }
    }

    public string KindText => this.Kind switch
    {
        TribeKind.Combat => "战斗",
        TribeKind.Crafting => "生产",
        TribeKind.Gathering => "采集",
        _ => "生产/采集",
    };
}

/// <summary>
/// 内建的部族清单。
///
/// 只收 3.0 以后（苍穹之禁城起）的 15 个部族。2.0 的五个（蜥蜴人、妖精、地灵、鱼人、鸟人）
/// 任务结构不一样，等级只有 41-48，那个阶段豆芽还在跑主线，排进来只是添乱，所以整个拿掉。
///
/// 类型分布：3.x 两战一制、4.x 两战一制、5.x 一战一采一制、
/// 6.x 一战两制（这个版本没有采集部族）、7.x 一战一采一制。
/// </summary>
public static class Tribes
{
    public static readonly Tribe[] All =
    {
        // 3.x 苍穹之禁城
        new("瓦努族：美艳的衮杜", 401, -799f, -133f, -404f, 72, "云顶营地", "阿巴拉提亚云海", TribeKind.Combat),
        new("骨颌族：离群一族", 398, 57f, -48f, -175f, 76, "尾羽集落", "龙堡参天高地", TribeKind.Combat),
        new("莫古力族：莫古力修复团", 400, -336f, 59f, 314f, 78, "莫古力之家", "翻云雾海", TribeKind.Crafting),

        // 4.x 红莲之狂潮
        new("甲人族：碧玉寻宝众", 613, 394f, -120f, -232f, 105, "碧玉水", "红玉海", TribeKind.Combat),
        new("阿难陀族：阿露帕国境警备队", 612, -28f, 56f, 236f, 98, "帝国东方堡", "基拉巴尼亚边区", TribeKind.Combat),
        new("鲶鱼精族：大鲶大祭执行委员会", 622, -780f, 128f, 97f, 109, "重逢集市", "太阳神草原", TribeKind.Either),

        // 5.x 暗影之逆焰
        new("仙子族：梦园仙子", 816, -454f, 71f, 575f, 144, "群花馆", "伊尔美格", TribeKind.Combat),
        new("奇塔利族：卢利采掘队", 817, 787f, -46f, -219f, 142, "蛇行枝", "拉凯提卡大森林", TribeKind.Gathering),
        // 矮人族的沃茨之锤在城北，乔布要塞在城市最南端，直线距离近得要命，
        // 实际要穿过整座城。传奥斯塔尔严命城（#136）出门就是山道。
        new("矮人族：沃茨之锤", 813, -617f, 66f, -425f, 136, "奥斯塔尔严命城", "雷克兰德", TribeKind.Crafting, 136),

        // 6.x 晓月之终途
        new("悌阳象族：河马骑手团", 957, -66f, 40f, 321f, 169, "新港", "萨维奈岛", TribeKind.Combat),
        new("奥密克戎族：背世咖啡厅", 960, 315f, 482f, 148f, 179, "半途终旅", "天外天垓", TribeKind.Gathering),
        new("兔兔族：梦明工作室", 959, -204f, -49f, -274f, 174, "泪湾", "叹息海", TribeKind.Crafting),

        // 7.x 金曦之遗辉
        new("佩鲁佩鲁族：图拉尔旅行公司", 1188, 771f, 13f, -264f, 202, "哈努聚落", "克扎玛乌卡湿地", TribeKind.Combat),
        new("辉鳞族：恒彩农园", 1189, 589f, -143f, 729f, 205, "红豹村", "亚克特尔树海", TribeKind.Gathering),
        new("尤卡巨人族：雪棱拜坛修复团", 1187, 493f, 142f, 783f, 200, "瓦丘恩佩洛", "奥阔帕恰山", TribeKind.Crafting),
    };

    public static Tribe? Find(string name)
        => System.Array.Find(All, t => t.Name == name);

    public static Tribe? FindByTerritory(uint territoryId)
        => System.Array.Find(All, t => t.TerritoryId == territoryId);
}
