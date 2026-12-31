# FM27GrowthOverlay 游戏内实时标签插件

## 简介

FM27 的 BepInEx 插件：在游戏界面的 CA/PA 星星旁直接显示数值、隐藏档位与成长幅度评级，在球员头部/悬浮资料旁显示一行完整摘要，并支持悬停公式提示与点击查看完整计算明细。

- CA 星星旁：`83·5档`
- PA 星星旁：`顶146·S`（按 S–E 成长评级着色）
- 头部横幅 / 悬浮资料：`CA 83 · PA 146  |  5档·顶146  |  成长S(爆发成长) 2年+61.4  |  打分 212.5`（门将不计属性分）

只读内存（`ReadProcessMemory`），绝不写内存、不改存档、不改 AI 选人；内置一分钟 20 次异常自动停用并清理标签的保护。

## 使用方法

1. **前提**：游戏已安装 **BepInEx 6 IL2CPP**，并至少完整启动过一次游戏以生成 `BepInEx/interop`。
2. **安装**（也可从 GitHub Releases 直接下载现成的 `FM27GrowthOverlay.dll`，版本与网页工作台统一为 **v1.0.0**，对应 Release 标签 `v1.0.0`）：
   - 源码编译：
     ```bash
     dotnet build plugin/FM27GrowthOverlay.csproj -c Release -p:GameDir="D://path//to//Football Manager 27"
     ```
     产物位于 `plugin/bin/Release/net6.0/FM27GrowthOverlay.dll`。
   - 将 `FM27GrowthOverlay.dll` 放到 `<游戏目录>/BepInEx/plugins/FM27GrowthOverlay/` 下，**重启 FM27**。
3. **查看、公式详情与快捷键**：
   - 打开任意球员的**个人资料主页**（带 CA/PA 星星与顶部横幅）。阵容列表只有包含能力/潜力星星列时才会在行内出现星星标签。
   - **悬停标签**：鼠标移入任一注入标签弹出大白话公式提示；离开标签后提示保留约 2 秒再消失，方便把光标移过去细看。
   - **点击标签或按 F10**：鼠标左键点击（按下瞬间即响应并拦截列表默认点击，不会因游戏选中行而失效）或按 **F10**（默认 `DetailToggleKey`）打开完整公式窗口。文案全部为自然语言加可手算公式，包含结论、培养建议、档位与性格上限、突破概率、月增长六项系数拆解、4 档比赛经验对比、23 项属性打分手算算式与位置熟练度。
   - **翻页、刷新与关闭**：窗口内滚动鼠标滚轮，或点右上角「上一页 / 下一页」翻页；「刷新」重读该球员最新内存；「关闭 (Esc/F10)」、按 **Esc** 或按 **F10** 关窗。窗口不使用游戏原生 `ScrollView`（已规避其滚轮空引用崩溃），所有回调均带异常保护。
   - 默认 **F8** 显示/隐藏标签（避开 Heffem 的 F7、Ability Numbers 的 F9），按下时同时重载 `.cfg` 配置并向日志打印 `StatusSummary`。
4. **配置文件**：`BepInEx/config/com.jadelin628.fm27growth.cfg`
   - `Visible`：是否显示；`ToggleKey`：标签热键（默认 F8）；`ShowOnCurrentStars` / `ShowOnPotentialStars`：分别控制 CA/PA 星星旁标签。
   - `Detail` 节：`DetailToggleKey`（详情窗口热键，默认 F10）、`HoverTooltip`（悬停公式提示开关，默认 true）。
   - `ScenarioPoints`：默认月比赛经验分（默认 100，对应 Band 4 经验跃迁线）。
   - `TrainingFacilities` / `FallbackAge`：无法从游戏原生数据读到时的兜底训练设施与年龄（正常情况插件直接从游戏内存读取出生日期、当前游戏日期、所属俱乐部训练设施与球员姓名，无需工作台即可独立显示）。
   - `UseSeasonXpForOwnPlayers`：本队球员优先使用缓存中的本赛季月均经验。
   - `Placement`：星星标签位置（`Flow` 跟随排版 / `Right` / `Below`）；`LabelClasses` / `HeaderClasses`：USS 类名。
5. **独立运行、缓存联动与排障**：插件不依赖网页工作台即可实现全部功能——年龄由游戏内出生日期与当前游戏日期实时算出，训练设施和俱乐部名直接读所属俱乐部结构，名字读游戏内字段并匹配界面中文文本。若存在网页工作台的 `work/latest.json`，插件每 30 秒检查一次，用属性/位置指纹匹配额外补充本赛季月均比赛经验（原生读到的年龄、设施优先）。若没显示或 CA 标签缺失，查 `BepInEx/LogOutput.log` 中是否有 `FM classes found`、`[index] xxxxx players indexed`、`[ui]`、`[ui-classify]`、`[ui-diag]` 行。本版本内存偏移针对 `27.2.1+2536568` 验证，游戏更新后需重新校验。

## 来源

- UI 标签注入与原生内存安全读取框架改编自 [`fm27-ability-numbers`](https://github.com/da3gal/fm27-ability-numbers)（作者 da3gal，MIT 协议，许可证全文见本目录 `LICENSE-ability-numbers-MIT.txt`）。
- 成长模型与有效上限、月突破规则来自 FM-Arena 等社区研究与存档实测校准（详见项目根目录 README）。

## 许可

本插件代码采用 **MIT License**（见仓库根目录 `LICENSE`）。改编自 `fm27-ability-numbers` 的部分继续遵循其原始 MIT 许可（作者 da3gal）。
