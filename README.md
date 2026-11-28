# MyPlugins

个人 Dalamud 第三方插件仓库（FF14 国服 / XIVLauncherCN，API 15）。主仓在 GitHub，`gitee` 是另一个远端。

## 添加方法

1. 打开 **Dalamud 设置 → 实验性功能 → 自定义插件库**
2. 添加以下地址：
   ```
   https://raw.githubusercontent.com/HAAAAe1/MyPlugins/main/pluginmaster.json
   ```
   国内网络访问 raw 不通时，可以试 Gitee 另一份：
   ```
   https://gitee.com/camerAAA/MyPlugins/raw/main/pluginmaster.json
   ```
   注意 Gitee 那份的下载链指向的是 Gitee 自己的 dist，只有推到 `gitee` 远端的版本才包含最新插件。
3. 点击页面顶部的 **保存**
4. 打开 **Dalamud 插件管理器**，即可浏览/安装本仓库中的插件

> 地址固定，发版不需要改。

## 插件列表

| 名称 | 版本 | 说明 |
|------|------|------|
| **SubFleet** | 1.0.7 | 部队工房潜艇作业：按 DailyRoutines 的顺序收取、修理、再出航，多角色按名册轮换。切角色需要 Lifestream |
| **TribalCall** | 0.1.0 | 勾选 1-3 个蛮族部族，按类型自动切套装 → 传送 → 走去接取点 → 接下当日任务，接完交给 Questionable 执行 |

## 说明

- `pluginmaster.json` 遵循 [Dalamud 第三方插件仓库格式](https://github.com/goatcorp/Dalamud/wiki/Third-Party-Plugin-Repo-Format)
- **真正会被校验的只有三个字段**（见 `PluginRepository.IsValidManifest`）：`InternalName`、`Name`、
  `AssemblyVersion`。缺任何一个，这条目会被静默丢弃（只写进 `dalamud.log`，界面上什么都不提示）。
- 其余字段都是可选的，但影响显示：`Punchline`/`Description` 是卡片正文，`Author` 是作者，
  `LastUpdate`（Unix 秒）是「最后更新」列，`DownloadCount` 是下载数，`Changelog` 是更新说明，
  `DalamudApiLevel` 决定与客户端 API 的兼容判定。
- `CategoryTags` 只能填白名单里的词，否则不生效：`other` / `jobs` / `ui` / `minigames` /
  `inventory` / `sound` / `social` / `utility`（大小写不敏感）。
- `ApplicableVersion` 填 `"any"` 是合法的，表示不限制游戏版本。
- 第三方仓库**不能覆盖**官方仓库里已存在的 `InternalName`，同名条目会被整条丢弃（安全策略）。
- 仓库地址必须返回**原始 JSON**（GitHub 走 `raw.githubusercontent.com`，Gitee 走 `/raw/` 直链），
  填网页地址会解析失败。

## 发布流程

```bash
# 1. 编译
cd <插件目录>
dotnet build -c Release

# 2. 打包（zip 里只放 dll + json，不要多一层目录）
rm -f ../MyPlugins/dist/<插件>-<版本>.zip
(cd bin/Release && zip -q -X ../../../MyPlugins/dist/<插件>-<版本>.zip <插件>.dll <插件>.json)

# 3. 改 pluginmaster.json：AssemblyVersion / 两个 DownloadLink / LastUpdate / Changelog
#    LastUpdate 用 date +%s 取当前 Unix 秒
```

发完记得：提交 → 打 tag → 推到 GitHub，再 `git push gitee main` 同步镜像。

## 版本历史

- **TribalCall 0.1.0**：首个公开版本。15 个部族（战斗 7 / 采集 3 / 生产 4 / 鲶鱼精两者皆可）；
  按类型切套装（`RaptureGearsetModule.EquipGearset`，注意收的是 0 起索引）；
  传送点按 `Aetheryte` 表坐标算最近的那个；剩余限额读 `QuestManager.GetBeastTribeAllowance`；
  接完调 `Questionable.StartQuest`。
- **SubFleet 1.0.7**：潜艇收取/修理/出航全流程走通，多角色名册轮换。
