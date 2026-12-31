// Plain-language formatting of player growth and attribute-score formulas into lines for tooltip & detail window.
// All strings are kept in plain Chinese with explicit arithmetic formulas so they are easy to read and proofread.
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
        public static ReportLine Section(string title) => new ReportLine(title, "#60A5FA", 14);
        public static ReportLine Muted(string text) => new ReportLine(text, "#9CA3AF", 11);
    }

    public static class DetailReport
    {
        static readonly CultureInfo IC = CultureInfo.InvariantCulture;
        static string F1(double v) => v.ToString("0.0", IC);
        static string F2(double v) => v.ToString("0.00", IC);
        static string W(double v) => v.ToString("0.#", IC);
        static string W3(double v) => v.ToString("0.###", IC);

        static string GradeName(string grade) => Logic.GradeLabel(grade);
        static string TierPctText(double capPct) => W(capPct) + "%";

        static string RollOddsText(int[] row)
        {
            if (row == null || row.Length < 5) return "暂无";
            return row[0] + "%、" + row[1] + "%、" + row[2] + "%、" + row[3] + "%、" + row[4] + "%";
        }

        // Joins numbers with + / − so negative terms read naturally (e.g. "6 + 3 − 3 + 1").
        static string SumExpr(params int[] vals)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < vals.Length; i++)
            {
                if (i > 0) sb.Append(vals[i] < 0 ? " − " : " + ");
                sb.Append(Math.Abs(vals[i]).ToString(IC));
            }
            return sb.ToString();
        }

        // Short, friendly coaching advice in natural Chinese.
        static List<string> AdviceLines(PlayerSnapshot s, GrowthResult g)
        {
            var tips = new List<string>();
            int tf = s.Facilities;
            int pa = s.Pa;
            switch (g.Reason)
            {
                case "chars":
                    tips.Add("他的职业素养或雄心太低（不超过 3），触发了性格限制，天赋被压住了。年龄小还可以等他以后性格改善，否则别指望他涨到满 PA。");
                    break;
                case "cap":
                    tips.Add("他已经顶到了当前上限，而每月突破上限的概率太低，所以基本练不动了。" +
                             (tf < 17 && pa >= 125
                                 ? $"想突破需要更好的训练条件：他的训练设施是 {tf}（低于 17），而 PA 在 125 以上，这两样凑在一起月突破概率是 0。"
                                 : "主要靠新合同生效日的重掷升档来抬高上限。"));
                    break;
                case "will_cap":
                    tips.Add($"按现在的练法，他两年内会碰到目前上限（CA {g.HardCap}）。已经练上去的 CA 不会因为以后掉档而消失；等合同快到期或谈新合同时，升档会更有利。");
                    break;
                case "xp":
                    tips.Add($"他现在最缺的是正式比赛！模型按每月 {F1(g.XpPoints)} 分比赛经验计算（100 分是一个明显的分水岭）。建议多让他踢一线队正式比赛首发，或者租借去能踢主力的俱乐部；青年队普通比赛攒分慢很多。");
                    break;
                case "bypass":
                    tips.Add(g.EliteBypass
                        ? "他的条件非常好（设施高、职业素养高、天赋顶级），每月有 100% 概率突破档位上限，可以放心把他往满 PA 培养。"
                        : $"他虽然顶到档位上限后涨得慢，但每月还有约 {F1(g.PBr)}% 的概率突破上限，所以长期看还能慢慢往上蹭一点。");
                    break;
            }
            if (tips.Count == 0)
            {
                if (g.Grade == "S" || g.Grade == "A")
                    tips.Add("他现在的档位、年龄、性格都很出色，属于最值得保证上场时间的苗子，放心重点练。");
                else if (g.Reason == "pa")
                    tips.Add("他的 CA 已经很接近 PA 天花板了，基本练满；接下来重点是保持状态、别让他受伤下滑。");
                else
                    tips.Add("他目前没有遇到特别卡脖子的限制，按正常节奏培养即可。可以看看下面「比赛经验情景对比」，多给上场时间会更有收获。");
            }
            if (s.XpNonComp && s.Age > 18)
                tips.Add("提醒：他本赛季的比赛统计大多来自非正式赛事（比如友谊赛），这类比赛给的经验系数偏低。转成一线队正式比赛或外租踢联赛，成长速度往往能明显提一档。");
            if (tf < 17 && pa >= 125 && s.Pro > 9 && !g.EliteBypass)
                tips.Add($"额外提醒：他所在环境训练设施为 {tf}，而 PA ≥ 125；设施不到 17 时这类球员月突破概率为 0，改善训练设施是打开上限的前提。");
            if (g.XpPoints < 80 && s.Age < 28)
            {
                var g100 = GrowthModel.EstimateWithXp(s.GrowthInput, 100);
                if (g100 != null)
                    tips.Add($"如果他能保证充足的比赛（按每月 100 分经验算），成长评级能升到 {g100.Grade}（{GradeName(g100.Grade)}），2 年大约能多练 +{F1(g100.D24)} CA。");
            }
            return tips;
        }

        // Hover tooltip: short, friendly, readable at a glance.
        public static List<ReportLine> BuildTooltip(PlayerSnapshot s, string kindFocus)
        {
            var list = new List<ReportLine>();
            string who = string.IsNullOrEmpty(s.PlayerName) ? "这名球员" : s.PlayerName;
            list.Add(new ReportLine(who + "（左键点击旁边的信息标签可打开完整详情）", "#93C5FD", 13));

            var g = s.Growth;
            if (g != null)
            {
                list.Add(new ReportLine($"成长评级 {g.Grade}（{GradeName(g.Grade)}）：2 年预计 CA {F1(g.Ca24)}（比现在多 +{F1(g.D24)}），1 年预计 CA {F1(g.Ca12)}（+{F1(g.D12)}）", Logic.GradeColorHex(g.Grade), 12));
                if (s.Tier >= 1)
                    list.Add(new ReportLine($"档位上限 = PA {s.Pa} × {TierPctText(g.CapPct)}（{s.Tier} 档比例）= {g.HardCap} CA（向下取整）"));
                else
                    list.Add(new ReportLine($"他还没定档：按当前性格和设施估算，期望上限比例约 {TierPctText(g.CapPct)}，期望上限约 {g.HardCap} CA", "#D1D5DB"));

                if (g.CharBrake)
                    list.Add(new ReportLine($"性格限制：职业 {s.Pro} 或雄心 {s.Amb} 太低，额外把上限压到了 {g.CharCap.Value} CA", "#FCA5A5"));
                list.Add(new ReportLine($"综合上限取最小值：最终有效上限 = {g.EffCap} CA（距当前还差 {g.Room} CA），每月突破概率 {F2(g.PBr)}%", "#FBBF24"));
                list.Add(new ReportLine($"每月成长速度怎么算：{F1(g.XpPoints)} 分比赛经验对应基准增长，再乘上年龄、离顶距离、职业素养、雄心、档位的修正系数，本月理论速度约 {F2(g.BaseMonthlyNow)} CA/月", "#D1D5DB"));
            }
            else
            {
                list.Add(new ReportLine($"他的 PA 是一个范围值（{s.Pa}），游戏还没给出精确 PA，因此只能按档位估算，无法精确计算成长幅度。当前档位：{s.Tier} 档", "#FBBF24"));
            }

            if (!s.IsGk && s.Score >= 0)
                list.Add(new ReportLine($"属性打分：{F1(s.Score)} 分 / 满分 200 分（{AttributeScore.ScoreLevel(s.Score)}）", "#C4B5FD"));
            else if (s.IsGk)
                list.Add(new ReportLine("属性打分：门将不适用这套打分表，所以不计分。", "#9CA3AF"));

            string tvText = s.TvFromGame && s.TransferValue >= 0 ? $" · 身价 {Logic.FormatMoney(s.TransferValue)}" : "";
            list.Add(new ReportLine($"参考数值：{s.Age} 岁 · 职业素养 {s.Pro} · 雄心 {s.Amb} · 意志力 {s.Det} · 训练设施 {s.Facilities}" + (s.AtmFromGame ? $" · 俱乐部氛围 {s.Atm}" : "") + (s.RollNative ? $" · 抽签分 {s.RollNativeScore}" : "") + tvText, "#9CA3AF", 11));
            return list;
        }

        // Full window report: structure and wording follow the user's reviewed Sample A.
        public static List<ReportLine> BuildWindow(PlayerSnapshot s)
        {
            var list = new List<ReportLine>();
            var g = s.Growth;

            // 1. Conclusion
            list.Add(ReportLine.Section("一、结论"));
            if (g != null)
            {
                list.Add(new ReportLine($"成长评级 {g.Grade}（{GradeName(g.Grade)}）：2 年后预计 CA {F1(g.Ca24)}（比现在 +{F1(g.D24)}）", Logic.GradeColorHex(g.Grade), 14));
                list.Add(new ReportLine($"1 年后预计：CA {F1(g.Ca12)}（比现在 +{F1(g.D12)}）。主要限制因素：{PlainReason(g.Reason)}。", "#FBBF24"));
                list.Add(new ReportLine($"有效成长上限 = {g.EffCap} CA（目前 CA {s.Ca}，还差 {g.Room} CA 到上限；离他的 PA {s.Pa} 上限还差 {g.RoomPa} CA）"));
                list.Add(new ReportLine("评级怎么分：只看两年净涨的 CA —— 涨 30 分以上是 S（爆发），20–30 是 A（高速），12–20 是 B（稳健），5–12 是 C（缓慢），1.5–5 是 D（微增），不到 1.5 是 E（封顶）。"));
            }
            else
            {
                list.Add(new ReportLine($"他的 PA 目前是范围码（{s.Pa}），还没有精确 PA，所以无法算具体成长幅度。当前隐藏档位：{(s.Tier is >= 1 and <= 5 ? s.Tier + " 档" : "未定档")}。", "#FBBF24"));
            }

            if (g != null)
            {
                // 2. Advice
                list.Add(ReportLine.Section("二、培养建议"));
                foreach (var tip in AdviceLines(s, g))
                    list.Add(new ReportLine("· " + tip, "#FDE68A", 12));

                // 3. Caps
                list.Add(ReportLine.Section("三、成长上限"));
                list.Add(new ReportLine("球员潜力有一个隐藏的「档位」，档位决定了正常训练最多能练到 PA（潜力上限）的百分之多少：1 档 70%，2 档 75%，3 档 85%，4 档 95%，5 档 100%。"));
                list.Add(new ReportLine("档位上限公式：档位上限 = 向下取整(PA × 档位比例)。"));
                if (s.Tier >= 1)
                {
                    list.Add(new ReportLine($"代入数值：{s.Pa} × {TierPctText(g.CapPct)} = {(s.Pa * g.CapPct / 100.0).ToString("0.00", IC)} → 向下取整 = {g.HardCap} CA（他是 {s.Tier} 档）", "#A7F3D0"));
                }
                else
                {
                    list.Add(new ReportLine($"他目前「未定档」：按下方抽签分估算的期望上限比例约 {TierPctText(g.CapPct)}，期望上限 ≈ 向下取整({s.Pa} × {g.CapPct / 100.0:0.0000}) = {g.HardCap} CA（只是概率平均值，实际掷出几档就是几档）。", "#A7F3D0"));
                }

                list.Add(new ReportLine("性格限制（额外压低上限）：如果职业素养 ≤ 3 或 雄心 ≤ 3，上限会被额外压低。两者中较低的数值是 1 时压到 PA 的 70%，是 2 或 3 时压到 PA 的 80%；否则不压低。"));
                int charCapVal = g.CharCap ?? s.Pa;
                list.Add(new ReportLine($"代入：职业素养 {s.Pro}、雄心 {s.Amb} → {(g.CharBrake ? $"触发限制，性格上限 = {s.Pa} × {(g.CharCap == (int)Math.Floor(s.Pa * 0.70) ? "70%" : "80%")}，取整为 {charCapVal} CA" : "没有触发性格限制，性格上限就等于 PA")}"));
                list.Add(new ReportLine($"最终有效上限 = min(档位上限, 性格上限, PA)，也就是取这几者里最小的数 = min({g.HardCap}, {charCapVal}, {s.Pa}) = {g.EffCap} CA", "#A7F3D0"));

                // Tier roll formula & reroll odds (native factors read from live memory where verified)
                list.Add(new ReportLine("档位计算公式（决定会抽到哪一档）：档位本身不靠 PA 算，而是掷骰子抽的——先算「抽签分」（1–20 分），再按分数查概率表掷一次。"));
                int rs;
                if (s.RollNative)
                {
                    rs = s.RollNativeScore;
                    list.Add(new ReportLine("下面是直接从游戏内存逐项读出的抽签分因子，按原生代码的整数取整与单项夹紧规则计算：", "#93C5FD"));
                    list.Add(new ReportLine($"1. 性格基础项 = 夹在 −4～16 之间的「(职业 {s.Pro} + 雄心 {s.Amb} + 意志力 {s.Det}) ÷ 3 − 4」（整数除法向零取整）= {s.RollBasePers} 分"));
                    if (s.RollFullBranch)
                    {
                        list.Add(new ReportLine($"2. 训练设施项 = 有效设施 {s.RollEffFac} ÷ 4（夹在 0～5；含母队/关联俱乐部设施继承，不一定是本俱乐部面板值）= {s.RollFacTerm} 分"));
                        list.Add(new ReportLine($"3. 被挂牌扣分：{(s.RollListedTerm < 0 ? "他当前被挂牌出售/外租，扣 3 分" : "他当前未被挂牌，不扣分")}（{s.RollListedTerm} 分）"));
                        list.Add(new ReportLine($"4. 士气修正 = (士气 {s.Morale} − 10) ÷ 2（向零取整）= {s.RollMoraleTerm} 分"));
                        list.Add(new ReportLine($"5. 俱乐部氛围修正 = (氛围 {s.Atm} − 10) ÷ 3（向零取整）= {s.RollAtmTerm} 分"));
                        list.Add(new ReportLine($"6. 主要语言初始项（按俱乐部主要语言与球员语言熟练标记判定）：熟练 +3、掌握不佳 −3、其他 0 → 本项 {s.RollLangInit} 分"));
                        list.Add(new ReportLine($"7. 语言与关系综合项 = 初始语言 {s.RollLangInit} + 职员关系加减 {s.RollStaffRelSum} + 队内关系加减 {s.RollTeamRelSum} = {s.RollLangInit + s.RollStaffRelSum + s.RollTeamRelSum} → 夹在 −5～+5 得 {s.RollRelTerm} 分"));
                        list.Add(new ReportLine($"8. 队长/副队长加分（领导力 ≥ 9 时生效）：队长 +2、副队长 +1 → 他当前加 {s.RollCapTerm} 分"));
                        list.Add(new ReportLine($"9. 队伍状态奖励（内存条件判定）：加 {s.RollM2Term} 分"));
                        if (s.RollM2Term == 0)
                            list.Add(new ReportLine($"10. 球队状态修正（仅当第 9 项为 0 时计入；当前内部状态参数 {s.RollM3Raw} → 修正值）：{s.RollM3Term} 分"));
                        else
                            list.Add(new ReportLine($"10. 球队状态修正：因第 9 项队伍状态奖励已加 {s.RollM2Term} 分，本项不再参与，计 0 分"));
                        int sum10 = s.RollBasePers + s.RollFacTerm + s.RollListedTerm + s.RollMoraleTerm + s.RollAtmTerm
                                  + s.RollRelTerm + s.RollCapTerm + s.RollM2Term + s.RollM3Term;
                        list.Add(new ReportLine($"合计抽签分 = {SumExpr(s.RollBasePers, s.RollFacTerm, s.RollListedTerm, s.RollMoraleTerm, s.RollAtmTerm, s.RollRelTerm, s.RollCapTerm, s.RollM2Term, s.RollM3Term)} = {sum10} → 夹在 1～20 得 {rs} 分（未含下方备注的一项内部回调浮动）。", "#A7F3D0"));
                        string handNote = "注：还有一项需多层游戏内部回调才能算出的修正（普通球员为 0，占九成以上；部分球员为 −1，极少数为 −3）。如需自行精确核对，可在上方合计分 " + sum10 + " 的基础上分别加 0、−1、−3，再夹在 1～20 分之间，对照文末 1–20 分概率表。";
                        if (s.RollLangFallback)
                            handNote += "另：该球员的主要语言对象走了游戏内特殊回退路径，第 6–7 项语言/关系分可能与实际有少量偏差。";
                        list.Add(ReportLine.Muted(handNote));
                    }
                    else
                    {
                        list.Add(new ReportLine("他当前所属队伍走的是精简分支（非标准一线队分支）：抽签分只含性格基础项、被挂牌扣分与士气项，其余修正均不参与。"));
                        int sumS = s.RollBasePers + s.RollListedTerm + s.RollMoraleTerm;
                        list.Add(new ReportLine($"合计抽签分 = {SumExpr(s.RollBasePers, s.RollListedTerm, s.RollMoraleTerm)} = {sumS} → 夹在 1～20 得 {rs} 分。", "#A7F3D0"));
                    }
                }
                else
                {
                    int p0 = (s.Pro + s.Amb + s.Det) / 3 - 4;
                    int f0 = Math.Max(0, Math.Min(5, s.Facilities / 4)), m0 = (s.Morale - 10) / 2;
                    int rawI = Math.Max(1, Math.Min(20, p0 + f0 + m0));
                    rs = g.RollScore ?? rawI;
                    list.Add(new ReportLine("未读到原生队伍修正因子时按简版公式：抽签分 = 性格项 [(职业+雄心+意志力)÷3−4，夹紧 −4～16] + 设施项 [设施÷4，夹紧 0～5] + 士气项 [(士气−10)÷2]（各项先向零取整再加总，最后夹在 1–20 分）。"));
                    list.Add(new ReportLine($"代入他的数值：性格项 {p0} + 设施项 {f0} + 士气项 {m0} → 抽签分 = {rawI} 分。"));
                }
                int[] curOdds = GrowthModel.Odds[Math.Max(1, Math.Min(20, rs))];
                list.Add(new ReportLine($"档位重掷概率：按 {rs} 分的抽签分，如果重新掷一次，抽中 1、2、3、4、5 档的概率分别是 {RollOddsText(curOdds)}（20 分满抽签分时 5 档概率也只有 35%）。", "#A7F3D0"));
                list.Add(new ReportLine(s.Tier >= 1
                    ? $"他当前已定 {s.Tier} 档，平时训练不会自动换档。触发「替换式重掷」（可升可降）的时机是：新合同开始生效那天（不是签字日）、转会/交换/租借买断、换帅（全队）、训练设施变化（全队）；每月首次发展时若仍未定档也会补掷。"
                    : "「替换式重掷」（可升可降）的触发时机是：首次月度发展（档位为 0 时）、新合同开始生效那天、转会/交换/租借买断、换帅或训练设施变化（全队）。", "#D1D5DB"));
                list.Add(ReportLine.Muted("只降不升的情况：被挂牌转会/租借、擅自离队、14 天以上伤病或禁赛、事件导致性格变化——这些会重掷一次，但最后只保留「旧档位」和「新档位」中较低的那个。已经练上去的 CA 不会因为降档而扣掉。1–20 分完整概率表见文末附录。"));

                // 4. Breakthrough (user's exact simplified bullets)
                list.Add(ReportLine.Section("四、每月突破概率（突破成长上限）"));
                list.Add(new ReportLine("· 职业素养 ≤ 3：突破概率 = 0%"));
                list.Add(new ReportLine("· 同时满足 设施 ≥ 17、职业素养 ≥ 15、PA ≥ 180：突破概率 = 100%"));
                list.Add(new ReportLine("· 以上都不满足时，只要 职业素养 > 9，且「设施 ≥ 17 或 PA < 125」：突破概率 = (职业素养 − 9) ÷ 120"));
                list.Add(new ReportLine("· 其余情况：突破概率 = 0%（最常见的情况就是「设施 < 17 且 PA ≥ 125」）"));
                string pbrExpr;
                if (s.Pro <= 3) pbrExpr = "职业素养 ≤ 3，直接为 0%";
                else if (g.EliteBypass) pbrExpr = "设施、职业素养、PA 都达标（顶级直通）";
                else if (s.Pro > 9 && (s.Facilities >= 17 || s.Pa < 125)) pbrExpr = $"({s.Pro} − 9) ÷ 120 = {F2(g.PBr)}%";
                else pbrExpr = "不满足突破条件，为 0%";
                list.Add(new ReportLine($"代入他的数值（设施 {s.Facilities}、职业素养 {s.Pro}、PA {s.Pa}）：{pbrExpr} → 每月突破概率 = {F2(g.PBr)}%（突破是指 CA 可以越过档位上限往 PA 涨，档位和档位比例本身不变）。", "#A7F3D0"));

                // 5. Monthly growth formula
                list.Add(ReportLine.Section("五、成长速度"));
                list.Add(new ReportLine("核心公式：每月基础增长 = 经验基准增长 × 年龄系数 × 剩余空间系数 × 职业素养系数 × 雄心系数 × 档位微调系数", "#93C5FD"));
                string xpSrcShort = s.XpFromNative ? "本赛季实时出场统计折算" : (s.XpFromSeason ? "本赛季出场统计折算" : "按设定值估算");
                string xpLine = Math.Abs(g.EffXpNow - g.XpPoints) > 0.05
                    ? $"设定月经验 {W3(g.XpPoints)} 分（{xpSrcShort}），因触发年龄保底规则实际按 {W3(g.EffXpNow)} 分计算"
                    : $"当前月经验为 {W3(g.EffXpNow)} 分（{xpSrcShort}）";
                string jumpNote = s.Age <= 18 ? "18 岁及以下曲线从 99 分到 100 分由 1.30 跳到 1.56" : "19 岁及以上曲线从 99 分到 100 分由 0.85 跳到 1.62";
                list.Add(new ReportLine($"1. 比赛经验基准增长：{xpLine}，代入「经验增长曲线」得基准增长 = {F2(g.XpBaseNow)} CA/月。注：100 分是关键台阶（{jumpNote}）。"));
                AddXpCalcLines(list, s, g);
                list.Add(new ReportLine($"2. 年龄系数：{s.Age} 岁对应的速度系数 = {F2(g.AgeFactorNow)}（以 21 岁的 1.00 为基准，各年龄系数见文末附录）。"));
                list.Add(new ReportLine("3. 剩余空间系数：越接近 PA 涨得越慢。公式 = 把「(PA − CA) ÷ 60」的 0.4 次方算出来，再夹在 0.12 到 1.00 之间。"));
                list.Add(new ReportLine($"   代入：(({s.Pa} − {s.Ca}) ÷ 60)^0.4 = {Math.Pow(Math.Max(0, s.Pa - s.Ca) / 60.0, 0.4).ToString("0.000", IC)} → 实际采用系数 {F2(g.Headroom)}", "#D1D5DB"));
                list.Add(new ReportLine($"4. 职业素养系数：职业素养 {s.Pro} → 系数 {F2(g.ProMultVal)}（职业素养 ≤ 5 为 0.70，到 11 升到 1.00，到 14 升到 1.15 后封顶）。"));
                list.Add(new ReportLine($"5. 雄心系数：雄心 {s.Amb} → 系数 {F2(g.AmbMultVal)}（雄心 1 为 0.65，到 10 升到 1.00，到 18 升到 1.48 后封顶）。"));
                int tierUsed = s.Tier >= 1 ? s.Tier : 3;
                list.Add(new ReportLine($"6. 档位微调系数：公式 = 0.94 + 0.012 × 档位（档位越高略快一点；未定档按 3 档算）。代入：0.94 + 0.012 × {tierUsed} = {W3(g.Tm)}"));
                list.Add(new ReportLine($"合在一起：{F2(g.XpBaseNow)} × {F2(g.AgeFactorNow)} × {F2(g.Headroom)} × {F2(g.ProMultVal)} × {F2(g.AmbMultVal)} × {W3(g.Tm)} ≈ {F2(g.BaseMonthlyNow)} CA/月（上面系数四舍五入显示，模型按未取整的精确值相乘）。注意这只是没碰到上限时的理论速度；模型把 24 个月逐月模拟一遍，到顶就截断、有突破概率再加突破增量，最后算出 1 年和 2 年的结果。", "#A7F3D0"));
                string pro19Note = (s.Age >= 19 && s.Age < 21)
                    ? $"19–20 岁享受保底经验的混合比重 = 意志力 ÷ 20（他当前意志力 {s.Det} → 比重 {F2(g.Prob19to20)}）。"
                    : "";
                if (!string.IsNullOrEmpty(pro19Note))
                    list.Add(new ReportLine(pro19Note, "#D1D5DB", 11));

                // 6. Scenarios anchored to the player's current XP
                list.Add(ReportLine.Section("六、比赛经验情景对比"));
                list.Add(new ReportLine($"下面以他当前实际采用的比赛经验（每月 {F1(g.XpPoints)} 分）为基准，对比上场时间减少、当前经验以及更高比赛强度下的成长差别（只改比赛经验，年龄、性格、设施等保持当前数值不变）："));
                double cur = g.XpPoints;
                var scen = new List<(double pts, string label)>();
                double lowPts = Math.Max(0, Math.Round(cur * 0.4 / 5.0) * 5.0);
                if (lowPts > cur - 5) lowPts = Math.Max(0, cur - 20);
                scen.Add((lowPts, "上场时间明显减少（按当前经验约四成估）"));
                scen.Add((cur, "当前采用的比赛经验"));
                if (Math.Abs(100.0 - cur) > 2 && 100.0 > lowPts + 1)
                    scen.Add((100.0, "稳定主力（跨过 100 分跳升线）"));
                double topPts = cur < 115 ? 125.0 : Math.Max(cur + 25, 150.0);
                if (topPts > cur + 2) scen.Add((topPts, topPts <= 125 ? "铁打主力 / 满负荷比赛" : "比当前再多打高强度比赛"));
                var merged = new List<(double pts, string label)>();
                foreach (var item in scen)
                {
                    bool dup = false;
                    foreach (var m in merged) if (Math.Abs(m.pts - item.pts) < 2.0) { dup = true; break; }
                    if (!dup) merged.Add(item);
                }
                merged.Sort((a, b) => a.pts.CompareTo(b.pts));
                foreach (var (pts, label) in merged)
                {
                    var r = GrowthModel.EstimateWithXp(s.GrowthInput, pts);
                    if (r == null) continue;
                    string mark = Math.Abs(r.XpPoints - cur) < 0.05 ? "  ←（当前采用这个情景）" : "";
                    list.Add(new ReportLine($"· {label}（每月 {F1(pts)} 分）：1 年后 CA {F1(r.Ca12)}（+{F1(r.D12)}），2 年后 CA {F1(r.Ca24)}（+{F1(r.D24)}），评级 {r.Grade}（{GradeName(r.Grade)}）{mark}", Logic.GradeColorHex(r.Grade), 12));
                }
            }

            // 7. Attribute score (normalized to max 200)
            list.Add(ReportLine.Section("七、属性打分"));
            if (s.IsGk)
            {
                list.Add(new ReportLine("门将不打分：这张权重表只针对场上球员，没有收录扑救、手控球、出击等门将专属属性，所以门将不计算分数。", "#9CA3AF"));
            }
            else
            {
                double rawTotal = s.RawScore >= 0 ? s.RawScore : AttributeScore.ScoreOf(s.Sa, false);
                list.Add(new ReportLine($"他的属性总分 = {F1(s.Score)} 分（归一化满分 200 分；权重表原始分 {F1(rawTotal)} ÷ 374.5 × 200 = {F1(s.Score)}）", "#C4B5FD", 14));
                list.Add(new ReportLine("参考水平（参考线也按同一比例 ×200÷374.5 折算）：160.2 分英超争冠、154.9 分英冠争冠、146.9 分英甲争冠、138.9 分英乙争冠、133.5 分全国联赛争冠、128.2 分南北联赛争冠。他目前属于：「" + AttributeScore.ScoreLevel(s.Score) + "」。", "#C4B5FD"));
                list.Add(new ReportLine("打分方法（一张 23 项属性的权重表）：每项属性被分成 1–4、4–8、8–12、12–16、16–20 五个区间（宽度分别是 3、4、4、4、4）。先按原始权重表算出原始分，再统一按 ×200÷374.5 折算到 200 分制。"));
                list.Add(new ReportLine("每个区间的「区间权重」意思是属性刚好练到区间右端点时，这一整段累计拿多少原始分，本段内每涨 1 点的原始得分 = 本段权重 ÷ 本段宽度。"));
                list.Add(new ReportLine("公式：某项属性折算后得分 = ( 前段原始权重之和 + (当前属性值 − 本段下限) × 本段原始权重 ÷ 本段宽度 ) × 200 ÷ 374.5。属性为 1 时得 0 分。", "#93C5FD"));
                list.Add(new ReportLine("下面按「这项为他贡献了多少分（折算后）」从高到低排列，方便一眼看出他的强项和短板：", "#D1D5DB"));
                var order = new List<int>();
                for (int a = 0; a < 23; a++) order.Add(a);
                order.Sort((x, y) =>
                {
                    int c = AttributeScore.ItemScore(y, s.Sa[y]).CompareTo(AttributeScore.ItemScore(x, s.Sa[x]));
                    return c != 0 ? c : s.Sa[y].CompareTo(s.Sa[x]);
                });
                int rank = 0;
                foreach (int a in order)
                {
                    rank++;
                    int v = Math.Max(1, Math.Min(20, s.Sa[a]));
                    double rawSc = AttributeScore.ItemScore(a, v), rawMx = AttributeScore.ItemMax(a);
                    double sc = AttributeScore.Normalize(rawSc), mx = AttributeScore.Normalize(rawMx);
                    int bi = AttributeScore.BandIndex(v);
                    int lo = new[] { 1, 4, 8, 12, 16 }[bi], hi = new[] { 4, 8, 12, 16, 20 }[bi];
                    double w = AttributeScore.Weights[a][bi], prev = 0;
                    for (int k = 0; k < bi; k++) prev += AttributeScore.Weights[a][k];
                    list.Add(new ReportLine($"{rank,2}. {AttributeScore.Labels[a]}（重要度 {AttributeScore.Tiers[a]} 级，当前 {v}/20）：得 {F2(sc)} 分 / 满 {F2(mx)} 分 —— 算式：( {W(prev)} + ( {v} − {lo} ) × {W(w)} ÷ {hi - lo} ) × 200 ÷ 374.5 = {F2(rawSc)} × 200 ÷ 374.5 ≈ {F2(sc)}", "#E5E7EB", 11));
                }
                list.Add(ReportLine.Muted("注：上面 23 项全部计入总分（各项折算后相加等于总分 200 分制分数），S 到 D 是权重表对各项属性的重要度分级（S 最重要：速度、爆发力、耐力；D 相对次要：意志力、决断、头球、大赛、停球）。抗压取隐藏抗压数值，弱势脚取左右脚中较低的一只；传球、技术、团队合作等其他属性不在这张打分表里，因此不计分。"));
            }

            // Appendix
            list.Add(ReportLine.Section("附：完整参数速查表（供核对模型规则）"));
            list.Add(ReportLine.Muted("19 岁及以上经验曲线（经验分 : 每月基准增长，相邻两点之间直线过渡）：0:0，20:0.28，40:0.30，60:0.32，80:0.42，99:0.85，100:1.62，125:1.80，150:1.80，200:1.85。"));
            list.Add(ReportLine.Muted("18 岁及以下经验曲线：0:1.26，60:1.26，80:1.26，99:1.30，100:1.56，125:2.72，150:2.76，200:2.78。保底月经验规则：职业素养 ≥15 保底 100 分；职业素养 6–14 保底 80 分；职业素养 ≤5 时，17 岁及以下保底 80 分、18 岁保底 60 分。19–20 岁按意志力 ÷ 20 的比重混合享受 18 岁档保底。"));
            list.Add(ReportLine.Muted("年龄系数（相邻整数年龄之间直线过渡）：15 岁 1.00，16 岁 0.92，17 岁 1.00，18 岁 1.05（以上 18 岁及以下使用），19 岁 0.65，20 岁 0.92，21 岁 1.00，22 岁 0.88，23 岁 0.78，24 岁 0.72，25 岁 0.58，26 岁 0.45，27 岁 0.26，28 岁 0.09，30 岁 0.03，31 岁起为 0（19 岁起使用）。"));
            list.Add(ReportLine.Muted("档位抽签分完整概率表（格式为「抽签分: 1档/2档/3档/4档/5档概率%」，模型用 1–20 整数分查表）："));
            for (int start = 1; start <= 20; start += 5)
            {
                var parts = new List<string>();
                for (int sc = start; sc < Math.Min(21, start + 5); sc++)
                {
                    var row = GrowthModel.Odds[sc];
                    parts.Add($"{sc}分: {row[0]}/{row[1]}/{row[2]}/{row[3]}/{row[4]}");
                }
                list.Add(ReportLine.Muted("   " + string.Join("，", parts)));
            }
            list.Add(ReportLine.Muted("逐月模拟补充规则：规则 1，未到有效上限时，本月涨幅 = 小者(本月理论增长, 有效上限 − 当前CA)；若当月正常涨幅达到理论值的 85% 以上、突破概率 > 0 且有效上限低于 PA，再额外加 小者(本月理论增长 × 月突破概率 × 0.82, (PA − 有效上限) × 0.5)。规则 2，已到有效上限时：符合顶级直通条件的每月按 小者(本月理论增长, PA − 当前CA) 继续涨；否则只有突破概率 > 0 时才按 小者(本月理论增长 × 月突破概率 × 0.82, PA − 当前CA) 涨，其余情况本月涨 0。规则 3，28 岁以上且月经验低于 60 分时，若本月涨幅不超过 0.05（或年龄 31 岁以上），本月改按衰退 −0.05（31 岁后 −0.12）计算。规则 4，模拟中 CA 任何时候都不会低于当前初始 CA。"));
            return list;
        }

        // Full numeric substitution of the monthly match-experience formula (uses the exact intermediate values
        // computed alongside XpPoints in Memory.ComputeNativeMonthlyXp / BuildCacheXpDetail).
        static void AddXpCalcLines(List<ReportLine> list, PlayerSnapshot s, GrowthResult g)
        {
            var x = s.XpCalc;
            if (x == null || x.Mode == "estimate" || x.Apps <= 0)
            {
                list.Add(new ReportLine($"   比赛经验计算过程：当前未读到有效的本赛季出场统计，直接按设定月经验 {W3(s.XpPoints)} 分代入经验增长曲线。", "#D1D5DB", 11));
                return;
            }
            list.Add(new ReportLine("   月比赛经验计算过程（代入当前实际数值；模型按未取整精确值连乘，下列小数四舍五入显示）：", "#93C5FD", 11));
            list.Add(new ReportLine($"   ① 出场次数 = 首发 {x.St} + 替补 {x.Sb} = {x.Apps} 场；场均出场分钟 = {x.Min} ÷ {x.Apps} = {F1(x.AvgMin)} 分钟", "#D1D5DB", 11));
            list.Add(new ReportLine($"   ② 基础步骤分 = 出场 {x.Apps} × max(1, 向下取整(场均分钟 {F1(x.AvgMin)} ÷ 5)) = {x.Apps} × {W(x.FloorMin5)} = {W(x.BaseSteps)}", "#D1D5DB", 11));
            if (x.HasResultRate)
                list.Add(new ReportLine($"   ③ 赛果修正率 = (胜 {W(x.XpW)} − 负 {W(x.XpL)}) ÷ 赛果场数 {W(x.XpN)} = {W3(x.ResultRate)}；总步骤分 = {W(x.BaseSteps)} + ({W3(x.ResultRate)} × {x.Apps}) + 全场最佳 {x.Pm} = {F2(x.Steps)}", "#D1D5DB", 11));
            else
                list.Add(new ReportLine($"   ③ 赛果修正率 = 0（未计入胜负场修正）；总步骤分 = {W(x.BaseSteps)} + 0 + 全场最佳 {x.Pm} = {F2(x.Steps)}", "#D1D5DB", 11));
            string lvlText = x.Nc != 0 ? "1（非正式比赛固定取 1）" : W(x.Lvl);
            string fTail = x.Nc != 0 ? $"（非正式比赛直接取 F = {W3(x.F)}）" : (x.F0 < 1.0 ? $"（不足 1 按 1 保底，取 F = {W3(x.F)}）" : $"（不低于 1，取 F = {W3(x.F)}）");
            list.Add(new ReportLine($"   ④ 联赛强度系数 F = (向下取整(平均能力 {W(x.AvgCa)} ÷ 10) + 等级参数 {lvlText} + 向下取整(对手声望 {W(x.OppRep)} ÷ 500)) ÷ 40 + 0.5 = {W3(x.F0)} {fTail}", "#D1D5DB", 11));
            list.Add(new ReportLine($"   ⑤ 年龄经验系数 r = {F2(x.R)}（{x.Age} 岁对应：≤18 岁 1.5、19–20 岁 1.35、21–22 岁 1.2、23 岁及以上 1.0）", "#D1D5DB", 11));
            list.Add(new ReportLine($"   ⑥ 本赛季原始经验分 = max(0, 向下取整({W3(x.F)} × {F2(x.R)} × {F2(x.Steps)})) = {W(x.RawXp)} 分", "#D1D5DB", 11));
            string mSrc = x.MonthsFromGameDate ? "（按当前游戏日期自上赛季 7 月 1 日起天数 ÷ 30.44 计算，最低 0.5 个月）" : "（按本赛季统计月数计）";
            list.Add(new ReportLine($"   ⑦ 赛季折算月数 = {F2(x.Months)} 个月{mSrc}", "#D1D5DB", 11));
            string tail = Math.Abs(g.EffXpNow - g.XpPoints) > 0.05 ? $"，再经年龄保底后按 {W3(g.EffXpNow)} 分计算" : "";
            list.Add(new ReportLine($"   月均比赛经验 = {W(x.RawXp)} ÷ {F2(x.Months)} = {F1(x.Monthly)} 分（代入经验增长曲线后基准增长 = {F2(g.XpBaseNow)} CA/月{tail}）", "#A7F3D0", 12));
        }

        static string PlainReason(string r)
        {
            switch (r)
            {
                case "cap": return "已经顶到当前上限";
                case "will_cap": return "两年内会顶到上限";
                case "xp": return "比赛经验不足（上场时间少）";
                case "chars": return "职业素养或雄心偏低，触发了性格限制";
                case "pa": return "已经非常接近 PA 上限";
                case "bypass": return "训练设施与职业素养很好，能持续突破上限";
                default: return "各项条件比较均衡";
            }
        }
    }
}
