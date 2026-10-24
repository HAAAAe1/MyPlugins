# MyPlugins

个人 Dalamud 第三方插件仓库（FF14 国服 / XIVLauncherCN，API 15）。托管在 Gitee。

## 添加方法

1. 打开 **Dalamud 设置 → 实验性功能 → 自定义插件库**
2. 添加以下地址：
   ```
   https://gitee.com/camerAAA/MyPlugins/raw/main/pluginmaster.json
   ```
3. 点击页面顶部的 **保存**
4. 打开 **Dalamud 插件管理器**，即可浏览/安装本仓库中的插件

> 地址固定，发版不需要改。

## 插件列表

| 名称 | 版本 | 说明 |
|------|------|------|
| **SubFleet** | 1.0.7 | 部队工房潜艇作业：按 DailyRoutines 的顺序收取、修理、再出航，多角色按名册轮换。切角色需要 Lifestream |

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
- 仓库地址必须返回**原始 JSON**（本仓库用 Gitee 的 `/raw/` 直链），填网页地址会解析失败。

## 发布 SubFleet

```bash
cd SubFleet
dotnet build -c Release
cd ../MyPlugins
rm -f dist/SubFleet-<版本>.zip
(cd ../SubFleet/bin/Release && zip -q ../../../MyPlugins/dist/SubFleet-<版本>.zip SubFleet.dll SubFleet.json)
```

然后改 `pluginmaster.json` 里 SubFleet 的 `AssemblyVersion` / 两个 `DownloadLink` / `LastUpdate`。

发完记得：提交 → 打 tag `vX.Y.Z` → 推送到 Gitee。订阅走 raw，提交后立刻生效，不用等缓存。
