using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace TribalCall;

/// <summary>
/// 主窗口：勾部族、看进度、开始停止。没有第二页。
/// 另外挂一个小的额度浮窗，跟潜水艇那个一个套路。
/// </summary>
public sealed class Ui
{
    private readonly Config config;
    private readonly Runner runner;
    private readonly Travel travel;
    private readonly Allowance allowance;
    private readonly Aetherytes aetherytes;
    private readonly QuestLauncher quests;
    private readonly Combat combat;
    private readonly Action save;

    private bool open;

    /// <summary>浮窗按下时的鼠标位置，用来区分「点一下」和「拖走」。</summary>
    private Vector2 floatPressPos;
    private bool floatDragging;
    private Vector2 floatDragOffset;

    public Ui(
        Config config,
        Runner runner,
        Travel travel,
        Allowance allowance,
        Aetherytes aetherytes,
        QuestLauncher quests,
        Combat combat,
        Action save)
    {
        this.config = config;
        this.runner = runner;
        this.travel = travel;
        this.allowance = allowance;
        this.aetherytes = aetherytes;
        this.quests = quests;
        this.combat = combat;
        this.save = save;
    }

    public void Toggle() => this.open = !this.open;

    public void Draw()
    {
        // 浮窗先画：主窗口关着的时候它也得在
        this.DrawFloatIcon();

        if (!this.open)
            return;

        ImGui.SetNextWindowSize(new Vector2(430, 620), ImGuiCond.FirstUseEver);

        if (!ImGui.Begin("蛮族召集", ref this.open))
        {
            ImGui.End();
            return;
        }

        this.DrawStatus();
        ImGui.Separator();
        this.DrawList();
        ImGui.Separator();
        this.DrawFooter();

        ImGui.End();
    }

    private void DrawStatus()
    {
        var running = this.runner.Running;
        var color = running ? new Vector4(0.42f, 0.86f, 0.46f, 1f) : new Vector4(0.62f, 0.66f, 0.70f, 1f);

        ImGui.TextColored(color, running ? $"● {this.runner.Status}" : $"○ {this.runner.Status}");

        if (running && this.runner.Progress.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"({this.runner.Progress})");
        }

        // 今日剩余限额：游戏里「友好部族任务受理限额」那一行，所有部族共用 12 个
        var left = this.allowance.Remaining;
        var text = left < 0
            ? $"今日剩余限额 —/{Allowance.Max}"
            : $"今日剩余限额 {left}/{Allowance.Max}（已接 {Allowance.Max - left}）";

        ImGui.TextColored(AllowanceColor(left), text);

        ImGui.SameLine();
        ImGui.TextDisabled($"· {Allowance.ResetText}");
    }

    private void DrawList()
    {
        ImGui.TextDisabled($"选 1-3 个部族（已选 {this.config.Selected.Count}/3）· 类型决定用哪个套装");

        // 按类型成组排：战斗在上、采集居中、生产在下，
        // 跟三个套装号输入框的顺序对得上，勾的时候不用来回跳。
        var ordered = Tribes.All
            .OrderBy(t => KindOrder(t.Kind))
            .ToArray();

        for (var i = 0; i < ordered.Length; i++)
        {
            var tribe = ordered[i];
            var selected = this.config.IsSelected(tribe);

            // 换组时插一条分组标题，扫一眼就知道哪几行是同一类
            if (i == 0 || ordered[i - 1].Kind != tribe.Kind)
            {
                ImGui.Spacing();
                ImGui.TextDisabled($"── {tribe.KindText} ──");
            }

            ImGui.PushID(i);

            if (ImGui.Checkbox("##sel", ref selected))
            {
                if (this.config.Toggle(tribe))
                    this.save();
            }

            ImGui.SameLine();

            // 类型摆在最前面：选的时候得知道这一趟要穿哪身
            ImGui.TextColored(KindColor(tribe.Kind), $"[{tribe.KindText}]");
            ImGui.SameLine();

            // 正在跑的那一个高亮一下，省得看不出现在到哪了
            var isCurrent = this.runner.Running && this.runner.Current?.Name == tribe.Name;
            if (isCurrent)
                ImGui.TextColored(new Vector4(1f, 0.84f, 0.38f, 1f), tribe.Name);
            else
                ImGui.Text(tribe.Name);

            ImGui.SameLine();

            // 配了套装号就顺手回显，没配就只显示地图
            var gearset = this.config.GearsetFor(tribe);
            ImGui.TextDisabled(gearset > 0
                ? $"{tribe.PlaceName} · #{gearset}"
                : tribe.PlaceName);

            ImGui.PopID();
        }
    }

    private void DrawFooter()
    {
        var life = this.travel.HasLifestream;
        var nav = this.travel.HasNavmesh;

        ImGui.TextColored(
            life ? new Vector4(0.42f, 0.86f, 0.46f, 1f) : new Vector4(0.9f, 0.4f, 0.4f, 1f),
            life ? "Lifestream ✓" : "Lifestream ✗");

        ImGui.SameLine();

        ImGui.TextColored(
            nav ? new Vector4(0.42f, 0.86f, 0.46f, 1f) : new Vector4(0.9f, 0.4f, 0.4f, 1f),
            nav ? "vnavmesh ✓" : "vnavmesh ✗");

        ImGui.Spacing();
        ImGui.TextDisabled($"已存路线 {this.travel.CacheCount} 条 · 命中 {this.travel.CacheHits}"
                           + $" · 实算 {this.travel.Pathfinds}");

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("走过的路会记住（pathcache.json），下次去同一个点直接复用，不再重算 A*。");

        if (ImGui.SmallButton("清空路线缓存"))
            this.travel.ClearCache();

        ImGui.Spacing();

        if (this.runner.Running)
        {
            if (ImGui.Button("停止", new Vector2(120, 0)))
                this.runner.Stop();
        }
        else
        {
            if (ImGui.Button("开始", new Vector2(120, 0)))
                this.runner.Start();
        }

        ImGui.SameLine();

        var fly = this.config.AllowFly;
        if (ImGui.Checkbox("允许飞行", ref fly))
        {
            this.config.AllowFly = fly;
            this.save();
        }

        ImGui.SameLine();

        var auto = this.config.AutoInteract;
        if (ImGui.Checkbox("自动接任务", ref auto))
        {
            this.config.AutoInteract = auto;
            this.save();
        }

        var floatIcon = this.config.ShowFloatIcon;
        if (ImGui.Checkbox("显示额度浮窗（左键开合 / 右键拖动）", ref floatIcon))
        {
            this.config.ShowFloatIcon = floatIcon;
            this.save();
        }

        // ── 出门前的准备 ──
        var switchJob = this.config.AutoSwitchGearset;
        if (ImGui.Checkbox("传送前按类型切职业", ref switchJob))
        {
            this.config.AutoSwitchGearset = switchJob;
            this.save();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("三个套装号：战斗 / 采集 / 生产（游戏「套装列表」从上往下数，0 = 不切）");

        // 顺序按「战斗 / 采集 / 生产」，跟游戏里部族窗口自上而下的排法一致，
        // 填的时候不用来回找哪一格是哪个
        ImGui.SetNextItemWidth(56f);
        var combat = this.config.CombatGearset;
        if (ImGui.InputInt("战斗", ref combat, 0, 0))
        {
            this.config.CombatGearset = Math.Clamp(combat, 0, 100);
            this.save();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(56f);
        var gather = this.config.GatherGearset;
        if (ImGui.InputInt("采集", ref gather, 0, 0))
        {
            this.config.GatherGearset = Math.Clamp(gather, 0, 100);
            this.save();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(56f);
        var craft = this.config.CraftGearset;
        if (ImGui.InputInt("生产", ref craft, 0, 0))
        {
            this.config.CraftGearset = Math.Clamp(craft, 0, 100);
            this.save();
        }

        var autoQst = this.config.AutoStartQuestionable;
        if (ImGui.Checkbox("接完自动让 Questionable 开始", ref autoQst))
        {
            this.config.AutoStartQuestionable = autoQst;
            this.save();
        }

        ImGui.SameLine();
        ImGui.TextDisabled(this.quests.Available ? "Questionable ✓" : "Questionable ✗");

        var questFirst = this.config.QuestBeforeNext;
        if (ImGui.Checkbox("做完当前部族再切下一个职业", ref questFirst))
        {
            this.config.QuestBeforeNext = questFirst;
            this.save();
        }

        ImGui.Spacing();
        ImGui.TextDisabled(this.config.QuestBeforeNext
            ? "每个部族：切职业 → 传送 → 接满 → 做完交掉 → 再切下一套职业去下一站。"
            : "一路只接不做，全部接完再一起交给 Questionable（接完就切下一个职业）。");

        var guard = this.config.GuardAfterFinish;
        if (ImGui.Checkbox("跑完后盯着 Questionable（它被启动去做别的老任务就按停）", ref guard))
        {
            this.config.GuardAfterFinish = guard;
            this.save();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(90f);
        var guardMin = this.config.GuardMinutes;
        if (ImGui.DragInt("分钟##guard", ref guardMin, 0.2f, 1, 180))
        {
            this.config.GuardMinutes = Math.Clamp(guardMin, 1, 180);
            this.save();
        }

        if (this.runner.GuardActive)
            ImGui.TextColored(new Vector4(0.5f, 0.85f, 0.5f, 1f),
                $"正在盯着 Questionable，还剩 {this.runner.GuardMinutesLeft} 分钟");
        else
            ImGui.TextDisabled("收工后 Questionable 只要被点开始，就会去做身上几年前接的老任务——这个选项替你按停。");

        ImGui.Spacing();
        var autoAttack = this.config.AutoAttack;
        if (ImGui.Checkbox("自动按热键栏 1 / 2 / 3（接任务 / 做任务 / 手动打怪都生效）", ref autoAttack))
        {
            this.config.AutoAttack = autoAttack;
            this.save();
        }

        ImGui.SameLine();
        ImGui.TextDisabled(this.combat.LastAction == "还没有"
            ? "还没按过"
            : $"上次：{this.combat.LastAction}");

        ImGui.TextDisabled($"最近一次没按：{this.combat.LastSkip}　（/tc combat 看详细原因）");

        var onlyCombat = this.config.FightOnlyInCombat;
        if (ImGui.Checkbox("只在打起来以后自动找怪（跑图 / 坐骑 / 路过不碰技能）", ref onlyCombat))
        {
            this.config.FightOnlyInCombat = onlyCombat;
            this.save();
        }

        ImGui.TextDisabled("读的是热键栏第一页前三个格子；宏和道具会跳过。坐骑上不动手，也不会把你拽下马。装 RotationSolver 之类的话请关掉它的自动。");
    }

    /// <summary>
    /// 额度浮窗。跟潜水艇那个共用一套交互：左键点一下开合主窗口，右键按住拖动，位置记到配置里。
    /// 数字用大字直接写在块上——豆芽看的时候不用再把鼠标悬上去。
    /// </summary>
    private void DrawFloatIcon()
    {
        if (!this.config.ShowFloatIcon)
            return;

        var left = this.allowance.Remaining;
        var label = left < 0 ? $"族 —" : $"族 {left}/{Allowance.Max}";
        var size = new Vector2(MathF.Max(70f, ImGui.CalcTextSize(label).X + 22f), 30f);

        ImGui.SetNextWindowPos(this.config.FloatIconPos, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0f);

        // NoMove：禁掉 ImGui 自带的整窗拖动（无标题栏时左键按住就能拖），
        // 位置只由下面「右键按住」那段用 SetWindowPos 控制。
        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNavFocus
            | ImGuiWindowFlags.NoBringToFrontOnFocus;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        var shown = ImGui.Begin("##tribal-float", flags);
        ImGui.PopStyleVar(2);

        if (shown)
        {
            var p0 = ImGui.GetCursorScreenPos();
            var p1 = p0 + size;
            var draw = ImGui.GetWindowDrawList();

            // 配色跟状态走：额度没了深红、运行中绿、待机深灰
            var fill = left == 0
                ? new Vector4(0.45f, 0.16f, 0.16f, 0.92f)
                : this.runner.Running
                    ? new Vector4(0.15f, 0.45f, 0.22f, 0.92f)
                    : new Vector4(0.16f, 0.16f, 0.19f, 0.85f);

            draw.AddRectFilled(p0, p1, ImGui.ColorConvertFloat4ToU32(fill), 6f);
            draw.AddRect(p0, p1, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.18f)), 6f);

            var textSize = ImGui.CalcTextSize(label);
            draw.AddText(p0 + ((size - textSize) * 0.5f), ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.95f)), label);

            if (ImGui.IsWindowHovered())
            {
                draw.AddRect(p0, p1, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.55f)), 6f);

                // 左键：点一下开关主窗口（按下到松开位移小于 4px 才算点击）
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    this.floatPressPos = ImGui.GetMousePos();

                if (ImGui.IsMouseReleased(ImGuiMouseButton.Left)
                    && Vector2.Distance(this.floatPressPos, ImGui.GetMousePos()) < 4f)
                    this.open = !this.open;

                // 右键：按住拖动换位置
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                {
                    this.floatDragging = true;
                    this.floatDragOffset = ImGui.GetMousePos() - ImGui.GetWindowPos();
                }

                ImGui.SetTooltip(this.BuildFloatTooltip(left));
            }

            // 拖动中：跟着鼠标走；松手时存一次位置
            if (this.floatDragging)
            {
                if (ImGui.IsMouseDown(ImGuiMouseButton.Right))
                {
                    ImGui.SetWindowPos(ImGui.GetMousePos() - this.floatDragOffset);
                    this.config.FloatIconPos = ImGui.GetWindowPos();
                }
                else
                {
                    this.floatDragging = false;
                    this.config.FloatIconPos = ImGui.GetWindowPos();
                    this.save();
                }
            }
        }

        ImGui.End();
    }

    private string BuildFloatTooltip(int left)
    {
        var text = left < 0
            ? "蛮族召集 · 限额未知（还没进游戏）"
            : $"蛮族召集 · 今日剩余限额 {left}/{Allowance.Max}";

        text += $"\n{Allowance.ResetText}";

        if (this.runner.Running)
            text += $"\n{this.runner.Status}{(this.runner.Progress.Length > 0 ? $"（{this.runner.Progress}）" : string.Empty)}";

        text += "\n左键：打开/收起窗口\n右键按住：拖动位置";
        return text;
    }

    /// <summary>列表分组顺序：战斗 → 采集 → 生产 → 两者皆可，跟三个套装号输入框一致。</summary>
    private static int KindOrder(TribeKind kind) => kind switch
    {
        TribeKind.Combat => 0,
        TribeKind.Gathering => 1,
        TribeKind.Crafting => 2,
        _ => 3,
    };

    /// <summary>类型配色：战斗偏红、生产偏黄、采集偏绿、两种都行偏青。</summary>
    private static Vector4 KindColor(TribeKind kind) => kind switch
    {
        TribeKind.Combat => new Vector4(0.90f, 0.45f, 0.40f, 1f),
        TribeKind.Crafting => new Vector4(0.95f, 0.78f, 0.35f, 1f),
        TribeKind.Gathering => new Vector4(0.45f, 0.85f, 0.55f, 1f),
        _ => new Vector4(0.45f, 0.78f, 0.90f, 1f),
    };

    private static Vector4 AllowanceColor(int left) => left switch
    {
        < 0 => new Vector4(0.62f, 0.66f, 0.70f, 1f),
        0 => new Vector4(0.90f, 0.40f, 0.40f, 1f),
        <= 3 => new Vector4(1f, 0.78f, 0.35f, 1f),
        _ => new Vector4(0.42f, 0.86f, 0.46f, 1f),
    };
}
