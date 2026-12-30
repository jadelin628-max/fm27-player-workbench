# FM27 球员工作台（Player Workbench & Growth Overlay）

## 简介

本项目包含两个相互独立、也可配合使用的 FM27 工具：

1. **本地网页工作台（应用版）**：只读取存档副本，多进程并行解析并展示每名球员的隐藏档位（Progression Factor，PA 的 70/75/85/95/100%）、CA 成长幅度评级（S–E，按 24 个月预期 CA 增量）、23 项属性打分（满分 374.5，门将不计分）、比赛经验估算、合同身价、15 位置熟练度与游戏语言库官方中文名。包含总览、我的球队（含梯队分栏、成长经验情景对比、U21 比赛经验预警）、全库球员搜索筛选与 CSV 导出、档位概率试算和机制说明。全程不修改存档、不联网、只监听本机 `127.0.0.1`。
2. **游戏内实时标签与公式详情插件（BepInEx 插件版）**：在 FM27 游戏界面的 CA/PA 星星旁和球员资料横幅旁直接显示 `CA·档位`、`顶X·成长评级` 与属性分；鼠标悬停标签弹出公式速览提示，点击标签（或按 F10）打开可滚动的完整计算公式与属性打分明细窗口。只读游戏内存，不改内存、不改存档；支持按 S–E 成长评级着色，并在一分钟内异常达 20 次时自动停用保护。

## 使用方法

### 应用版：本地网页工作台

- **直接运行（推荐）**：在 Releases 中下载 `FM27-Player-Workbench-v1.0.0.exe`，双击运行，浏览器会自动打开 `http://127.0.0.1:8765`。选择你的 `.fm` 存档文件（通常在 `文档/Sports Interactive/Football Manager 27/games/` 或自定义存档目录），之后游戏内另存新档在网页点「重新读取存档」即可。
- **中文名与读档速度**：点击「重新读取存档」或切换存档时会询问是否使用中文名（可勾选“记住选择”）。读档采用多进程并行解析，实测约 40 秒左右（视 CPU 核数而定；异常时自动回退串行），远低于早期版本；不启用中文名可省去词典加载与翻译时间。若首次未用中文名，之后点顶栏「中文名：关」切回开启时，会直接基于已读数据在约 2 秒内补译中文名，无需重新打开存档；切换语言后顶栏按钮随时中英秒切，缓存命中时秒开。
- **关闭程序**：点网页左下角「退出程序」按钮即可（直接关浏览器标签页不会结束后台进程）。
- **其他参数**：`FM27球员工作台.exe 18765` 可指定端口；设置环境变量 `FM27TV_NO_OPEN=1` 可不自动打开浏览器。
- **版本统一**：应用版与游戏内插件统一版本号为 **v1.0.0**，与 GitHub Release 标签同步。

### 插件版：游戏内实时显示

- **前置条件**：游戏内已安装 **BepInEx 6 IL2CPP**，并至少启动过一次游戏生成 `BepInEx/interop`。
- **安装**：在 Releases 中下载插件文件 `FM27GrowthOverlay.dll`，放到游戏目录 `BepInEx/plugins/FM27GrowthOverlay/` 下，**重启 FM27**。
- **查看、公式窗口与快捷键**：
  - 打开带 CA/PA 星星的**球员个人资料页**：CA 星星旁显示如 `83·5档`，PA 星星旁显示如 `顶146·S`（按成长评级着色），顶部横幅/资料 ID 旁显示完整摘要与属性分（门将不显示打分）。
  - **鼠标悬停任一注入标签**：弹出公式速览提示（成长评级、有效顶与硬顶计算、月突破概率、月增长乘区、属性分等）。
  - **鼠标左键点击任一注入标签**：打开该球员的完整详情窗口，逐项展示隐藏档位硬顶与未定档 roll_score 各档概率、月突破概率规则与代入值、月基础增长公式各乘区、12/24 个月预期 CA、多经验情景对比、23 项属性权重与分段得分明细及培养建议；也可按 **F10** 直接对当前页面球员开关该窗口。
  - 按 **F8** 切换标签显示/隐藏，同时重载配置文件并输出当前挂载状态到 `BepInEx/LogOutput.log`。
  - 配置文件：`BepInEx/config/com.jadelin628.fm27growth.cfg`（`Detail` 节可改 `DetailToggleKey` 与 `HoverTooltip`；`General` 节可改 F8 热键、默认月比赛经验分 `ScenarioPoints`、训练设施、标签样式等）。
- **与网页工作台联动**：插件会自动读取网页工作台生成的 `work/latest.json` 缓存，通过属性/位置指纹匹配球员以获取精确年龄、所属俱乐部训练设施和本赛季月均比赛经验；没有缓存时自动回退到配置文件默认值。
- **注意事项**：当前插件内存偏移适配 `27.2.1+2536568`；游戏大版本更新后需重新校验。若重启后 CA 标签仍未显示或公式窗口未弹出，请查看 `BepInEx/LogOutput.log` 中 `FM27 Growth Overlay`、`[index]`、`[ui]`、`[ui-classify]`、`[ui-diag]` 开头的日志行。

### 从源码构建

```bash
# 网页工作台源码运行
pip install fmsave backports.zstd zstandard
python server.py

# 游戏内插件编译（GameDir 指向你的 FM27 安装目录）
dotnet build plugin/FM27GrowthOverlay.csproj -c Release -p:GameDir="D://path//to//Football Manager 27"
```

## 来源

- 解析库：[fmsave](https://pypi.org/project/fmsave/)（只读解析 `.fm` 存档副本）。
- 隐藏档位（Progression Factor）比例、重掷与降档机制：FM-Arena 社区研究及 caiograco 等玩家的 FM27 存档验证。
- 月突破概率、性格/年龄成长乘区与月比赛经验模型：主要来自 LightningFlik 的测试台研究（部分基于 FM24，模型内已注明证据边界，属估算参考而非精确预言）。
- 位置熟练度：FM-Arena 帖 122（caiograco）测试结论。
- 原生类内存定位与 vtable 偏移参考：[Jackhamerp24/Football-Manager-27-Editor](https://github.com/Jackhamerp24/Football-Manager-27-Editor)，并在本机 `27.2.1+2536568` 实测核对。
- 游戏内 UI 标签注入与原生内存安全读取方案：改编自 [da3gal/fm27-ability-numbers](https://github.com/da3gal/fm27-ability-numbers)（MIT 协议，许可证副本见 `plugin/LICENSE-ability-numbers-MIT.txt`）。

## 许可

本项目采用 **MIT License**（见仓库根目录 `LICENSE` 文件），可自由使用、修改与分发，请保留版权与许可声明。

改编自 `fm27-ability-numbers` 的代码继续遵循其原始 MIT 许可（作者 da3gal）。本项目为社区研究的非官方实现，与 Sports Interactive / SEGA 无关；请备份存档并仅在单机离线环境使用 Mod。
