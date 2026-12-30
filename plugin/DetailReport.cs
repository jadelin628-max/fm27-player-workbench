// Pure formatting of player growth/score formulas into lines for tooltip and detail window.
// Mirrors growthCard / growthAdviceText / attrScoreCard in web/index.html.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace FM27GrowthOverlay
{
    public readonly struct ReportLine
    {
        public readonly string Text;
        public readonly string ColorHex;
        public readonly int FontSize;
        public ReportLine(string text, string colorHex = "#E5E7EB", int fontSize = 12)
        {
            Text = text; ColorHex = colorHex; FontSize = fontSize;
        }
        public static ReportLine Section(string title) => new ReportLine(title, "#60A5FA", 13);
        public static ReportLine Muted(string text) => new ReportLine(text, "#9CA3AF", 11);
    }

    public static class DetailReport
    {
        static readonly CultureInfo IC = CultureInfo.InvariantCulture;
        static string F1(double v) => v.ToString("0.0", IC);
        static string F2(double v) => v.ToString("0.00", IC);
        static string I(int v) => v.ToString(IC);

        public static readonly string[] PosCodes = { "GK", "SW", "DL", "DC", "DR", "DM", "ML", "MC", "MR", "AML", "AMC", "AMR", "ST", "WBL", "WBR" };

        static string ReasonLabelZh(string r) => Logic.ReasonLabel(r);

        static string ScoreLevelLabel(double sc) => AttributeScore.ScoreLevel(sc);

        static List<string> AdviceLines(PlayerSnapshot s, GrowthResult g)
        {
            var tips = new List<string>();
            int tf = s.Facilities;
            int pa = s.Pa;
            switch (g.Reason)
            {
                case "chars":
                    tips.Add("• 职业素养或雄心 ≤3 触发了性格二次刹车：有效顶被压到约 70–80% PA，且职业 ≤3 时永远无法靠月突破绕过。若年龄小且其他条件好，可等待换档重掷机会，否则按低上限预期培养。");
                    break;
                case "cap":
                    tips.Add("• 当前 CA 已顶到有效上限且月突破通道基本关闭（" +
                             (tf < 17 && pa >= 125 ? $"训练设施 {tf} <17 且 PA≥125 时突破概率为 0" : "职业素养偏低导致突破概率极低") +
                             "）。想继续涨 CA，主要靠新合同生效日/转会等重掷升档，或改善设施与职业素养后的突破。");
                    break;
                case "will_cap":
                    tips.Add($"• 增长期内会触到当前档位硬顶（{g.HardCap}" + (g.CharCap.HasValue ? $"，性格刹车顶 {g.CharCap.Value}" : "") +
                             "）。已得 CA 不会因降档丢失，可在合同快到期或谈新约生效日前后利用替换式重掷争取升档；切勿随便挂牌（只降不升）。");
                    break;
                case "xp":
                    tips.Add($"• 模型给定的月比赛经验分仅 {F1(g.XpPoints)} 分（低于 80 分区间），距离解除属性月增长限制的 100 分（Band 4）缺口明显。优先安排正式比赛首发或外租到能打主力的球队；梯队非正式比赛（经验 F 无 1.0 下限、级别加成低）攒分效率远低于一线队正式比赛。");
                    break;
                case "bypass":
                    tips.Add(g.EliteBypass
                        ? "• 满足 设施≥17 + 职业≥15 + PA≥180：每月 100% 突破硬顶，档位上限几乎形同虚设，只要保持出场与训练就能一路朝 PA 冲刺。"
                        : $"• 当前月突破概率约 {F1(g.PBr)}%，每月有小概率临时突破档位上限，因此长期顶可略高于档硬顶（但突破不会改写档位字节本身）。");
                    break;
            }
            if (tips.Count == 0)
            {
                if (g.Grade == "S" || g.Grade == "A") tips.Add("• 档位、年龄、性格与月经验组合良好，属于当前情景下最值得保证比赛时间、重点培养的对象。");
                else if (g.Reason == "pa") tips.Add("• 距离 PA 天花板已不足 6 点，基本练满；后续重点转向保持状态、延长巅峰与避免降级。");
                else tips.Add("• 按当前设定稳步成长，没有出现极端刹车；可参考下方多情景表，比较增加比赛时间后的收益。");
            }
            if (s.XpNonComp && s.Age > 18)
                tips.Add($"• 本队实证提示：该球员本赛季出场统计被记为非竞争性比赛（U21 赛事常见），比赛经验 F 值没有 1.0 下限；当前月均经验约 {F1(g.XpPoints)} 分，若转为一线队正式比赛或外租踢职业联赛正式比赛，成长评级可能明显上调。");
            if (tf < 17 && pa >= 125 && s.Pro > 9 && !g.EliteBypass)
                tips.Add($"• 所属/本队训练设施 {tf}（<17）且 PA ≥125：月突破概率为 0。对 PA≥125 的 1–4 档球员而言，提升训练设施到 17 以上是打开突破通道的前提。");
            if (g.XpPoints < 80 && s.Age < 28)
            {
                var g100 = GrowthModel.EstimateWithXp(s.GrowthInput, 100);
                if (g100 != null)
                    tips.Add($"• 若给予充足正式比赛（按 100 分/月情景），该球员可升至 {g100.Grade}（{Logic.GradeLabel(g100.Grade)}）、2 年预期增量约 +{F1(g100.D24)} CA。");
            }
            return tips;
        }

        // Compact formula summary shown on hover next to the star label
        public static List<ReportLine> BuildTooltip(PlayerSnapshot s, string kindFocus)
        {
            var list = new List<ReportLine>();
            string title = string.IsNullOrEmpty(s.PlayerName) ? $"球员 #{s.Ca}" : s.PlayerName;
            if (!string.IsNullOrEmpty(s.ClubName)) title += " · " + s.ClubName;
            list.Add(new ReportLine(title + "   （点击查看完整公式与打分明细，F10 开关窗口）", "#93C5FD", 12));

            var g = s.Growth;
            if (g != null)
            {
                string gradeCol = Logic.GradeColorHex(g.Grade);
                list.Add(new ReportLine($"成长 {g.Grade} · {Logic.GradeLabel(g.Grade)}：12月 CA {F1(g.Ca12)} (+{F1(g.D12)})，24月 CA {F1(g.Ca24)} (+{F1(g.D24)})", gradeCol, 13));
                list.Add(new ReportLine($"有效顶 {g.EffCap} = min(硬顶 {g.HardCap}, 性格顶 {(g.CharCap.HasValue ? I(g.CharCap.Value) : "无刹车=" + I(s.Pa))}, PA {s.Pa})；距顶空间 {g.Room}", "#FBBF24"));

                if (s.Tier >= 1)
                    list.Add(new ReportLine($"硬顶 = floor(PA × 档比例) = floor({s.Pa} × {g.CapPct / 100.0:0.00}) = {g.HardCap}（{s.Tier}档对应 {g.CapPct:0}%，1–5档为 70/75/85/95/100%）"));
                else if (g.RollScore.HasValue)
                {
                    int rs = g.RollScore.Value;
                    var row = g.RollOdds;
                    string oddsTxt = row != null ? string.Join("/", row) + "%" : "";
                    list.Add(new ReportLine($"未定档 roll_score = (Pro+Amb+Det)/3 − 4 + 设施/4 + (士气−10)/2 → {rs}分（1–5档概率 {oddsTxt}），期望比例 {g.CapPct:0.0}% → 期望硬顶 {g.HardCap}", "#D1D5DB"));
                }

                list.Add(new ReportLine("月突破概率规则：Pro≤3→0；设施≥17且Pro≥15且PA≥180→100%；Pro>9且(设施≥17或PA<125)→(Pro−9)/120；其余→0", "#D1D5DB"));
                list.Add(new ReportLine($"代入：设施 {s.Facilities}，职业 {s.Pro}，PA {s.Pa} → 月突破率 {F2(g.PBr)}%" + (g.EliteBypass ? "（精英直通已触发）" : ""), "#A7F3D0"));

                list.Add(new ReportLine($"月基础增长 g = 曲线(有效经验分 {F1(g.XpPoints)}) × 年龄系数 × headroom({F2(g.Headroom)}) × 职业乘区({F2(g.ProMultVal)}) × 雄心乘区({F2(g.AmbMultVal)}) × 档位微调({F2(g.Tm)}) ≈ {F2(g.BaseMonthlyNow)}/月", "#D1D5DB"));
                list.Add(new ReportLine($"headroom = clamp(((PA−CA)/60)^0.4, 0.12, 1) = {F2(g.Headroom)}；本月经验分 {F1(g.XpPoints)} 来源：" + (s.XpFromSeason ? "本队赛季月均经验" : "配置情景分 ScenarioPoints"), "#9CA3AF"));
            }
            else
            {
                list.Add(new ReportLine($"PA = {s.Pa}（范围码/未知），无法按精确 PA 量化成长幅度；档位 {s.Tier}。", "#FBBF24"));
            }

            if (!s.IsGk && s.Score >= 0)
                list.Add(new ReportLine($"属性打分 {F1(s.Score)} / 374.5（{ScoreLevelLabel(s.Score)}）：23 项属性按 1→4→8→12→16→20 五段线性插值累加（1 得 0 分）", "#C4B5FD"));
            else if (s.IsGk)
                list.Add(new ReportLine("属性打分：门将不参与权重表 v20261225 打分。", "#9CA3AF"));
            list.Add(new ReportLine($"年龄 {s.Age}（{(s.AgeFromCache ? "缓存匹配" : "默认回退")}）· 职业 {s.Pro} · 雄心 {s.Amb} · 决心 {s.Det} · 抗压 {s.Pressure} · 士气 {s.Morale}", "#9CA3AF", 11));
            return list;
        }

        // Full report for the F10 / click detail window
        public static List<ReportLine> BuildWindow(PlayerSnapshot s)
        {
            var list = new List<ReportLine>();
            var g = s.Growth;

            list.Add(ReportLine.Section("一、核心结论与数据口径"));
            if (g != null)
            {
                string gc = Logic.GradeColorHex(g.Grade);
                list.Add(new ReportLine($"成长评级 {g.Grade}（{Logic.GradeLabel(g.Grade)}）   |   2 年预期 CA {F1(g.Ca24)}（+{F1(g.D24)}）   |   12 个月 CA {F1(g.Ca12)}（+{F1(g.D12)}）   |   当前 CA {s.Ca}", gc, 14));
                list.Add(new ReportLine($"有效成长顶 {g.EffCap}（硬顶 {g.HardCap}）  ·  月突破概率 {F2(g.PBr)}%  ·  距有效顶空间 {g.Room} CA  ·  距 PA 剩余空间 {g.RoomPa} CA  ·  模型月经验 {F1(g.XpPoints)} 分", "#FBBF24", 12));
                list.Add(new ReportLine($"主因：{ReasonLabelZh(g.Reason)}  |  年龄 {s.Age}（{(s.AgeFromCache ? "latest.json 指纹匹配" : "配置默认年龄")}）  |  训练设施 {s.Facilities}  |  职业 {s.Pro} / 雄心 {s.Amb} / 决心 {s.Det} / 抗压 {s.Pressure} / 领导力 {s.Ldr} / 士气 {s.Morale}"));
                list.Add(new ReportLine("经验口径：" + s.XpNote, "#9CA3AF", 11));
            }
            else
            {
                list.Add(new ReportLine($"PA 为范围码（{s.Pa}），游戏未给出精确 PA，无法量化成长幅度；隐藏档位为 {s.Tier}，可参考未入档概率或属性打分。", "#FBBF24"));
            }

            list.Add(new ReportLine("CA / PA 读取自游戏内存（本机只读），CA/PA 内存比例属性已换算为 1–20 显示值；打分用当前属性而非存档快照属性。"));

            if (g != null)
            {
                list.Add(ReportLine.Section("二、培养建议（同工作台详情卡）"));
                foreach (var tip in AdviceLines(s, g))
                    list.Add(new ReportLine(tip, "#FDE68A", 12));

                list.Add(ReportLine.Section("三、公式 ①：档位硬顶与未定档骰子期望"));
                list.Add(new ReportLine("五档硬上限比例 CAP：1档 = 70% PA，2档 = 75%，3档 = 85%，4档 = 95%，5档 = 100%（档位 0 表示尚未掷骰定档）。"));
                list.Add(new ReportLine("硬顶公式：hardCap = floor(PA × capPct)"));
                if (s.Tier >= 1)
                    list.Add(new ReportLine($"代入：{s.Tier} 档 → capPct = {g.CapPct / 100.0:0.00}，hardCap = floor({s.Pa} × {g.CapPct / 100.0:0.00}) = {g.HardCap} CA", "#A7F3D0"));
                else
                {
                    list.Add(new ReportLine("未定档期望公式：roll_score = int(clamp((Pro+Amb+Det)/3 − 4 + 设施/4 + (士气−10)/2, 1, 20))，期望比例 capPct = Σ (概率ᵢ × 档位比例ᵢ)", "#D1D5DB"));
                    if (g.RollScore.HasValue && g.RollOdds != null)
                    {
                        var r = g.RollOdds;
                        string probs = $"1档 {r[0]}% / 2档 {r[1]}% / 3档 {r[2]}% / 4档 {r[3]}% / 5档 {r[4]}%";
                        list.Add(new ReportLine($"代入：roll_score = {g.RollScore.Value}（对应 20 档概率表第 {g.RollScore} 行：{probs}） → 期望 capPct = {g.CapPct:0.0}% → 期望 hardCap = floor({s.Pa} × {g.CapPct / 100.0:0.000}) = {g.HardCap}（非固定上限，仅期望值参考）", "#A7F3D0"));
                    }
                    else
                    {
                        list.Add(new ReportLine($"性格/士气数据不足，按默认期望比例 {g.CapPct:0.0}% 估算，期望 hardCap = {g.HardCap}", "#A7F3D0"));
                    }
                }

                list.Add(ReportLine.Section("四、公式 ②：性格二次刹车与有效成长顶"));
                list.Add(new ReportLine("规则：当 职业 Pro ≤ 3 或 雄心 Amb ≤ 3 时触发二次刹车：取 m = min(Pro, Amb)（缺失按 2 处理），若 m = 1 则 charCap = floor(0.70×PA)，否则 charCap = floor(0.80×PA)；其余情况无刹车 charCap = PA。"));
                list.Add(new ReportLine($"代入：Pro {s.Pro}、Amb {s.Amb} → {(g.CharBrake ? $"触发刹车，charCap = {g.CharCap.Value}" : "未触发刹车，charCap = PA")}；有效顶 effCap = min(hardCap {g.HardCap}, charCap {(g.CharCap.HasValue ? I(g.CharCap.Value) : I(s.Pa))}, PA {s.Pa}) = {g.EffCap}", "#A7F3D0"));

                list.Add(ReportLine.Section("五、公式 ③：月突破概率（不改写档位字节）"));
                list.Add(new ReportLine("分段规则："));
                list.Add(new ReportLine("  · Pro ≤ 3：突破概率 = 0（职业过低永久锁死月突破）"));
                list.Add(new ReportLine("  · 设施 ≥ 17 且 Pro ≥ 15 且 PA ≥ 180：突破概率 = 100%（精英直通 eliteBypass，直接朝 PA 增长）"));
                list.Add(new ReportLine("  · Pro > 9 且（设施 ≥ 17 或 PA < 125）：突破概率 pBr = (Pro − 9) / 120"));
                list.Add(new ReportLine("  · 其余情况：突破概率 = 0（典型即 设施 < 17 且 PA ≥ 125）"));
                list.Add(new ReportLine($"代入：设施 {s.Facilities}，Pro {s.Pro}，PA {s.Pa} → pBr = {F2(g.PBr)}%，精英直通 = {(g.EliteBypass ? "是" : "否")}。突破只临时抬高当月目标，不改档位字节。", "#A7F3D0"));

                list.Add(ReportLine.Section("六、公式 ④：月经验积分与每月 CA 增长曲线"));
                list.Add(new ReportLine("1) 有效月经验分 effPts：≤18 岁取 max(xpPts, 免费青年档 FreeBandPts)（Pro≥15→100 分，Pro 6–14→80 分，Pro≤5 且 ≤17 岁→80 / 18 岁→60 分）；19–20 岁按决心概率 probY = Det/20 在青年档与 xpPts 间混合 effPts = xpPts×(1−probY) + max(xpPts, fb)×probY；≥21 岁直接用 xpPts。"));
                if (s.Age >= 19 && s.Age < 21)
                    list.Add(new ReportLine($"当前年龄 {s.Age} 岁适用 19–20 岁混合规则：probY = Det/20 = {F2(g.Prob19to20)}，混合后本月有效经验分 {F1(g.XpPoints)}（未突破/触顶前口径见曲线）。", "#93C5FD"));
                list.Add(new ReportLine("2) 积分→月增长曲线（分段线性插值）：21 岁基准成人曲线锚点 (0,0) (20,0.28) (40,0.30) (60,0.32) (80,0.42) (99,0.85) (100,1.62) (125,1.80) (150,1.80) (200,1.85)——100 分为 Band 4 跃迁线；U18 曲线 (0,1.26) (80,1.26) (99,1.30) (100,1.56) (125,2.72) (150,2.76) (200,2.78)。"));
                list.Add(new ReportLine("3) 年龄速度系数：18 岁 1.05、19 岁 0.65、20 岁 0.92、21 岁 1.00、22 岁 0.88、23 岁 0.78、24 岁 0.72、25 岁 0.58、26 岁 0.45、27 岁 0.26、28 岁 0.09、30 岁 0.03、≥31 岁为 0（U18 另有单独年龄系数）。"));
                list.Add(new ReportLine("4) 修正乘区："));
                list.Add(new ReportLine("  · 潜力空间 headroom = clamp(((PA − CA) / 60)^0.4, 0.12, 1.0)"));
                list.Add(new ReportLine("  · 职业乘区 ProMult：Pro≤5 → 0.70，5→11 从 0.70 线性升至 1.00，11→14 从 1.00 升至 1.15，14–20 → 1.15"));
                list.Add(new ReportLine("  · 雄心乘区 AmbMult：1 → 0.65，10 → 1.00，18–20 → 1.48（分段线性）"));
                list.Add(new ReportLine("  · 档位微调 tm = 0.94 + 0.012 × tier（未定档 tier 按 3 处理 → 0.976）"));
                list.Add(new ReportLine($"总公式：月基础增量 g = 曲线(effPts) × 年龄系数 × headroom × ProMult × AmbMult × tm。当前 CA {s.Ca} 下 headroom = {F2(g.Headroom)}，ProMult = {F2(g.ProMultVal)}，AmbMult = {F2(g.AmbMultVal)}，tm = {F2(g.Tm)} → 本月基础 g ≈ {F2(g.BaseMonthlyNow)} CA/月（触顶前、未计突破额外量）", "#A7F3D0"));
                list.Add(new ReportLine("5) 逐月模拟 24 次（年龄每月 +1/12）：未到有效顶时 gain = min(g, effCap − c)，若 pBr>0 且 gain 正常再额外加 min(g×pBr×0.82, (PA−effCap)×0.5)；到顶后仅按精英直通或月突破加 min(g×pBr×0.82, PA−c)；28 岁以上且经验 <60 分有衰退扣减（−0.05/−0.12 每月）；CA 不低于初始 CA。"));
                list.Add(new ReportLine("6) 评级阈值（按 24 个月预期净增 d24）：S ≥ 30（爆发），A ≥ 20（高速），B ≥ 12（稳健），C ≥ 5（缓慢），D ≥ 1.5（微增），E < 1.5（封顶）。"));

                list.Add(ReportLine.Section("七、不同比赛经验情景对比（同一模型实时计算）"));
                list.Add(new ReportLine("月经验情景                 | 12 月后 CA (增量)      | 24 月后 CA (增量)        | 2 年评级", "#9CA3AF", 11));
                foreach (var (pts, label) in new[] { (0.0, "0 分 · 几乎无比赛"), (60.0, "60 分 · 低量正式比赛"), (100.0, "100 分 · Band 4 跃迁线"), (125.0, "125 分 · 接近满收益") })
                {
                    var r = GrowthModel.EstimateWithXp(s.GrowthInput, pts);
                    if (r == null) continue;
                    string mark = Math.Abs(r.XpPoints - g.XpPoints) < 0.05 ? "  ← 当前" : "";
                    string line = $"{label,-14}  |  {F1(r.Ca12),6} (+{F1(r.D12),4})      |  {F1(r.Ca24),6} (+{F1(r.D24),5})       |  {r.Grade} · {Logic.GradeLabel(r.Grade)}{mark}";
                    list.Add(new ReportLine(line, Logic.GradeColorHex(r.Grade), 12));
                }
                list.Add(ReportLine.Muted("注：模型不预测随机掉 CA、伤病停赛与性格事件重掷；校准参考：CA57/PA166 第 5 档在 100/125 分情景下 12 月实测约 97.2 / 模型约 95.9。"));
            }

            // Attribute score section
            list.Add(ReportLine.Section("八、属性打分公式与 23 项明细（权重表 v20261225）"));
            if (s.IsGk)
            {
                list.Add(new ReportLine("门将不打分：权重表原文“门将不打分”，且未收录反应、手控球、出击等门将专属属性权重。", "#9CA3AF"));
            }
            else
            {
                list.Add(new ReportLine($"总分 {F1(s.Score)} / {AttributeScore.MaxScore:0.0} 分   →   强度参考级别：{ScoreLevelLabel(s.Score)}", "#C4B5FD", 14));
                list.Add(new ReportLine("分段线性插值公式（属性值 v 取 1–20 显示值，v=1 得 0 分，5 段区间 [1,4] [4,8] [8,12] [12,16] [16,20]）："));
                list.Add(new ReportLine("  score(a, v) = Σ_{i=1..5} max(0, min(v, hiᵢ) − loᵢ) × (w[a][i] / (hiᵢ − loᵢ)) ；总分 = 23 项 score 求和。", "#D1D5DB"));
                list.Add(new ReportLine("强度等级参考线：英超争冠 300 · 英冠争冠 290 · 英甲争冠 275 · 英乙争冠 260 · 全国联赛争冠 250 · 南北联赛争冠 240。参考球星：哈兰德 334 · 哈基米 318 · 罗德里 310 · 凯恩 309 · 范戴克 305 · 登贝莱 304 · 亚马尔 301 · B费 299。"));
                list.Add(ReportLine.Muted("下面按单项得分贡献从高到低列出（含当前所处插值段与段内权重斜率，便于验算公式）："));
                var order = new List<int>();
                for (int a = 0; a < 23; a++) order.Add(a);
                order.Sort((x, y) =>
                {
                    int c = AttributeScore.ItemScore(y, s.Sa[y]).CompareTo(AttributeScore.ItemScore(x, s.Sa[x]));
                    return c != 0 ? c : s.Sa[y].CompareTo(s.Sa[x]);
                });
                list.Add(new ReportLine("排名  属性 [档]      数值   得分 / 满  |  当前段插值参数（可核对公式）", "#9CA3AF", 11));
                int rank = 0;
                foreach (int a in order)
                {
                    rank++;
                    int v = Math.Max(1, Math.Min(20, s.Sa[a]));
                    double sc = AttributeScore.ItemScore(a, v), mx = AttributeScore.ItemMax(a);
                    int bi = AttributeScore.BandIndex(v);
                    int lo = new[] { 1, 4, 8, 12, 16 }[bi], hi = new[] { 4, 8, 12, 16, 20 }[bi];
                    double slope = AttributeScore.Weights[a][bi] / (hi - lo);
                    string seg = $"段 {lo}–{hi}，斜率 w/(hi−lo) = {AttributeScore.Weights[a][bi]}÷{hi - lo} = {slope.ToString("0.000", IC)}";
                    string line = $"{rank,2}. {AttributeScore.Labels[a]} [{AttributeScore.Tiers[a]}]   {v,2}/20   {F1(sc),5} / {F1(mx),4}  |  {seg}";
                    list.Add(new ReportLine(line, "#E5E7EB", 12));
                }
                list.Add(ReportLine.Muted("另有 11 项权重为 0：团队合作、传球、盯人、技术、防守站位、无球跑动、勇敢、侵略性、才华、抢断、传中；领导力、体质、点球、角球等不计分。弱势脚取左右脚较低值，抗压取隐藏 Pressure。"));
            }

            // Position proficiency quick view
            if (s.Pos != null && s.Pos.Length >= 15)
            {
                list.Add(ReportLine.Section("九、位置熟练度（1–20，≥15 的自然/擅长位置）"));
                var good = new List<string>();
                for (int i = 0; i < 15; i++) if (s.Pos[i] >= 15) good.Add($"{PosCodes[i]} {s.Pos[i]}");
                list.Add(new ReportLine(good.Count > 0 ? string.Join("   ·   ", good) : "无 ≥15 的位置", "#A7F3D0"));
                var all = new List<string>();
                for (int i = 0; i < 15; i++) all.Add($"{PosCodes[i]}:{s.Pos[i]}");
                list.Add(new ReportLine(string.Join("  ", all), "#9CA3AF", 11));
            }
            return list;
        }
    }
}
