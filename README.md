# FM27 球员工作台

把 Football Manager 27 存档里每名球员的隐藏信息，拼成一份可在浏览器里查看的本地仪表盘：**隐藏档位（Progression Factor）**、**属性打分**、**中文名**、**比赛经验估算**、**合同与身价**，并在球员详情里附带 **15 个位置熟练度评分**。

- 只读取存档**副本**，绝不修改原存档，也不注入游戏进程。
- 本地运行（只监听 `127.0.0.1`），不联网、不上传任何数据。
- 开箱即用的单文件 exe，或从源码运行。

> 社区逆向结论整理，并非 Sports Interactive 官方文档。工具仅供单机存档分析与养成决策参考，请先备份存档。

## 快速开始

### 方式一：exe（推荐）

1. 从 [Releases](https://github.com/jadelin628-max/fm27-player-workbench/releases) 下载 `FM27-Player-Workbench-v1.0.0.exe`（原名为 `FM27球员工作台.exe`），放到任意目录（放在游戏目录或其子目录里会自动识别游戏与存档位置）。
2. 双击运行，浏览器会自动打开 `http://127.0.0.1:8765`。首次解析约 1–2 分钟（含从游戏语言库提取中文词典，页面显示进度），之后走缓存秒开。
3. 在游戏里存档后，点右上角 **「↻ 读取最新存档」** 刷新，会与上次快照对比并标出档位变化（如 `3档 → 4档 ↑`）。
4. 用完点左下角 **「退出程序」** 关闭本地服务。

缓存与快照写在 exe 同目录的 `work/`、`snapshots/`，便携存放；启动日志在 `work/viewer.log`。

### 方式二：源码运行

需要 Python 3.11+：

```bash
pip install -r requirements.txt
python server.py
```

Windows 也可以双击 `启动档位查看器.bat`。

### 目录自动定位

- **存档目录**：优先读游戏偏好 `%LOCALAPPDATA%\Sports Interactive\Football Manager 27\Preferences\version *\user_data_location.xml`（游戏内改过“用户数据文件夹”也能找到），其次 `文档\Sports Interactive\Football Manager 27\games`。
- **游戏安装目录**（用于提取中文名）：优先查找 exe/脚本所在目录及其上级，其次 Steam 注册表与库目录。
- 可用环境变量覆盖：`FM27_GAMES_DIR`（存档目录）、`FM27_GAME_DIR`（游戏安装目录）、`FM27_LANG_DB`（直接指定 `lang_db.dat`）。

## 界面与功能

左侧导航共 5 个页面，右上角可切换存档与刷新：

| 页面 | 内容 |
| --- | --- |
| **总览** | 核心指标卡（人数、平均属性分、总身价、周薪、已卡档位、合同≤450天）；档位分布；**优先关注**（合同进入贬值区、卡在档位上限、低职业/雄心刹车、17+ 设施突破机会）；身价 Top 5 / 属性分 Top 5。 |
| **我的球队** | 支持按**梯队分栏**：`全部` / `一线队` / `U21` / `U18`（按存档中球员所属梯队 team_id 判定，不是只按年龄；其他梯队如有也会自动列出）。分栏选择同时作用于下面三个子标签页，点击子标签栏或分栏按钮即可切换。<br>• **球员明细**：阵容档位分布（随分栏联动）+ 全队明细（CA/PA、属性分、隐藏档位、档位上限 CA、CA 进度、状态、身价/周薪、合同剩余、档位变化，球员名下显示所属梯队标签），表头可排序。<br>• **比赛经验**：4 张汇总卡；出场/分钟/评分/POTM、赛季 XP、月均 XP 与 125 目标进度、上一场 XP；单场经验计算器（FM24 公式）。<br>• **合同与身价**：身价合计、周薪、到期、剩余天数、球队定位、规则标签；FM27 身价模型要点。 |
| **全库球员** | 10 万+ 球员搜索（中/英文名、俱乐部）；按档位、状态、年龄、PA、属性分、身价筛选；排序、分页、导出 CSV。 |
| **档位概率试算** | FM24 代码还原的计分公式与 1–20 行概率表，调整各项因子估算下次掷骰五档概率；附各档分布参考。 |
| **机制说明** | 各模块的规则、公式、证据强度与来源链接（含位置熟练度机制说明；单独的位置熟练度页面已移除，位置评分在球员详情抽屉中查看）。 |

也支持通过 URL 参数直达，例如 `?page=squad&group=u21`、`?page=squad&stab=xp&group=u18`（`stab` 可取 `roster` / `xp` / `value`）。旧的 `?page=xp`、`?page=value` 会自动跳转到“我的球队”对应子标签，旧的 `?page=pos` 跳回“我的球队”。

**球员详情抽屉**（任意表格点一行）：档位阶梯与 CA/PA 轨道 → 属性打分（分数、强度档、23 项明细）→ 比赛经验 → 位置熟练度 → 合同与身价 → 球员信息 → 档位评分参考。

### 中文名

- 球员默认显示**中文名**，下方小字保留**英文原名**（搜索支持中英文）。
- 中文译名来自玩家本机游戏安装目录的 `shared/data/database/db/<版本>/<版本>_fm/lang_db.dat` 中的中文姓名表。词典构建时严格区分两类记录：**单别名记录**（单词 ↔ 官方译名零件，进入逐词翻译词典，同名多译取出现次数多、用字常见者）与**多别名组合名记录**（如 `[Jorge, Dionísio] ↔ 若热·迪奥尼索`，只登记整名键，绝不把别名里的单词污染成整名）。日/韩/中球员按“姓+名”顺序拼接。
- 整名命中但译名里不含间隔号 `·`、而原名含空格时，视为可疑截断，自动回退逐词翻译（避免出现 `Mohamed Salah → 穆罕默德` 这类只译出一半的名字）。
- 内置少量人工校正表（如 `Hao → 郝`、`Gang → 刚`、`Quinn → 坎`、`Jorge → 若热`、`Dionísio → 迪奥尼索`），并支持用户自建 `work/cn_overrides.json`（如 `{"Saka": "萨卡"}`）覆盖任意词条，该文件放在本地 `work/` 目录、不会上传。
- 找不到游戏语言库时自动回退为英文名。本工具不联网、不随仓库分发任何游戏数据。

## 数据口径与证据强度

解析由 `tier_core.py` 完成（当前 **schema 5**）：
`u/n/cn/a/c/cu/ca/pa/prc/t/p/gk/sa/pro/amb/det/ldr/mor/crep/tv/we/cs/ce/st/loan/sq/posq`，本队球员另附 `ss`（赛季统计）、`lm`（最近一场），全队附 `xp_ctx`（比赛经验估算上下文）。其中 `sq` 为所属梯队标识（`first` / `u21` / `u18` 等，由 `club.teams` 的 `team_type` 映射本队 `team_id` 得到），`posq` 为 15 个位置评分（仍在球员详情抽屉展示）。

| 模块 | 结论 | 来源与强度 |
| --- | --- | --- |
| **隐藏档位** | 1–5 档，CA 上限 = PA 的 70/75/85/95/100%；硬停、已得 CA 不回收；0 = 尚未掷骰。FM27 存档位置：`game_db` 球员记录 `+0` uint16 CA、`+2` int16 PA、**`+7` uint8 档位**。 | FM-Arena 帖 115 / 839，FM24 代码 + 多存档统计；本工具在存档上复核：取值全在 0–5、各档 CA/PA 堆积峰值落在 70/75/85/95。 |
| **档位掷骰** | 按职业/雄心/决心、设施、士气、氛围、人际关系、队长、挂牌、语言、经理支持计分 1–20 查概率表；首次月度发展、转会、**新合同生效日**、设施变化（全队）、换帅（全队）重掷；被挂牌、AWOL、长期伤病等只降不升；设施 ≥17 有突破机会。 | FM24 代码（LightningFlik）；FM24 内存位置 `Player+0x263`。 |
| **属性打分** | 统一一套权重、不分位置，门将不打分；1–20 显示属性，5 段线性累加；34 项中 23 项权重非零，满分 374.5；强度阶梯 240/250/260/275/290/300。 | 社区权重表《球员打分权重 v20261225 新版本》；抗压取隐藏 Pressure，弱势脚取左右脚较低值。 |
| **比赛经验** | 月目标约 125 分（>150 收益极小）；U18 免费档；评分/进球/助攻不计分。本工具的赛季/月均/上一场 XP 为**估算**：赛事级别由参赛俱乐部平均声望估算，avgCA 取本队前 16 人均值，r 按年龄保守取值，逐场分布由赛季汇总近似。 | FM-Arena《[FM24] Match experience》（注明 FM24 only）；单场计算器严格按公式，赛季汇总仅作相对参考。 |
| **合同与身价** | 只展示存档当前身价/周薪/合同起止/定位/租借状态，并按规则打标签（合同 <450 天逐日贬值、30 岁后年龄扣减、24 岁及以下潜力溢价、球队定位系数等）；不重算价格（缺各国价格表）。 | caiograco 2026-12-04（与 107,838 名球员 97.8% 吻合；27.2.0 后部分数值可能变）。 |
| **位置熟练度** | ≥16 无可测代价，15 起出现，10 左右代价最大（单外场约 −0.04 xPts/场，门将单独 10 约 −0.27 分/场）；外场 10 以下不再加深。 | FM-Arena 帖 122（caiograco，2 万组测试）。 |

## 项目结构

```
FM27-TierViewer/
├─ server.py            # 本地 HTTP 服务（127.0.0.1:8765）与静态页面
├─ tier_core.py         # 存档解析、档位/属性分/身价/经验等字段计算、缓存与快照
├─ cn_names.py          # 从游戏 lang_db.dat 提取中文姓名词典并翻译球员名
├─ web/index.html       # 单页前端（5 个页面 + 详情抽屉，无外部依赖）
├─ assets/              # 图标与 Windows 版本信息
├─ docs/机制扩展调研.md  # 社区机制调研与扩展路线（参考）
├─ build_exe.bat        # 一键重新打包 exe（PyInstaller）
├─ 启动档位查看器.bat    # 源码运行入口
├─ requirements.txt
├─ LICENSE              # MIT
└─ .gitignore           # 忽略 work/、snapshots/、exe 等本地文件
```

运行时会在程序目录生成 `work/`（数据缓存、中文词典缓存、日志）与 `snapshots/`（档位快照）；两者都不进入版本库。

## 重新打包 exe

修改代码或前端后，双击 `build_exe.bat`（需要 PyInstaller，脚本会自动安装）。产物为单文件 `FM27球员工作台.exe`。

## 来源

- FM-Arena：[The hidden, variable, probabilistic cap to CA growth](https://fm-arena.com/threads/the-hidden-variable-probabilistic-cap-to-ca-growth.115)
- FM-Arena：[FM24] The ability cap（LightningFlik）
- FM-Arena：[FM24] Match experience（LightningFlik）
- FM-Arena：FM27 match engine: what we know so far（位置熟练度）
- FMPortugal：Why your youngsters never reach their potential in FM27 / Player values in FM27
- 爆棚 PlayGM：FM 的 CA 到底怎么算的（逆向 pre-game editor）
- 解析库：[fmsave](https://pypi.org/project/fmsave/)

## 许可

[MIT](LICENSE)。与 Sports Interactive / Sega 无关；Football Manager 为其各自权利人的商标。
