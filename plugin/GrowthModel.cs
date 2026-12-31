// Pure C# growth model — mirrors growth_model.py (no Unity/BepInEx dependencies; unit-testable).
using System;
using System.Collections.Generic;

namespace FM27GrowthOverlay
{
    public sealed class GrowthInput
    {
        public int Ca, Pa, Tier, Age, Pro, Amb, Det, Morale, Facilities;
        public double XpPoints; // assumed/estimated monthly match experience points
        public int? NativeRollScore; // optional native roll score read from live game memory (1..20)
    }

    public sealed class GrowthResult
    {
        public string Grade = "E";      // S / A / B / C / D / E
        public string Reason = "cap";   // cap / will_cap / xp / chars / pa / bypass / pace
        public int HardCap, EffCap, Room, RoomPa;
        public int? CharCap;
        public double PBr, Ca12, D12, Ca24, D24, XpPoints;
        public bool EliteBypass;
        // Extra intermediates for in-game formula breakdown (do not affect Estimate results)
        public double CapPct;           // hard cap ratio in percent (e.g. 85.0, or expected % when tier==0)
        public int? RollScore;
        public int[] RollOdds;          // non-null when tier==0 and roll score exists: 5 weights summing to 100
        public double Headroom, ProMultVal, AmbMultVal, Tm, BaseMonthlyNow, Prob19to20;
        public double EffXpNow, XpBaseNow, AgeFactorNow; // exact monthly-formula intermediates for display
        public bool CharBrake;
    }

    public static class GrowthModel
    {
        public static readonly double[] CapByTier = { 0, 0.70, 0.75, 0.85, 0.95, 1.00 };

        public static readonly int[][] Odds =
        {
            new int[0],
            new[] { 30, 60, 5, 5, 0 }, new[] { 25, 55, 15, 5, 0 }, new[] { 20, 50, 25, 5, 0 },
            new[] { 15, 45, 35, 5, 0 }, new[] { 10, 40, 45, 5, 0 }, new[] { 9, 35, 50, 5, 1 },
            new[] { 8, 30, 55, 5, 2 }, new[] { 7, 25, 60, 5, 3 }, new[] { 6, 20, 65, 5, 4 },
            new[] { 5, 10, 70, 10, 5 }, new[] { 4, 5, 65, 20, 6 }, new[] { 3, 5, 60, 25, 7 },
            new[] { 2, 5, 55, 30, 8 }, new[] { 1, 5, 50, 35, 9 }, new[] { 0, 5, 45, 40, 10 },
            new[] { 0, 5, 35, 45, 15 }, new[] { 0, 5, 25, 50, 20 }, new[] { 0, 5, 15, 55, 25 },
            new[] { 0, 5, 5, 60, 30 }, new[] { 0, 0, 5, 60, 35 },
        };

        static readonly double[][] Adult21PtsCurve =
        {
            new[] { 0, 0.0 }, new[] { 20, 0.28 }, new[] { 40, 0.30 }, new[] { 60, 0.32 },
            new[] { 80, 0.42 }, new[] { 99, 0.85 }, new[] { 100, 1.62 }, new[] { 125, 1.80 },
            new[] { 150, 1.80 }, new[] { 200, 1.85 },
        };

        static readonly double[][] U18PtsCurve =
        {
            new[] { 0, 1.26 }, new[] { 60, 1.26 }, new[] { 80, 1.26 }, new[] { 99, 1.30 },
            new[] { 100, 1.56 }, new[] { 125, 2.72 }, new[] { 150, 2.76 }, new[] { 200, 2.78 },
        };

        static readonly double[][] AgeSpeedFactor =
        {
            new[] { 15, 1.0 }, new[] { 16, 0.92 }, new[] { 17, 1.0 }, new[] { 18, 1.05 },
            new[] { 19, 0.65 }, new[] { 20, 0.92 }, new[] { 21, 1.0 }, new[] { 22, 0.88 },
            new[] { 23, 0.78 }, new[] { 24, 0.72 }, new[] { 25, 0.58 }, new[] { 26, 0.45 },
            new[] { 27, 0.26 }, new[] { 28, 0.09 }, new[] { 30, 0.03 }, new[] { 31, 0.0 },
            new[] { 45, 0.0 },
        };

        static readonly double[][] U18AgeFactor =
        {
            new[] { 15, 1.0 }, new[] { 16, 0.92 }, new[] { 17, 1.0 }, new[] { 18, 1.05 }, new[] { 19, 1.0 },
        };

        static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

        static double Lerp(double x, double[][] points)
        {
            if (x <= points[0][0]) return points[0][1];
            for (int i = 1; i < points.Length; i++)
            {
                double x1 = points[i][0], y1 = points[i][1];
                if (x <= x1)
                {
                    double x0 = points[i - 1][0], y0 = points[i - 1][1];
                    return x1 == x0 ? y1 : y0 + (y1 - y0) * (x - x0) / (x1 - x0);
                }
            }
            return points[points.Length - 1][1];
        }

        public static int? RollScore(int pro, int amb, int det, int fac, int morale)
        {
            if (!(pro > 0 && amb > 0 && det > 0)) return null;
            double score = (pro + amb + det) / 3.0 - 4.0 + (fac > 0 ? fac / 4.0 : 0.0) + ((morale > 0 ? morale : 10) - 10) / 2.0;
            return (int)Clamp((int)score, 1, 20); // truncate toward zero, then clamp
        }

        public static double BreakthroughProb(int pro, int pa, int fac)
        {
            if (pro <= 9) return 0.0;
            if (fac >= 17 && pro >= 15 && pa >= 180) return 1.0;
            if (fac >= 17 || pa < 125) return (pro - 9) / 120.0;
            return 0.0;
        }

        public static double FreeBandPts(int age, int pro)
        {
            if (!(age > 0 && age <= 18) || pro <= 0) return 0;
            if (pro >= 15) return 100;
            if (pro >= 6) return 80;
            return age <= 17 ? 80 : 60;
        }

        static double ProMult(int pro) => pro <= 0 ? 1.0 : Lerp(pro, new[] { new[] { 1.0, 0.70 }, new[] { 5.0, 0.70 }, new[] { 11.0, 1.0 }, new[] { 14.0, 1.15 }, new[] { 20.0, 1.15 } });
        static double AmbMult(int amb) => amb <= 0 ? 1.0 : Lerp(amb, new[] { new[] { 1.0, 0.65 }, new[] { 10.0, 1.0 }, new[] { 18.0, 1.48 }, new[] { 20.0, 1.48 } });

        public static double BaseMonthlyGain(double age, double ca, double pa, double effPts, int pro, int amb, int tier)
        {
            double headroom = pa > 0 ? Clamp(Math.Pow((pa - ca) / 60.0, 0.4), 0.12, 1.0) : 1.0;
            double raw = age <= 18
                ? Lerp(effPts, U18PtsCurve) * Lerp(age, U18AgeFactor)
                : Lerp(effPts, Adult21PtsCurve) * Lerp(age, AgeSpeedFactor);
            double tm = 0.94 + 0.012 * (tier >= 1 ? tier : 3);
            return raw * headroom * ProMult(pro) * AmbMult(amb) * tm;
        }

        public static GrowthResult EstimateWithXp(GrowthInput inp, double xpPoints)
        {
            if (inp == null) return null;
            var c = new GrowthInput
            {
                Ca = inp.Ca, Pa = inp.Pa, Tier = inp.Tier, Age = inp.Age, Pro = inp.Pro, Amb = inp.Amb,
                Det = inp.Det, Morale = inp.Morale, Facilities = inp.Facilities, XpPoints = xpPoints,
                NativeRollScore = inp.NativeRollScore,
            };
            return Estimate(c);
        }

        public static GrowthResult Estimate(GrowthInput inp)
        {
            int ca0 = inp.Ca, pa = inp.Pa, age0 = inp.Age, pro = inp.Pro, amb = inp.Amb, det = inp.Det, tf = inp.Facilities;
            if (pa <= 0 || ca0 <= 0 || age0 <= 0) return null;
            int tier = inp.Tier >= 1 && inp.Tier <= 5 ? inp.Tier : 0;

            int hardCap;
            double capPct;
            int? rollScore = null;
            int[] rollOdds = null;
            if (tier >= 1)
            {
                capPct = CapByTier[tier];
                hardCap = (int)Math.Floor(pa * capPct);
            }
            else
            {
                int? rs = inp.NativeRollScore ?? RollScore(pro, amb, det, tf, inp.Morale);
                rollScore = rs;
                double expPct = 0.88;
                if (rs.HasValue)
                {
                    expPct = 0;
                    int[] row = Odds[rs.Value];
                    rollOdds = row;
                    for (int k = 0; k < 5; k++) expPct += row[k] / 100.0 * CapByTier[k + 1];
                }
                capPct = expPct;
                hardCap = (int)Math.Floor(pa * capPct);
            }

            bool charBrake = (pro > 0 && pro <= 3) || (amb > 0 && amb <= 3);
            int charCap = pa;
            if (charBrake)
            {
                int mmin = (pro > 0 && amb > 0) ? Math.Min(pro, amb) : 2;
                charCap = (int)Math.Floor(pa * (mmin == 1 ? 0.70 : 0.80));
            }
            int effCap = Math.Min(hardCap, Math.Min(charCap, pa));

            double pbr = (pro > 0 && pro <= 3) ? 0.0 : BreakthroughProb(pro, pa, tf);
            bool eliteBypass = tf >= 17 && pro >= 15 && pa >= 180;
            double xpPts = Math.Max(0.0, inp.XpPoints);
            bool proCapLocked = pro > 0 && pro <= 3;

            double Simulate(int months, out int? reachedCapMonth)
            {
                double c = ca0;
                reachedCapMonth = null;
                for (int m = 0; m < months; m++)
                {
                    double ag = age0 + m / 12.0;
                    double effPts = xpPts;
                    if (ag <= 18) effPts = Math.Max(xpPts, FreeBandPts((int)ag, pro));
                    else if (ag < 21)
                    {
                        double fb = FreeBandPts(18, pro);
                        double probY = det > 0 ? det / 20.0 : 0.5;
                        effPts = xpPts * (1 - probY) + Math.Max(xpPts, fb) * probY;
                    }
                    double g = BaseMonthlyGain(ag, c, pa, effPts, pro, amb, tier);
                    bool aboveCap = c >= effCap - 1e-6;
                    double gain;
                    if (!aboveCap)
                    {
                        gain = Math.Min(g, effCap - c);
                        if (pbr > 0 && !proCapLocked && gain > 0.85 * Math.Max(g, 1e-6) && pa > effCap)
                            gain += Math.Min(g * pbr * 0.82, (pa - effCap) * 0.5);
                    }
                    else
                    {
                        if (eliteBypass) gain = Math.Min(g, Math.Max(0.0, pa - c));
                        else if (pbr > 0 && !proCapLocked && pa > c) gain = Math.Min(g * pbr * 0.82, pa - c);
                        else gain = 0.0;
                        if (reachedCapMonth == null) reachedCapMonth = m;
                    }
                    if (age0 >= 28 && xpPts < 60)
                    {
                        double decline = age0 >= 31 ? -0.12 : -0.05;
                        if (gain <= 0.05 || age0 >= 31) gain = Math.Min(gain, decline);
                    }
                    c = Math.Min(c + gain, pa);
                    if (c < ca0) c = ca0;
                }
                return c;
            }

            double ca12 = Simulate(12, out _);
            double ca24 = Simulate(24, out int? mCap);
            double d12 = Math.Round(Math.Max(0.0, ca12 - ca0), 1);
            double d24 = Math.Round(Math.Max(0.0, ca24 - ca0), 1);
            int room = Math.Max(0, effCap - ca0);
            int roomPa = Math.Max(0, pa - ca0);

            string grade =
                d24 >= 30 ? "S" :
                d24 >= 20 ? "A" :
                d24 >= 12 ? "B" :
                d24 >= 5 ? "C" :
                d24 >= 1.5 ? "D" : "E";

            string reason;
            if (charBrake && d24 < 10) reason = "chars";
            else if (eliteBypass || pbr >= 0.5) reason = "bypass";
            else if (ca0 >= effCap && pbr < 0.05 && roomPa >= 3) reason = "cap";
            else if (mCap.HasValue && ca24 >= effCap - 0.5 && effCap < pa - 4 && ((tier >= 1 && tier <= 4) || charBrake)) reason = "will_cap";
            else if (room >= 6 && xpPts < 80 && age0 >= 19) reason = "xp";
            else if (roomPa < 6) reason = "pa";
            else reason = "pace";

            double headroom0 = Clamp(Math.Pow((pa - ca0) / 60.0, 0.4), 0.12, 1.0);
            double effPts0 = xpPts;
            if (age0 <= 18) effPts0 = Math.Max(xpPts, FreeBandPts(age0, pro));
            else if (age0 < 21)
            {
                double fb0 = FreeBandPts(18, pro);
                effPts0 = xpPts * (1 - (det > 0 ? det / 20.0 : 0.5)) + Math.Max(xpPts, fb0) * (det > 0 ? det / 20.0 : 0.5);
            }
            double xpBase0 = age0 <= 18 ? Lerp(effPts0, U18PtsCurve) : Lerp(effPts0, Adult21PtsCurve);
            double ageFac0 = age0 <= 18 ? Lerp(age0, U18AgeFactor) : Lerp(age0, AgeSpeedFactor);
            double raw0 = xpBase0 * ageFac0;
            double pm0 = ProMult(pro), am0 = AmbMult(amb), tm0 = 0.94 + 0.012 * (tier >= 1 ? tier : 3);

            return new GrowthResult
            {
                Grade = grade, Reason = reason, HardCap = hardCap, EffCap = effCap, Room = room, RoomPa = roomPa,
                CharCap = charBrake ? (int?)charCap : null, PBr = pbr * 100.0, EliteBypass = eliteBypass,
                Ca12 = Math.Round(ca12, 1), D12 = d12, Ca24 = Math.Round(ca24, 1), D24 = d24, XpPoints = xpPts,
                CapPct = Math.Round(capPct * 1000.0) / 10.0, RollScore = rollScore, RollOdds = rollOdds,
                Headroom = headroom0, ProMultVal = pm0, AmbMultVal = am0, Tm = tm0,
                EffXpNow = effPts0, XpBaseNow = xpBase0, AgeFactorNow = ageFac0,
                BaseMonthlyNow = raw0 * headroom0 * pm0 * am0 * tm0,
                Prob19to20 = (age0 >= 19 && age0 < 21) ? (det > 0 ? det / 20.0 : 0.5) : 0.0,
                CharBrake = charBrake,
            };
        }
    }
}
