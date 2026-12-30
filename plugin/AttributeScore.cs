// Attribute score (《球员打分权重 v20261225》) — pure C#, unit-testable.
using System;

namespace FM27GrowthOverlay
{
    public static class AttributeScore
    {
        public const double MaxScore = 374.5;

        // 23 items in exact order of player's sa[] (see Memory.cs):
        // pace, acceleration, stamina, jumping, pressure, anticipation, concentration, work rate, strength, balance,
        // finishing, dribbling, consistency, agility, composure, vision, long shots, weaker foot,
        // determination, decisions, heading, important matches, first touch
        static readonly double[][] Weights =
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
    }
}
