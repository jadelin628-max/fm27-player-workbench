using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using FM27GrowthOverlay;

static class Program
{
    static int _failures;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static void Check(bool ok, string msg)
    {
        if (!ok)
        {
            _failures++;
            if (_failures <= 25) Console.WriteLine("FAIL: " + msg);
        }
    }

    static double N(JsonElement el, string name) => el.GetProperty(name).GetDouble();

    public static int Main(string[] args)
    {
        string dir = AppContext.BaseDirectory;
        string vecPath = Path.Combine(dir, "test_vectors.json");
        if (!File.Exists(vecPath)) vecPath = Path.Combine(Directory.GetCurrentDirectory(), "plugin", "tests", "test_vectors.json");
        if (!File.Exists(vecPath)) vecPath = args.Length > 0 ? args[0] : "test_vectors.json";
        using var doc = JsonDocument.Parse(File.ReadAllBytes(vecPath));
        var root = doc.RootElement;

        // 1. GrowthModel parity with growth_model.py (300 diverse cases)
        int nGrowth = 0;
        foreach (var c in root.GetProperty("growth").EnumerateArray())
        {
            var inp = c.GetProperty("in");
            double xp = N(c, "xp");
            var o = c.GetProperty("out");
            var r = GrowthModel.Estimate(new GrowthInput
            {
                Ca = (int)N(inp, "ca"), Pa = (int)N(inp, "pa"), Tier = (int)N(inp, "t"),
                Age = (int)N(inp, "a"), Pro = (int)N(inp, "pro"), Amb = (int)N(inp, "amb"),
                Det = (int)N(inp, "det"), Morale = (int)N(inp, "mor"), Facilities = (int)N(inp, "fac"),
                XpPoints = xp,
            });
            Check(r != null, "growth returned null");
            if (r == null) continue;
            nGrowth++;
            string label = $"ca={N(inp, "ca")} pa={N(inp, "pa")} t={N(inp, "t")} a={N(inp, "a")} xp={xp}";
            Check(r.Grade == o.GetProperty("grade").GetString(), $"grade mismatch {r.Grade} vs {o.GetProperty("grade").GetString()} ({label})");
            Check(r.Reason == o.GetProperty("reason").GetString(), $"reason mismatch {r.Reason} vs {o.GetProperty("reason").GetString()} ({label})");
            Check(r.HardCap == (int)N(o, "hardCap"), $"hardCap {r.HardCap} vs {N(o, "hardCap")} ({label})");
            Check(r.EffCap == (int)N(o, "effCap"), $"effCap {r.EffCap} vs {N(o, "effCap")} ({label})");
            Check(Math.Abs(r.D12 - N(o, "d12")) < 0.051, $"d12 {r.D12} vs {N(o, "d12")} ({label})");
            Check(Math.Abs(r.D24 - N(o, "d24")) < 0.051, $"d24 {r.D24} vs {N(o, "d24")} ({label})");
            Check(Math.Abs(r.Ca24 - N(o, "ca24")) < 0.051, $"ca24 {r.Ca24} vs {N(o, "ca24")} ({label})");
            Check(Math.Abs(r.PBr - N(o, "pBr")) < 0.011, $"pBr {r.PBr} vs {N(o, "pBr")} ({label})");
        }
        Console.WriteLine($"Growth parity: {nGrowth} cases checked.");

        // 2. AttributeScore parity with SCORE_ATTRS reference
        int nScore = 0;
        foreach (var sc in root.GetProperty("scores").EnumerateArray())
        {
            var saEl = sc.GetProperty("sa");
            var sa = new int[saEl.GetArrayLength()];
            int i = 0;
            foreach (var v in saEl.EnumerateArray()) sa[i++] = v.GetInt32();
            bool isGk = sc.GetProperty("gk").GetBoolean() || sc.GetProperty("posq0").GetInt32() >= 15;
            double got = AttributeScore.ScoreOf(sa, isGk);
            double exp = N(sc, "expectedScore");
            Check(Math.Abs(got - exp) < 1e-6, $"score mismatch {got} vs {exp} gk={isGk}");
            nScore++;
        }
        Console.WriteLine($"AttributeScore parity: {nScore} cases checked.");

        // 3. SaveCache: synthetic JSON match + monthly XP parity
        var xpCtx = root.GetProperty("xpCtx");
        var firstSa = root.GetProperty("scores")[0].GetProperty("sa");
        string saJson = firstSa.GetRawText();
        string posJson = "[20,15,12,10,8,5,10,11,9,6,7,5,4,8,9]";
        string posqMatchJson = posJson;
        string synth = "{" +
            "\"training_facilities\":8," +
            "\"facilities\":{\"712\":8,\"99\":17}," +
            "\"xp_ctx\":" + xpCtx.GetRawText() + "," +
            "\"players\":[" +
              "{\"u\":1001,\"a\":19,\"cu\":712,\"ca\":83,\"pa\":146,\"pro\":16,\"amb\":19,\"t\":5,\"sa\":" + saJson + ",\"posq\":" + posqMatchJson + ",\"ss\":{\"st\":2,\"sb\":14,\"min\":548,\"pm\":0,\"nc\":1}}" +
            "]}";
        using var sdoc = JsonDocument.Parse(synth);
        var cache = SaveCache.FromJson(sdoc.RootElement);
        var saVals = new int[23];
        int k = 0; foreach (var v in firstSa.EnumerateArray()) saVals[k++] = v.GetInt32();
        var posVals = new int[] { 20, 15, 12, 10, 8, 5, 10, 11, 9, 6, 7, 5, 4, 8, 9 };
        Check(cache.TryMatchPlayer(83, 146, 16, 19, 5, saVals, posVals, out var cp) && cp.Uid == 1001, "exact cache match failed");
        // Fuzzy stage-2 match: perturb a few attributes slightly, keep posq close
        var pert = (int[])saVals.Clone();
        pert[10] += 2; pert[11] -= 1; pert[16] += 1;
        Check(cache.TryMatchPlayer(83, 146, 16, 19, 5, pert, posVals, out var cp2) && cp2.Uid == 1001, "stage-2 cache match failed");
        Check(cache.FacilitiesFor(712, 99) == 8 && cache.FacilitiesFor(99, 99) == 17, "club facilities lookup failed");

        // Monthly XP parity on real own-club rows (passed via test vectors' ss)
        int nXp = 0;
        foreach (var x in root.GetProperty("xpCases").EnumerateArray())
        {
            string sj = "{\"training_facilities\":8,\"xp_ctx\":" + xpCtx.GetRawText() +
                ",\"players\":[{\"u\":1,\"a\":" + x.GetProperty("age").GetInt32() + ",\"ca\":80,\"pa\":150,\"pro\":10,\"amb\":10,\"t\":3,\"sa\":" + saJson +
                ",\"posq\":" + posJson + ",\"ss\":{\"st\":" + x.GetProperty("st").GetInt32() + ",\"sb\":" + x.GetProperty("sb").GetInt32() +
                ",\"min\":" + x.GetProperty("min").GetInt32() + ",\"pm\":" + x.GetProperty("pm").GetInt32() +
                ",\"nc\":" + x.GetProperty("nc").GetInt32() + "}}]}";
            using var sdoc2 = JsonDocument.Parse(sj);
            var cc = SaveCache.FromJson(sdoc2.RootElement);
            cc.TryMatchPlayer(80, 150, 10, 10, 3, saVals, posVals, out var cpX);
            double? m = cc.MonthlyXp(cpX);
            double expM = N(x, "expectedMonthly");
            Check(m.HasValue && Math.Abs(m.Value - expM) < 1e-6, $"monthly XP mismatch {m} vs {expM}");
            nXp++;
        }
        Console.WriteLine($"SaveCache / MonthlyXp parity: {nXp} cases checked.");

        // 4. Logic helpers & formatting
        Check(Logic.Classify(new[] { "minvalue", "Person.CurrentAbilityStarRange" }) == AbilityKind.Current, "classify CA failed");
        Check(Logic.Classify(new[] { "maxvalue", "ScoutedPotentialAbilityInfo.StarRange" }) == AbilityKind.Potential, "classify PA failed");
        Check(Logic.Classify(new[] { "role.CurrentAbilityStars" }) == AbilityKind.None, "role stars must not classify as CA");
        var anchorG = GrowthModel.Estimate(new GrowthInput { Ca = 57, Pa = 166, Tier = 5, Age = 17, Pro = 13, Amb = 11, Det = 12, Morale = 12, Facilities = 18, XpPoints = 125 });
        Check(anchorG != null && anchorG.Ca12 > 92 && anchorG.Ca12 < 99 && anchorG.D24 > 55 && anchorG.D24 < 66, "5-year anchor curve out of expected range: " + (anchorG == null ? "null" : $"{anchorG.Ca12}/{anchorG.Ca24}"));
        Console.WriteLine($"Anchor 5-tier: CA12={anchorG.Ca12.ToString("0.0", Inv)} (target 97.2), CA24={anchorG.Ca24.ToString("0.0", Inv)} (target 118.1), D24={anchorG.D24}");
        string hdr = Logic.FormatHeader(83, 146, 5, 212.5, anchorG, true);
        Console.WriteLine("Sample header: " + hdr);
        Check(Logic.FormatPaStar(anchorG, 5).StartsWith("顶"), "FormatPaStar format unexpected");
        Check(Logic.Classify(new[] { "ca", "binding.CurrentAbilityValue" }) == AbilityKind.Current, "classify tier2 CA failed");
        Check(Logic.Classify(new[] { "ca", "skin.customPotentialAbilityWidget" }) == AbilityKind.Potential, "classify tier3 PA failed");
        Check(Logic.Classify(new[] { "x", "role.CurrentAbilityValue" }) == AbilityKind.None, "role value must not classify");
        var sameXp = GrowthModel.EstimateWithXp(anchorG == null ? null : new GrowthInput { Ca = 57, Pa = 166, Tier = 5, Age = 17, Pro = 13, Amb = 11, Det = 12, Morale = 12, Facilities = 18, XpPoints = 125 }, 125);
        Check(sameXp != null && Math.Abs(sameXp.D24 - anchorG.D24) < 1e-9 && sameXp.Grade == anchorG.Grade && sameXp.CapPct > 0, "EstimateWithXp parity failed");
        var moreXp = GrowthModel.EstimateWithXp(new GrowthInput { Ca = 57, Pa = 166, Tier = 5, Age = 17, Pro = 13, Amb = 11, Det = 12, Morale = 12, Facilities = 18, XpPoints = 60 }, 125);
        Check(moreXp.D24 > GrowthModel.Estimate(new GrowthInput { Ca = 57, Pa = 166, Tier = 5, Age = 17, Pro = 13, Amb = 11, Det = 12, Morale = 12, Facilities = 18, XpPoints = 60 }).D24, "higher XP must give >= gain");
        double sumCheck = 0; for (int i = 0; i < AttributeScore.Weights.Length; i++) sumCheck += AttributeScore.ItemMax(i);
        Check(Math.Abs(sumCheck - 374.5) < 1e-6, "ItemMax sum should be 374.5, got " + sumCheck);
        Check(AttributeScore.ItemScore(0, 20) > AttributeScore.ItemScore(0, 10), "ItemScore monotonic");
        Check(Math.Abs(AttributeScore.Normalize(AttributeScore.RawMaxScore) - 200.0) < 1e-6, "Normalized max should be 200");
        Check(AttributeScore.ScoreLevel(160.2).Contains("超级") && AttributeScore.ScoreLevel(128.1).StartsWith("低于"), "Normalized ScoreLevel thresholds");
        Check(Logic.FormatCaStar(83, 5) == "83·5档" && Logic.FormatCaStar(80, 0) == "80·未定", "FormatCaStar format");
        Check(Logic.FormatMoney(4500000) == "£4.5M" && Logic.FormatMoney(850000) == "£850K" && Logic.FormatMoney(900) == "£900", "FormatMoney format");
        Check(Logic.FormatHeader(83, 146, 5, 212.5, anchorG, true, 4500000).Contains("身价 £4.5M"), "FormatHeader transfer value missing");
        Console.WriteLine("New v1.1 logic/score/detail tests passed.");

        // Optional: smoke-test loading real work/latest.json for parse speed only (no personal data printed)
        string realCache = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "work", "latest.json"));
        string cwdCache = Path.Combine(Directory.GetCurrentDirectory(), "work", "latest.json");
        string useCache = File.Exists(cwdCache) ? cwdCache : realCache;
        if (File.Exists(useCache))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rc = SaveCache.LoadFromFile(useCache);
            sw.Stop();
            Console.WriteLine($"Real latest.json loaded OK in {sw.ElapsedMilliseconds} ms; training_facilities={rc.DefaultTrainingFacilities}, clubFacilities={rc.ClubFacilities.Count}");
        }

        if (_failures > 0) { Console.WriteLine($"FAILED with {_failures} failures."); return 1; }
        Console.WriteLine("ALL TESTS PASSED.");
        return 0;
    }
}
