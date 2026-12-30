# FM27 Growth Overlay（游戏内档位 / 成长幅度实时标签插件）

把网页工作台的档位与成长模型信息直接显示进 **FM27 游戏界面**里的可选 BepInEx 插件：

- **CA 星星旁**：`83 · 5档`（实时 CA + 当前隐藏档位）
- **PA 星星旁**：`顶146 · S`（有效成长上限 + 成长幅度评级 S–E，按评级着色）
- **球员头部 / 悬浮横幅（ID 旁）**：`CA 83 · PA 146 | 5档·顶146 | 成长S(爆发成长) 2年+61.4 | 打分 212.5`
- 与网页工作台使用**完全同一套** `GrowthModel` 与 `AttributeScore`（已与 Python / JS 跑 300/300 一致性测试向量）。

## 安全边界与原理

- **只读内存，绝不写内存、不注入代码改逻辑、不改存档**：所有内存读取都通过 `ReadProcessMemory` 读取自身进程，并先校验三个 vtable 指针与球员记录 ID，读取失败只会跳过该标签，不会让游戏崩溃。
- 不碰 FM 的选人 AI 或训练系统，因此不会污染生涯；也适合配合其他 mod 使用（默认热键 **F8**，避开 Heffem Academy 的 F7 与 Ability Numbers 的 F9）。
- UI 挂载机制与原生对象内存定位方法改编自学 MIT 开源项目 [`fm27-ability-numbers`](https://github.com/da3gal/fm27-ability-numbers)（作者 da3gal），原 MIT 许可证全文见 [`LICENSE-ability-numbers-MIT.txt`](LICENSE-ability-numbers-MIT.txt)。
- 内存布局偏移针对 **`27.2.1+2536568`（Steam 版）** 实测校验（CA/PA/档位/性格/士气/23 项打分属性命中率 99.5%–100%）。游戏大版本更新若移动结构体偏移，RTTI 找不到虚表时插件会安静关闭，或标签消失；可按 `Memory.cs` 顶部注释重新核对偏移。

## 年龄、设施与比赛经验从哪里来？

插件直接从实时内存读取 **CA、PA、档位、职业、雄心、抗压、士气、23 项打分属性、15 项位置**。年龄与赛季月均比赛经验难以仅凭一段内存结构安全确定，因此采用可选的**双源融合**：

1. 若存在网页工作台解析生成的 `<游戏目录>/FM27-TierViewer/work/latest.json`（工作台每次刷新存档后会自动更新），插件后台线程会在约 2 秒内加载它，每 30 秒检查一次文件更新时间：
   - 用“CA+PA+职业+雄心+23 属性精确键 → 失配时 `(PA, 职业, 档位)` 桶内属性 L1 距离 + 位置重合度模糊匹配”两阶段指纹匹配球员年龄（在 75,321 个实时/存档对照样本上覆盖率 100%、年龄完全一致率 99.77%），并从 `facilities` 取球员所属俱乐部训练设施；
   - 对**本队球员**，若 `UseSeasonXpForOwnPlayers=true`（默认），采用其本赛季估算月均比赛经验分（含 U21 非正式比赛经验折扣），其余球员用 `ScenarioPoints`（默认 100）。
2. 如果没有 `latest.json`（未装网页工作台或还没解析过存档），自动使用配置项 `FallbackAge`（默认 21）、`Facilities`（默认 8）与 `ScenarioPoints`（默认 100）估算，不影响显示。

## 安装

需要你的 FM27 已安装并运行过一次 **BepInEx 6 IL2CPP**（且 `BepInEx/interop` 已由游戏首次启动生成）。

1. 编译或拿到 `FM27GrowthOverlay.dll`（构建产物位于 `plugin/bin/Release/net6.0/FM27GrowthOverlay.dll`，单 DLL 即可，无需附带其他依赖 DLL）。
2. 放到游戏目录的 **`BepInEx/plugins/FM27GrowthOverlay/FM27GrowthOverlay.dll`**（放子文件夹方便管理）。
3. **重启 FM27**（BepInEx 只在游戏启动时加载插件；把 DLL 放进目录不会影响正在运行的游戏进程）。
4. 进入任意生涯存档，打开球员资料页或球队列表即可看到标签；按 **F8** 显示/隐藏全部标签（按 F8 也会同时重读配置文件）。

## 编译方法

本机需安装 .NET SDK（能编译 `net6.0` 目标框架），并在 PowerShell 或命令行执行：

```bash
dotnet build plugin/FM27GrowthOverlay.csproj -c Release -p:GameDir="你的FM27安装目录路径"
```

`GameDir` 用于引用 `BepInEx/core` 与 `BepInEx/interop` 下的互操作程序集（编译后这些引用均 `Private=false`，不会拷贝到输出目录）。

### 离线模型测试（无需启动游戏）

```bash
dotnet run --project plugin/tests/GrowthTests.csproj -c Debug
```

测试内容：与 `growth_model.py` 生成的 300 组成长向量逐字段对照、80 组属性打分对照、40 组赛季月均经验对照、两阶段年龄匹配器测试以及 5 年公开实测曲线锚点校验（`CA57/PA166` 5 档第 12/24 月实测约 `97.2/118.1`，模型输出约 `95.9/118.4`）。

## 配置项（`BepInEx/config/com.jadelin628.fm27growth.cfg`）

| 分组 | 键 | 默认值 | 说明 |
| --- | --- | --- | --- |
| General | `Visible` | `true` | 是否显示标签（F8 切换并记忆） |
| General | `ToggleKey` | `F8` | Unity InputSystem 键名（如 `F8`、`F10`、`Backquote`） |
| General | `ShowOnCurrentStars` | `true` | 在 CA 星星旁显示 `CA · X档` |
| General | `ShowOnPotentialStars` | `true` | 在 PA 星星旁显示 `顶X · 评级` |
| General | `ShowAttributeScore` | `true` | 头部标签附带属性分（门将自动省略） |
| General | `ColorByGrowthGrade` | `true` | 头部与 PA 标签按成长评级 S–E 着色 |
| Growth | `ScenarioPoints` | `100` | 无赛季统计时的默认月比赛经验分（100=Band 4，125=接近满收益） |
| Growth | `TrainingFacilities` | `8` | 无缓存时的回退训练设施等级（影响突破概率；PA≥125 且设施<17 时突破率为 0） |
| Growth | `FallbackAge` | `21` | 无法匹配缓存时的回退年龄 |
| Growth | `UseSeasonXpForOwnPlayers` | `true` | 本队球员优先使用缓存里的本赛季月均经验估算 |
| Style | `Placement` | `Flow` | 星星旁标签布局：`Flow`（跟随流式排版，推荐）/ `Right` / `Below` |
| Debug | `Enabled` | `false` | 记录标签解析调试日志，按 F8 时在日志输出插件与缓存状态 |

## 故障排查与卸载

- 日志位于 `BepInEx/LogOutput.log`，搜索 `FM27 Growth Overlay`。
- 插件内置保护：一分钟内累计 20 次界面异常会自动停用自身并移除标签，不影响游戏运行。
- 若与某些自定义 UI 主题字体冲突，可在配置里修改 `LabelClasses` / `HeaderClasses`（默认使用游戏原生 `body-xs-strong global-text-primary` 样式类）。
- **卸载**：删除 `BepInEx/plugins/FM27GrowthOverlay/` 文件夹即可（可随时直接删除，它不写任何存档或配置以外文件）。

## 许可

本插件代码采用 [MIT](../LICENSE) 许可；其中 `MemoryScan.cs`、内存索引与 `Labels.cs` 的 UI 注入机制改编自 MIT 许可的 `fm27-ability-numbers`（见 `LICENSE-ability-numbers-MIT.txt`）。

## 排障记录

- **1.0.0 → 1.0.1 修复：进游戏后完全看不到标签（与皮肤无关）**  
  原因：BepInEx 在启动最早期调用插件 `Load()`，此时 FM27 引擎模块 `game_plugin.dll` 尚未加载进进程，类虚表查找失败；1.0.0 把该失败永久记为 `s_noClasses = true`，导致整局不再重试、球员内存索引为空。  
  1.0.1 起改为每 10 秒自动重试直到索引建立完成，并在日志中输出进度。正常启动后可在 `BepInEx/LogOutput.log` 看到：
  - `FM27 Growth Overlay 1.0.1 loaded`
  - `FM classes found: person ... player ... attr ...`
  - `[index] xxxxx players indexed (...)`
  - 打开带 CA/PA 星星的球员资料页后：`[ui] Labels attached and visible on screen (...)`
- **在哪个界面看标签**：最稳妥的是打开任意球员的**个人资料主页**（有 CA/PA 星星和顶部横幅的位置）。阵容列表（SquadScreen）只有在当前列表视图包含“能力 / 潜力”星星列时，行内才会出现星星旁标签。按 **F8** 可切换显示/隐藏并在日志打印 `StatusSummary`（含 `trackers`、`attached`、`Memory.Status`）。
