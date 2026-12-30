// Optional bridge to FM27-TierViewer's parsed cache (work/latest.json).
// Pure C# (only System.Text.Json) so it is unit-testable offline.
// Live memory supplies CA/PA/tier/character/attributes; this cache supplies:
//   - exact age (matched via 2-stage attribute/position fingerprint, 99.8% exact on live test)
//   - club training facilities and season match-experience monthly XP (for own squad)
// If the file is missing or unreadable, everything falls back to config values cleanly.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FM27GrowthOverlay
{
    public sealed class CachePlayer
    {
        public long Uid;
        public string Name = "", ClubName = "";
        public int Age, Cu, Pro, Amb, Tier;
        public int[] Sa, Posq;
        // Season stats (only present for managed club): st, sb, min, pm, nc
        public int St, Sb, Min, Pm, Nc;
        public bool HasSs;
    }

    public sealed class SaveCache
    {
        public int DefaultTrainingFacilities;
        public readonly Dictionary<int, int> ClubFacilities = new();
        public bool HasXpCtx;
        public double XpLevel, XpAvgCa, XpOppRep, XpW, XpL, XpN, XpMonths;
        public DateTime LoadedUtc;
        public string SourcePath = "";

        readonly Dictionary<string, CachePlayer> _exact = new();
        readonly Dictionary<string, List<CachePlayer>> _broad = new();

        static string SaKey(int[] sa)
        {
            var sb = new StringBuilder(70);
            for (int i = 0; i < 23; i++) { sb.Append(sa[i]).Append(','); }
            return sb.ToString();
        }

        static string ExactKey(int ca, int pa, int pro, int amb, int[] sa) =>
            ca + ":" + pa + ":" + pro + ":" + amb + ":" + SaKey(sa);

        static string BroadKey(int pa, int pro, int tier) =>
            pa.ToString(CultureInfo.InvariantCulture) + ":" + pro + ":" + tier;

        public static SaveCache LoadFromFile(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            return FromJson(doc.RootElement, path);
        }

        public static SaveCache FromJson(JsonElement root, string path = "")
        {
            var c = new SaveCache { SourcePath = path, LoadedUtc = DateTime.UtcNow };
            if (root.TryGetProperty("training_facilities", out var tf) && tf.ValueKind == JsonValueKind.Number)
                c.DefaultTrainingFacilities = tf.GetInt32();
            if (root.TryGetProperty("facilities", out var facObj) && facObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in facObj.EnumerateObject())
                    if (int.TryParse(kv.Name, out int cid) && kv.Value.ValueKind == JsonValueKind.Number)
                        c.ClubFacilities[cid] = kv.Value.GetInt32();
            }
            if (root.TryGetProperty("xp_ctx", out var xp) && xp.ValueKind == JsonValueKind.Object)
            {
                c.HasXpCtx = true;
                c.XpLevel = GetNum(xp, "level", 1);
                c.XpAvgCa = GetNum(xp, "avg_ca", 100);
                c.XpOppRep = GetNum(xp, "opp_rep", 5000);
                c.XpW = GetNum(xp, "w", 0);
                c.XpL = GetNum(xp, "l", 0);
                c.XpN = GetNum(xp, "n", 0);
                c.XpMonths = GetNum(xp, "months", 1);
            }
            if (root.TryGetProperty("players", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (!el.TryGetProperty("sa", out var saEl) || saEl.ValueKind != JsonValueKind.Array) continue;
                    var sa = ReadInts(saEl, 23);
                    int pa = (int)GetNum(el, "pa", 0);
                    if (sa == null || pa <= 0) continue;
                    var cp = new CachePlayer
                    {
                        Uid = (long)GetNum(el, "u", 0),
                        Name = el.TryGetProperty("n", out var nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? "") : "",
                        ClubName = el.TryGetProperty("c", out var cEl) && cEl.ValueKind == JsonValueKind.String ? (cEl.GetString() ?? "") : "",
                        Age = (int)GetNum(el, "a", 0),
                        Cu = (int)GetNum(el, "cu", 0),
                        Pro = (int)GetNum(el, "pro", 0),
                        Amb = (int)GetNum(el, "amb", 0),
                        Tier = (int)GetNum(el, "t", 0),
                        Sa = sa,
                    };
                    if (el.TryGetProperty("posq", out var pqEl) && pqEl.ValueKind == JsonValueKind.Array)
                        cp.Posq = ReadInts(pqEl, 15);
                    if (el.TryGetProperty("ss", out var ssEl) && ssEl.ValueKind == JsonValueKind.Object)
                    {
                        cp.HasSs = true;
                        cp.St = (int)GetNum(ssEl, "st", 0);
                        cp.Sb = (int)GetNum(ssEl, "sb", 0);
                        cp.Min = (int)GetNum(ssEl, "min", 0);
                        cp.Pm = (int)GetNum(ssEl, "pm", 0);
                        cp.Nc = (int)GetNum(ssEl, "nc", 0);
                    }
                    c._exact[ExactKey((int)GetNum(el, "ca", 0), pa, cp.Pro, cp.Amb, sa)] = cp;
                    string bk = BroadKey(pa, cp.Pro, cp.Tier);
                    if (!c._broad.TryGetValue(bk, out var list)) { list = new List<CachePlayer>(); c._broad[bk] = list; }
                    list.Add(cp);
                }
            }
            return c;
        }

        static double GetNum(JsonElement el, string name, double def)
        {
            if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number) return v.GetDouble();
            return def;
        }

        static int[] ReadInts(JsonElement arr, int count)
        {
            if (arr.GetArrayLength() < count) return null;
            var r = new int[count];
            int i = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (i >= count) break;
                r[i++] = item.ValueKind == JsonValueKind.Number ? item.GetInt32() : 0;
            }
            return r;
        }

        // Two-stage fingerprint match (validated on 75,321 live/save pairs: 100% coverage, 99.77% exact age).
        public bool TryMatchPlayer(int ca, int pa, int pro, int amb, int tier, int[] sa, int[] pos, out CachePlayer best)
        {
            best = null;
            if (pa <= 0 || sa == null || sa.Length < 23) return false;
            if (_exact.TryGetValue(ExactKey(ca, pa, pro, amb, sa), out best)) return true;

            if (pos == null || pos.Length < 15) return false;
            if (!_broad.TryGetValue(BroadKey(pa, pro, tier), out var cands)) return false;
            int bestScore = int.MaxValue;
            foreach (var cd in cands)
            {
                if (cd.Posq == null || cd.Posq.Length < 15) continue;
                int l1 = 0;
                for (int i = 0; i < 23; i++) l1 += Math.Abs(sa[i] - cd.Sa[i]);
                if (l1 > 28) continue;
                int posm = 0;
                for (int i = 0; i < 15; i++) if (pos[i] == cd.Posq[i]) posm++;
                if (posm < 12) continue;
                int score = l1 + (15 - posm) * 4;
                if (score < bestScore) { bestScore = score; best = cd; }
            }
            return best != null;
        }

        public int FacilitiesFor(int clubUid, int fallback)
        {
            if (clubUid != 0 && ClubFacilities.TryGetValue(clubUid, out int tf)) return tf;
            if (DefaultTrainingFacilities > 0) return DefaultTrainingFacilities;
            return fallback;
        }

        // Mirrors xpEstimate(p, ctx).monthly in web/index.html.
        // Returns null when no season match data exists for this player (caller uses scenario XP).
        public double? MonthlyXp(CachePlayer cp)
        {
            if (!HasXpCtx || cp == null || !cp.HasSs || cp.Min <= 0) return null;
            int apps = cp.St + cp.Sb;
            if (apps <= 0) return null;
            double avgMin = (double)cp.Min / apps;
            double baseSteps = apps * Math.Max(1, Math.Floor(avgMin / 5.0));
            double resultRate = XpN > 0 ? (XpW - XpL) / XpN : 0.0;
            double steps = baseSteps + resultRate * apps + cp.Pm;
            bool isNc = cp.Nc != 0;
            double lvl = isNc ? 1.0 : (XpLevel > 0 ? XpLevel : 1.0);
            double F = (Math.Floor(XpAvgCa / 10.0) + lvl + Math.Floor(XpOppRep / 500.0)) / 40.0 + 0.5;
            if (!isNc) F = Math.Max(F, 1.0);
            double r = cp.Age <= 18 ? 1.5 : cp.Age <= 20 ? 1.35 : cp.Age <= 22 ? 1.2 : 1.0;
            double xp = Math.Max(0.0, Math.Floor(F * r * steps));
            return XpMonths > 0 ? xp / XpMonths : 0.0;
        }
    }
}
