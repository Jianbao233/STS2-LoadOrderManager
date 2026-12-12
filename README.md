# LoadOrderManager

Slay the Spire 2 mod that lets you manually edit mod load order in-game.

`Load Order` button is injected into the official Modding screen. Reorder mods, click apply, and the mod writes the order into `settings.save` (`mod_settings.mod_list`).  
Changes apply on **next game launch**.

---

## 功能

- 在官方 `Modding` 页面注入 `Load Order` 按钮
- 支持上移/下移/置顶/置底
- 启用/禁用单个模组（✓/✗）
- 智能排序优先满足依赖关系，对可同时加载的条目优先排前置库。首字母排序只按名称排列。
- 两种排序都按固定规则比较名称，同名时依次比较模组 ID、来源。相同的清单在不同系统语言和初始顺序下得到相同的结果。
- 与上次应用的快照对照时，只比较两次都启用的模组的相对顺序。提示会指出换序的两个模组，启停变化和缺失分别提示。
- 模组预设（Preset）：命名并切换"启用/禁用"配置
- **预设的新模组策略**：预设保存之后才订阅的模组，只在 `Default` 预设里默认开启，其它预设默认关闭（每个预设独立开关，见下）
- 剪贴板导入/导出
- 一键保存到 `settings.save`
- 自动检测客户端语言并切换 UI 文案
- i18n 采用**外部文件**，便于后续维护和社区共建

---

## 安装与升级

```text
LoadOrderManager/
  LoadOrderManager.dll
  mod_manifest.json
  i18n/*.lang
```

从 v0.4.1 开始，游戏直接通过 `[ModInitializer]` 启动根目录的单个 DLL。手工升级时请用新包替换原模组目录，旧版的 `bin/g0.107.1/LoadOrderManager.Impl.dll` 已不需要。原有预设、日志和应用快照保留在游戏用户目录的 `LoadOrderManager/` 下，升级无需迁移。

---

## 预设的新模组策略

`presets.json`（schema v2）为每个预设保存三个字段：

| 字段 | 含义 |
|---|---|
| `DisabledMods` | 该预设明确禁用的模组 |
| `KnownMods` | 该预设"见过"的模组（创建/应用预设时记录） |
| `AutoEnableNewMods` | 之后新订阅的模组在此预设中的默认状态 |

规则：

- 预设**见过**的模组：按 `DisabledMods` 判定（未列入即启用）。
- 预设**没见过**的模组（订阅发生在预设保存之后）：按 `AutoEnableNewMods` 判定，并在列表里标记 `NEW`。
- 切换预设时只预览启停状态，不会把当前列表写入之前的预设。点「应用」才更新当前生效的预设、写入 `settings.save`，并把新模组记入所选预设。切换前请先应用需要保留的启停修改。
- 新建、重命名、删除和「新模组自动启用」开关会即时保存。新建预设会记录当时列表中的启停状态。手动开关过的模组在本次预览中保留选择。
- 首次创建默认预设或升级 v0.3.0 数据时，会把已安装的模组记为已知，保留原启停状态。默认预设自动开启新模组，新建的预设默认关闭。

**联机前请留意**　游戏可能在第一次启动时已加载新订阅的模组。面板显示的是下次启动的选择。请确认开关并点击「应用」，重启游戏后再联机。

> 已知限制：预设按 **模组 Id** 匹配（与游戏 `ModManager.Initialize` 的匹配方式一致）。同名模组同时存在于 `mods/` 与创意工坊时，二者共用一个预设条目，无法分别开关。

---

## i18n 外部文件

语言文件目录：`i18n/*.lang`  
每个语言一个文件，例如：

- `en.lang`
- `zhs.lang`
- `zht.lang`
- `ja.lang`

文件格式：

```ini
# comment
key=value
status_loaded=Loaded {0} mods.
```

约定：

- UTF-8 编码、LF 行尾（见 `.gitattributes`）
- 每行 `key=value`
- 支持 `\n`
- 占位符用 `{0}`, `{1}`（`string.Format`）
- 缺键回退到 `en.lang`

当前支持：

- English (`en`)
- 简体中文 (`zhs`)
- 繁體中文 (`zht`)
- Korean (`ko`)
- German (`de`)
- Japanese (`ja`)
- French (`fr`)
- Russian (`ru`)
- Spanish - Spain (`es-ES`)
- Spanish - Latin America (`es-419`)
- Portuguese - Brazil (`pt-BR`)
- Polish (`pl`)
- Turkish (`tr`)
- Italian (`it`)

欢迎 PR 提交新语言或改进现有翻译。

> 缺少翻译的旧界面文案会回退到英文。

---

## 兼容说明

- 本 mod 不热重载游戏资源，不会在运行中重新加载 DLL/PCK
- 改动是"下次启动生效"，这与游戏原生加载机制一致
- `affects_gameplay = false`，不改战斗逻辑
- `min_game_version = 0.107.1`（最低支持版本，不是最新版本——写成最新版本会让老分支被游戏直接拒载）

---

## 排查日志

- 本 mod 会写独立日志到：`user://LoadOrderManager/load_order_manager.log`
- Windows 下通常位于 `%APPDATA%\SlayTheSpire2\LoadOrderManager\load_order_manager.log`
- 日志记录模组版本、读取的顺序、快照差异、i18n 目录、布局检查与保存结果。

---

## 构建

使用 .NET 9 和 Godot.NET.Sdk 4.5.1。构建脚本按清单的最低支持版本选择 SDK，默认使用 `v0.107.1`，需要同目录下的 `sts2.dll`、`GodotSharp.dll` 和 `0Harmony.dll`。

```powershell
.\build.ps1 -NoLocalDeploy                   # 编译并校验 build 和 torelease
.\build.ps1 -NoLocalDeploy -SdkRoot D:\SDK  # 使用 D:\SDK\v0.107.1
.\build.ps1                                  # 另同步到本机游戏目录
.\build.ps1 -NoLocalDeploy -StageWorkshop    # 另同步工坊本地工作区，不上传
```

版本号取自 `LoadOrderManager.csproj`。构建会校验程序集名称、版本号和单 DLL 结构，再逐个核对复制文件的哈希值。同步至旧版目录时会清理已知的旧实现 DLL，发现其他额外文件时会保留文件并停止同步。

## 开发自检

`LOADORDER_SELFTEST=rules` 在内存中检查跨语言排序、同名与多来源排序、依赖与循环、快照差异以及预设对新模组的处理。成功时日志包含 `PASS: sorting, snapshots and preset policy`。请在独立游戏副本和临时用户目录运行无头测试，避免写入个人存档。

UI 布局的桌面复现（模拟移动端小画布）：

```powershell
$env:LOADORDER_UI_SIMULATE_H=654   # 模拟逻辑画布高度
$env:LOADORDER_UI_COMPACT=1        # 强制紧凑布局
```

启动后看 `load_order_manager.log` 里的 `UI layout:` / `UI layout check:` 两行：
`footerInside=True` 与 `dialogInside=True` 即表示页脚完整落在画布内。

### 无头端到端自检（`SelfTest.cs`）

`SelfTest` 在**未设置环境变量时完全惰性**，正常启动不做任何事；设置后才驱动一次脚本化验证
（用于 CI/无头回归，不需要人工点界面）：

```powershell
$env:LOADORDER_SELFTEST="full"                     # panel 仅检查面板，full 可创建测试预设
$env:LOADORDER_SELFTEST_WRITE="1"                  # 允许写 settings.save（默认不应用）
$env:LOADORDER_SELFTEST_APPLY="Default"            # 在哪个预设上执行「应用」
$env:LOADORDER_SELFTEST_PROBE="SomeModId"          # 当作"新订阅的模组"来观察策略
& "F:\...\SlayTheSpire2.exe" --headless --quit-after 0 --log-file <日志路径>
```

输出全部带 `[SelfTest]` 前缀（同时进 `godot.log` 与 `load_order_manager.log`）：
驱动方式、每个预设下的 `known/disabled/entries`、探针模组的 `known/enabled/isNew`、
布局校验结论、以及「应用」之后 `settings.save` 里的实际条目。

> 驱动用的是 `SceneTreeTimer` 链，而不是节点 `_Process` 或 `SceneTree.ProcessFrame` 信号
> ——后两者在游戏启动过程中会被暂停/中断，导致自检静默卡死（实测踩过）。

---

## License

MIT
