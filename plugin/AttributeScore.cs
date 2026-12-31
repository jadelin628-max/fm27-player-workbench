// Attribute score (《球员打分权重 v20261225》) — pure C#, unit-testable.
using System;

namespace FM27GrowthOverlay
{
    public static class AttributeScore
    {
        // Raw table max is 374.5; displayed score is normalized to a clean max of 200.
        public const double RawMaxScore = 374.5;
        public const double MaxScore = 200.0;
        public const double ScaleFactor = MaxScore / RawMaxScore;

        public static double Normalize(double rawScore) => rawScore * ScaleFactor;

        // 23 items in exact order of player's sa[] (see Memory.cs):
        // pace, acceleration, stamina, jumping, pressure, anticipation, concentration, work rate, strength, balance,
        // finishing, dribbling, consistency, agility, composure, vision, long shots, weaker foot,
        // determination, decisions, heading, important matches, first touch
        public static readonly string[] Labels =
        {
            "速度", "爆发力", "耐力", "弹跳", "抗压", "预判", "集中", "工作投入", "强壮", "平衡",
            "射门", "盘带", "稳定", "灵活", "镇定", "视野", "远射", "弱势脚", "意志力", "决断",
            "头球", "大赛", "停球",
        };

        public static readonly string[] Tiers =
        {
            "S", "S", "S", "A", "A", "A", "A", "A", "A", "B",
            "B", "B", "C", "C", "C", "C", "C", "C", "D", "D",
            "D", "D", "D",
        };

        public static readonly double[][] Weights =
        {
            new double[] { 16, 14, 12, 11, 10 },
            new double[] { 13, 11, 9, 8.5, 7.5 },
            new double[] { 10, 9, 8, 8, 8 },
            new double[] { 5, 5, 5.5, 6.5, 7 },
            new double[] { 18.5, 3, 2, 1, 1 },
            new double[] { 5, 5, 5, 4, 3.5 },
            new double[] { 4.5, 4, 4, 3.5, 3 },
            new double[] { 15, 1.5, 0.5, 0.5, 0.5 },
            new double[] { 9, 4.5, 2, 1.5, 1 },
            new double[] { 6, 3.5, 2, 1.5, 1 },
            new double[] { 2, 2, 2, 2, 2 },
            new double[] { 2, 2, 2, 2, 2 },
            new double[] { 2, 2, 2, 1.5, 1 },
            new double[] { 3, 2.5, 1, 0.5, 0.5 },
            new double[] { 3, 2, 1.5, 0, 0 },
            new double[] { 2, 1.5, 1.5, 0.5, 0.5 },
            new double[] { 2, 2, 1, 0.5, 0.5 },
            new double[] { 2, 1.5, 1, 0.5, 0.5 },
            new double[] { 1.5, 1, 1, 0.5, 0 },
            new double[] { 1.5, 1, 0.5, 0, 0 },
            new double[] { 1.5, 1, 0.5, 0, 0 },
            new double[] { 0.5, 0.5, 0.5, 0.5, 0 },
            new double[] { 1, 0.5, 0, 0, 0 },
        };

        static readonly int[] Bands = { 1, 4, 8, 12, 16, 20 };

        public static double ScoreOf(int[] sa, bool isGk)
        {
            if (isGk || sa == null || sa.Length < 23) return -1;
            double total = 0;
            for (int a = 0; a < 23; a++)
            {
                int v = Math.Max(1, Math.Min(20, sa[a]));
                double s = 0;
                for (int i = 0; i < 5; i++)
                {
                    int lo = Bands[i], hi = Bands[i + 1];
                    if (v <= lo) break;
                    s += Math.Min(v - lo, hi - lo) * (Weights[a][i] / (hi - lo));
                    if (v <= hi) break;
                }
                total += s;
            }
            return total;
        }

        public static double ItemScore(int a, int v)
        {
            if (a < 0 || a >= 23 || Weights == null) return 0;
            v = Math.Max(1, Math.Min(20, v));
            double s = 0;
            for (int i = 0; i < 5; i++)
            {
                int lo = Bands[i], hi = Bands[i + 1];
                if (v <= lo) break;
                s += Math.Min(v - lo, hi - lo) * (Weights[a][i] / (hi - lo));
                if (v <= hi) break;
            }
            return s;
        }

        public static double ItemMax(int a) => ItemScore(a, 20);

        // 0..4 segment index for value v (1..4, 4..8, 8..12, 12..16, 16..20)
        public static int BandIndex(int v)
        {
            if (v <= 4) return 0;
            if (v <= 8) return 1;
            if (v <= 12) return 2;
            if (v <= 16) return 3;
            return 4;
        }

        // Thresholds on the 200-point scale (original 300/290/275/260/250/240 scaled by 200/374.5)
        public static readonly double[] LevelMins = { 160.2, 154.9, 146.9, 138.9, 133.5, 128.2 };
        public const double LevelLowMin = 128.2;

        public static string ScoreLevel(double sc)
        {
            if (sc >= LevelMins[0]) return "英格兰超级联赛争冠级别";
            if (sc >= LevelMins[1]) return "英格兰冠军联赛争冠级别";
            if (sc >= LevelMins[2]) return "英格兰甲级联赛争冠级别";
            if (sc >= LevelMins[3]) return "英格兰乙级联赛争冠级别";
            if (sc >= LevelMins[4]) return "英格兰全国联赛争冠级别";
            if (sc >= LevelMins[5]) return "英格兰南北联赛争冠级别";
            return "低于 " + LevelLowMin.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 参考线";
        }
    }
}
