# InGameTranslate（内置翻译）

`gogh Focus with Your Avatar` 的 MelonLoader Mod：**游戏内实时翻译**。拦截 TextMeshPro 的文本设置，把游戏里的外文（名牌、任务板、聊天框等）替换成中文；内置词典优先，查不到再走在线引擎；另带「中→外翻译」输入面板和「翻译记录」面板。

- 当前版本：**0.9.88**（gogh 4.1.2 环境构建，MelonLoader 0.7.3 / net6）
- 作者：XingMang
- 依赖：MelonLoader（net6）+ [ModSettingsHub](https://github.com/xing45/ModSettingsHub)（提供 `ModSettingsHub.Api.dll`，用于热键注册/改绑；没有它 Mod 仍能跑，只是热键改绑不可用）

## 功能

- **游戏内文本翻译（外来语 → 中文）**
  - Harmony 钩住 `TMP_Text.set_text` 与 `SetText(string, bool)`，所有 TextMeshPro 文本（头顶名牌、任务板、聊天窗口等）统一经过翻译队列。
  - 数据来源：**内置词典**（`resources/dict.tsv`，默认只带少量示例词条）→ 词组/整句覆盖表（`in_fixed.tsv` / `out_fixed.tsv`，默认空）→ 在线引擎兜底（可用 **DeepL**（填了 key 时优先）→ **MyMemory** → **Youdao** 桌面词典接口）。
  - **词典来源说明**：作者本机用的 `dict.tsv` 是从 LunaTranslator 的 gogh 翻译记忆导出的，其中包含玩家聊天句子，**不属于公开源码内容**；仓库里的 `dict.tsv` 只有示例。需要离线词典请用 `tools/export_dict.py` 从**你自己的** LunaTranslator 记录导出并重新构建（不导出也能用，在线引擎照常工作）。
  - 繁体 → 简体归一（`resources/t2s.tsv`），避免繁体玩家文本被当成中文以外的语言。
  - 默认只翻译「玩家内容」（名牌 / 任务 / 聊天），不动游戏自带 UI 文本；可在配置里关掉。
  - 可选在译文上方显示原文。
- **中→外翻译面板**（工具栏按钮 / `Ctrl+F11`）
  - 输入中文 → 日语 / 英语 / 韩语；停止输入约 0.7s 自动翻译；带剪贴板按钮兜底，可读聊天框文本。
  - 该游戏不会把键盘/输入法事件送给运行时自建的输入框：面板自己从 IMGUI 事件（含拼音输入法）收字，收不到再读新 Input System 的键盘。
- **翻译记录面板**（工具栏按钮 / `Ctrl+F12`）
  - 游戏原生风格（深色圆角面板 + 白色胶囊按钮 + 星星装饰），列出最近翻译过的文本；打开时阻挡穿透点击与滚轮缩放/移动相机。
- **头像/名字缓存**（`ProfileCache`）
  - 缓存房间内其他玩家的头像与名字（名牌记录里显示头像），并补上自己聊天气泡缺失的名字/头像。
- **工具栏按钮**（`NativeToolbar`）
  - 克隆游戏原生顶栏按钮（只剥离模板自身的绑定，保留 `CommonButtonBehaviour` 等原生点击/悬停组件），图标是内嵌的 64×64 原始 RGBA 数据（`IconArt`）。

## 安装

1. 游戏安装 MelonLoader（net6）。
2. 把 `InGameTranslate.dll` 放进 `游戏目录\Mods\`。
3. 可选：安装 `ModSettingsHub`（用于在设置中改绑热键）。
4. 启动游戏。

## 热键与配置

- `Ctrl+T`：开 / 关翻译（可在 ModSettingsHub 改绑）
- `F3`：详细日志开关
- `Ctrl+F11`：中→外翻译面板
- `Ctrl+F12`：翻译记录面板

配置在 MelonLoader 的 `UserData\MelonPreferences.cfg` 的 `[InGameTranslate]` 分类中（首次启动自动生成）：

| 键 | 默认 | 说明 |
|---|---|---|
| `Enabled` | true | 启用翻译（Ctrl+T 切换） |
| `Online` | true | 词典未命中时使用在线引擎 |
| `UseBuiltinDict` | true | 使用内置词典（LunaTranslator 导出） |
| `OnlyPlayerContent` | true | 只翻译玩家内容（名牌/任务/聊天），不翻译游戏 UI |
| `ShowOriginal` | true | 在译文上方显示原文 |
| `EnableInputPanel` | true | 启用中→外翻译面板 |
| `DeepLKey` | 空 | DeepL API key（免费 key 以 `:fx` 结尾）；设置后优先用 DeepL |
| `VerboseLog` | false | 详细日志（F3 切换） |

此外还有面板/按钮位置等界面记忆项（`ButtonX/ButtonY/RecordPanelX/...`），由面板自动写入。

**用户数据目录**：`UserData\InGameTranslate\`
- `learned.tsv`：在线翻译学习记忆
- `glossary.tsv`：入站（外→中）自定义术语表
- `out_glossary.tsv`：出站（中→外）自定义术语表

## 从源码构建

需要 [.NET SDK](https://dotnet.microsoft.com/)（目标框架 `net6.0`，用 .NET 8 SDK 构建通过）、gogh 4.1.2 + MelonLoader（提供编译引用 DLL），以及 `ModSettingsHub.Api.dll`。

```powershell
dotnet build InGameTranslate.csproj -c Release -p:GameDir="<gogh 游戏目录>"
```

- `GameDir`：游戏安装目录（含 `MelonLoader\` 和 `gogh_Data\`）。取值顺序：`-p:GameDir=...` → 环境变量 `GOGH_GAME_DIR` → 默认 `C:\Program Files (x86)\Steam\steamapps\common\gogh Focus with Your Avatar`。
- `ModSettingsHubApi`：`ModSettingsHub.Api.dll` 路径（默认 `$(GameDir)\Mods\ModSettingsHub.Api.dll`，即已安装的 ModSettingsHub 自带的 DLL）。可用 `-p:ModSettingsHubApi="D:\path\to\ModSettingsHub.Api.dll"` 覆盖；找不到时构建会直接报错提示。
- 输出：`bin\Release\net6.0\InGameTranslate.dll`。

## 源码结构

```
InGameTranslate/
├─ InGameTranslateMod.cs   MelonMod 入口：配置项、热键注册、Harmony 补丁安装与重试
│                          （TMP_Text.set_text / SetText、选择 setter、相机滚轮拦截）
├─ Translator.cs           翻译核心（≈2,100 行）：文本过滤/队列/缓存、内置词典与 t2s、
│                          术语表与学习记忆、在线引擎（DeepL / MyMemory / Youdao）、
│                          玩家内容判定、名牌/聊天/任务文本扫描
├─ TranslatePanel.cs       中→外翻译面板（中文 → 日语/英语/韩语；自绘输入 + IMGUI 收字 + 剪贴板）
├─ RecordPanel.cs          翻译记录面板（原生风格 UI、条目编辑、阻挡穿透点击/滚轮）
├─ ProfileCache.cs         房间玩家档案缓存（头像/名字，用于名牌与自己的聊天气泡）
├─ NativeToolbar.cs        克隆游戏原生顶栏按钮作为工具栏入口
├─ IconArt.cs              内嵌 64×64 RGBA 图标 → 运行时 Sprite
├─ resources/
│   ├─ dict.tsv            内置词典（示例词条；source<TAB>translation，UTF-8 无 BOM，可用工具自行导出替换）
│   ├─ t2s.tsv             繁 → 简字符表
│   ├─ in_fixed.tsv        入站整句固定译法（示例；可自行添加）
│   ├─ out_fixed.tsv       出站整句固定译法（示例；中文<TAB>lang<TAB>text）
│   └─ icon_*.bytes        工具栏图标原始 RGBA
└─ tools/
    └─ export_dict.py      可选工具：从 LunaTranslator 的 gogh 翻译记忆导出 dict.tsv
                           （环境变量 LUNA_TRANSLATION_RECORD_DIR 指向 cache\translation_record）
```

## 说明与边界

- 只覆盖 TextMeshPro 文本；旧版 `UnityEngine.UI.Text`、图片/贴图文字不在范围内。
- 本仓库的词典/固定表只含示例词条（不含作者个人翻译记忆/聊天记录）；自行导出的词典是离线数据。开启 `Online` 后，未命中的文本会发送到第三方翻译接口（MyMemory / Youdao；填了 `DeepLKey` 时 DeepL 优先）。不想联网可在配置里关闭 `Online`（只靠内置词典与固定表）。
- 在线接口受网络与配额影响；`learned.tsv` 会记住已翻译过的句子，避免重复请求。
- 适配 gogh 4.1.2 的 IL2CPP / TMP 结构；游戏更新后可能需要重新核对类型名与字段。
