// Pure logic with no game/Unity dependencies, so it can be unit tested outside FM27.
// AbilityKind classification and RebuildDelayMs adapted from fm27-ability-numbers (MIT, da3gal).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FM27GrowthOverlay
{
    public enum AbilityKind { None, Current, Potential }

    public static class Logic
    {
        public static readonly string[] GradeNames =
            { "", "爆发成长", "高速成长", "稳健成长", "缓慢成长", "受限微增", "封顶停滞" };

        public static string GradeLabel(string grade)
        {
            switch (grade)
            {
                case "S": return "爆发成长";
                case "A": return "高速成长";
                case "B": return "稳健成长";
                case "C": return "缓慢成长";
                case "D": return "受限微增";
                default: return "封顶停滞";
            }
        }

        public static string ReasonLabel(string reason)
        {
            switch (reason)
            {
                case "cap": return "已触档位上限";
                case "will_cap": return "增长期内触顶";
                case "xp": return "比赛经验不足";
                case "chars": return "低职业/雄心刹车";
                case "pa": return "接近满 PA";
                case "bypass": return "高设施月突破";
                default: return "正常推进";
            }
        }

        // Colors tuned for FM27's default dark UI.
        public static string GradeColorHex(string grade)
        {
            switch (grade)
            {
                case "S": return "#34D399";
                case "A": return "#A3E635";
                case "B": return "#60A5FA";
                case "C": return "#FBBF24";
                case "D": return "#F59E0B";
                default: return "#F87171";
            }
        }

        // FM27 binds every player CA/PA star widget to a StarRange whose binding path names the ability, e.g.
        // "Person.CurrentAbilityStarRange", "report.ScoutedPotentialAbilityInfo.StarRange".
        // Role ratings use "role.CurrentAbilityStars" (ability in a role, not CA), so only "...AbilityStarRange"
        // and "...AbilityInfo" count.
        static readonly Regex s_abilityNode = new Regex(@"(current|potential)ability(starrange|info)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex s_abilityStars = new Regex(@"(current|potential)ability(stars|value)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex s_abilityAny = new Regex(@"(current|potential)ability",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static AbilityKind Classify(IEnumerable<string> nodeNamesLeafFirst)
        {
            if (nodeNamesLeafFirst == null) return AbilityKind.None;
            var names = new List<string>(nodeNamesLeafFirst);
            // 1) strictest: ...CurrentAbilityStarRange / ...CurrentAbilityInfo / ...PotentialAbilityStarRange
            foreach (var name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                var m = s_abilityNode.Match(name);
                if (m.Success)
                    return m.Groups[1].Value.Equals("current", StringComparison.OrdinalIgnoreCase) ? AbilityKind.Current : AbilityKind.Potential;
            }
            // 2) ...CurrentAbilityStars / ...CurrentAbilityValue (excluding role-ability stars, which are not player CA/PA)
            foreach (var name in names)
            {
                if (string.IsNullOrEmpty(name) || name.IndexOf("role", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var m = s_abilityStars.Match(name);
                if (m.Success)
                    return m.Groups[1].Value.Equals("current", StringComparison.OrdinalIgnoreCase) ? AbilityKind.Current : AbilityKind.Potential;
            }
            // 3) last resort: plain currentability / potentialability (custom skins sometimes bind stars straight to the ability node)
            foreach (var name in names)
            {
                if (string.IsNullOrEmpty(name) || name.IndexOf("role", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var m = s_abilityAny.Match(name);
                if (m.Success)
                    return m.Groups[1].Value.Equals("current", StringComparison.OrdinalIgnoreCase) ? AbilityKind.Current : AbilityKind.Potential;
            }
            return AbilityKind.None;
        }

        public static int RebuildDelayMs(bool stale, int indexed, int previousIndexed) =>
            indexed == 0 ? 60_000 : (stale || indexed < previousIndexed / 2 ? 600_000 : 1_800_000);

        public static string[] SplitClasses(string classes) =>
            (classes ?? "").Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);

        static string F1(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

        // Star label next to CA: compact "83·5档" so it fits narrow table columns (no-wrap + overflow visible)
        public static string FormatCaStar(int ca, int tier) =>
            ca.ToString(CultureInfo.InvariantCulture) + "·" + (tier is >= 1 and <= 5 ? tier + "档" : "未定");

        // Star label next to PA: "顶116 · A" (effCap capped by hard/char cap, grade by 24m gain)
        public static string FormatPaStar(GrowthResult g, int tier)
        {
            if (g == null) return tier is >= 1 and <= 5 ? "档" + tier : null;
            return "顶" + g.EffCap.ToString(CultureInfo.InvariantCulture) + " · " + g.Grade;
        }

        // Compact market value in GBP (FM style: £4.5M / £850K / £900).
        public static string FormatMoney(long value)
        {
            if (value < 0) return "";
            var ic = CultureInfo.InvariantCulture;
            if (value >= 1_000_000)
            {
                double m = value / 1_000_000.0;
                string txt = m >= 100 ? m.ToString("0", ic) : m.ToString("0.##", ic);
                return "£" + txt + "M";
            }
            if (value >= 10_000)
            {
                double k = value / 1_000.0;
                string txt = k >= 100 ? k.ToString("0", ic) : k.ToString("0.#", ic);
                return "£" + txt + "K";
            }
            return "£" + value.ToString(ic);
        }

        public static string FormatMoneyFull(long value) =>
            value < 0 ? "" : "£" + value.ToString("N0", CultureInfo.InvariantCulture);

        // Header / hover popup text:
        // "CA 83 · PA 146 | 5档 顶146 | 成长S·爆发 2年+48.5 | 打分 212.5 | 身价 £4.5M"
        public static string FormatHeader(int ca, int pa, int tier, double score, GrowthResult g, bool showScore, long transferValue = -1)
        {
            var ic = CultureInfo.InvariantCulture;
            string paTxt = pa > 0 ? pa.ToString(ic) : "范围码";
            var parts = new List<string> { $"CA {ca} · PA {paTxt}" };
            if (tier is >= 1 and <= 5) parts.Add(g != null ? $"{tier}档·顶{g.EffCap}" : $"{tier}档");
            else parts.Add("未定档");
            if (g != null)
                parts.Add($"成长{g.Grade}({GradeLabel(g.Grade)}) 2年+{F1(g.D24)}");
            if (showScore && score >= 0)
                parts.Add($"打分 {F1(score)}");
            if (transferValue >= 0)
                parts.Add($"身价 {FormatMoney(transferValue)}");
            return string.Join("  |  ", parts);
        }
    }
}
