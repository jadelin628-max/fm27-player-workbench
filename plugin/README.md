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
   - **悬停标签**：鼠标移入任一注入标签弹出公式速览提示（有效顶、突破率、月增长乘区、属性分等），移开自动消失。
   - **点击标签或按 F10**：鼠标左键点击任一注入标签，或按 **F10**（默认 `DetailToggleKey`），打开可滚动的完整公式窗口：含档位硬顶、未定档 roll_score 与各档概率、月突破概率规则与代入、月基础增长公式各乘区、12/24 个月预期 CA、多经验情景对比、23 项属性权重与分段得分明细及培养建议。窗口内「刷新数据」重读该球员最新内存，「关闭 F10」或再次按 F10 / Esc 关闭。
   - 默认 **F8** 显示/隐藏标签（避开 Heffem 的 F7、Ability Numbers 的 F9），按下时同时重载 `.cfg` 配置并向日志打印 `StatusSummary`。
4. **配置文件**：`BepInEx/config/com.jadelin628.fm27growth.cfg`
   - `Visible`：是否显示；`ToggleKey`：标签热键（默认 F8）；`ShowOnCurrentStars` / `ShowOnPotentialStars`：分别控制 CA/PA 星星旁标签。
   - `Detail` 节：`DetailToggleKey`（详情窗口热键，默认 F10）、`HoverTooltip`（悬停公式提示开关，默认 true）。
   - `ScenarioPoints`：默认月比赛经验分（默认 100，对应 Band 4 经验跃迁线）。
   - `TrainingFacilities` / `FallbackAge`：无工作台缓存时的默认训练设施与年龄。
   - `UseSeasonXpForOwnPlayers`：本队球员优先使用缓存中的本赛季月均经验。
   - `Placement`：星星标签位置（`Flow` 跟随排版 / `Right` / `Below`）；`LabelClasses` / `HeaderClasses`：USS 类名。
5. **缓存联动与排障**：插件后台每 30 秒检查一次网页工作台的 `work/latest.json`，用两阶段属性/位置指纹匹配获取精确年龄、俱乐部设施和赛季月均经验。若没显示或 CA 标签缺失，查 `BepInEx/LogOutput.log` 中是否有 `FM classes found`、`[index] xxxxx players indexed`、`[ui]`、`[ui-classify]`（未识别节点路径）、`[ui-diag]`（CA/PA 元素可见性与样本）行。本版本内存偏移针对 `27.2.1+2536568` 验证，游戏更新后需重新校验。

## 来源

- UI 标签注入与原生内存安全读取框架改编自 [`fm27-ability-numbers`](https://github.com/da3gal/fm27-ability-numbers)（作者 da3gal，MIT 协议，许可证全文见本目录 `LICENSE-ability-numbers-MIT.txt`）。
- 成长模型与有效上限、月突破规则来自 FM-Arena 等社区研究与存档实测校准（详见项目根目录 README）。

## 许可

本插件代码采用 **MIT License**（见仓库根目录 `LICENSE`）。改编自 `fm27-ability-numbers` 的部分继续遵循其原始 MIT 许可（作者 da3gal）。
