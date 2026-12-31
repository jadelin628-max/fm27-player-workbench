// Reads player data read-only from FM's native player objects in game_plugin.dll.
// Memory discovery, vtable/RTTI scan and safety checks adapted from fm27-ability-numbers
// (MIT License, Copyright (c) da3gal — see LICENSE-ability-numbers-MIT.txt).
//
// Verified offsets for FM27 27.2.1+2536568 (cross-checked against fmsave on ~75k live players):
//   B = start of db::ACTUAL_PLAYER; main vtable at B, PLAYING_DATA attr vtable at B+0x148,
//   PERSON sub-object P at B+0x288 (ACTUAL_PLAYER) or B+0x380 (ACTUAL_PLAYER_AND_NON_PLAYER).
//   P+8          = dref record id (low 24 bits, matches UI PersonReference "dref" id)
//   B+0x264/266  = CA / PA (int16; negative PA is a range code)
//   B+0x272      = hidden progression tier byte (0 = unrolled, 1..5 = tier)
//   B+0x26C      = morale (uint8, 1..20)
//   B+0x2F8..2FF = personality block: adaptability, ambition, loyalty, pressure, professionalism, ... (uint8 1..20)
//   B+0x150..15E = 15 position ratings in native 1..20 scale (gk,sw,dl,dc,dr,dm,ml,mc,mr,aml,amc,amr,stc,wbl,wbr)
//   Other 22 technical/mental/physical scoring attributes sit at the offsets in SaOffsets below in raw 5x scale,
//   where displayed 1..20 value = round(raw / 5) = (2*raw + 5) / 10 (Sa[4] pressure is native 1..20 at 0x2FB,
//   Sa[17] weaker foot = min(round(0x177/5), round(0x178/5))).
// Every read goes through ReadProcessMemory on our own process so freed memory fails cleanly instead of crashing.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;

namespace FM27GrowthOverlay
{
    // Step-by-step values of the monthly match-experience formula actually used for XpPoints.
    public sealed class XpCalcInfo
    {
        public string Mode = "estimate"; // "native", "cache", or "estimate"
        public int St, Sb, Apps, Min, Pm, Nc, Age;
        public double AvgMin, FloorMin5, BaseSteps, LvlBase, Lvl, AvgCa, OppRep, XpW, XpL, XpN, ResultRate, Steps, F0, F, R, RawXp, Months, Monthly;
        public bool HasResultRate, MonthsFromGameDate;
    }

    public sealed class PlayerSnapshot
    {
        public int PersonId;
        public int Ca, Pa, Tier, Morale, Pro, Amb, Pressure, Det, Ldr;
        public bool IsGk;
        public int[] Pos, Sa;
        public int Age, Facilities;
        public long TransferValue = -1;
        public bool TvFromGame;
        public double XpPoints;
        public bool AgeFromCache, AgeFromGame, XpFromSeason, FacilitiesFromCache, FacilitiesFromGame, CacheMatched, XpNonComp, NameFromGame;
        public bool XpFromNative, AtmFromGame, RollNative, RollFullBranch, RollLangFallback;
        public int NatSt, NatSb, NatMin, NatPm, NatNc, Atm, ClubUid;
        public int RollBasePers, RollFacTerm, RollListedTerm, RollMoraleTerm, RollAtmTerm, RollCapTerm, RollM2Term, RollNativeScore, RollEffFac;
        public int RollLangInit, RollStaffRelSum, RollTeamRelSum, RollRelRawSigned, RollRelTerm, RollM3Term, RollM3Raw;
        public XpCalcInfo XpCalc;
        public string PlayerName = "", ClubName = "", XpNote = "";
        public GrowthInput GrowthInput; // exact input used for Estimate (for multi-scenario comparison)
        public double Score = -1;      // normalized 0..200 (or -1 for GK)
        public double RawScore = -1;   // raw 0..374.5 from the original weight table
        public GrowthResult Growth;
    }

    internal static unsafe class Memory
    {
        static readonly string[] s_class = { "ACTUAL_PLAYER", "ACTUAL_PLAYER_AND_NON_PLAYER" };
        static readonly int[] s_personAt = { 0x288, 0x380 };
        static readonly long[] s_playerVt = new long[2], s_personVt = new long[2];
        const int AttrAt = 0x148, IdAt = 8, CaBase = 0x288;
        const int ChunkSize = 4 << 20;
        const int BlockLength = 0x3A0;

        // sa[] order: pace, acceleration, stamina, jumping, pressure(native), anticipation, concentration,
        // work rate, strength, balance, finishing, dribbling, consistency, agility, composure, vision,
        // long shots, weaker foot(special), determination, decisions, heading, important matches, first touch
        static readonly int[] SaOffsets =
        {
            0x185, 0x181, 0x184, 0x186, -1, 0x170, 0x194, 0x17C, 0x183, 0x189,
            0x161, 0x160, 0x18B, 0x18D, 0x193, 0x169, 0x163, -2, 0x192, 0x171,
            0x162, 0x18E, 0x175,
        };

        static readonly IntPtr s_proc = GetCurrentProcess();
        static readonly byte* s_mem = (byte*)NativeMemory.Alloc((nuint)(ChunkSize + 2 * BlockLength));
        static long MemStart => (long)s_mem;
        static long MemEnd => (long)s_mem + ChunkSize + 2 * BlockLength;
        static string s_lastLoggedStatus = "";
        static long s_nextEmptyRetry;
        static long s_attrVt;
        static volatile Dictionary<int, (long p, int kind)> s_index;
        static volatile Dictionary<long, long> s_seasonByU;
        static readonly Dictionary<long, (long S, long u)> s_seasonCache = new();
        static volatile bool s_busy;
        static volatile int s_previousIndexed;
        static long s_lastBuild = -1_000_000_000;
        static int s_ready;
        internal static volatile string Status = "idle";

        // SaveCache bridge (written atomically from a background thread)
        static volatile SaveCache s_cache;
        static volatile string s_cacheNote = "not loaded";
        static volatile bool s_cacheBusy;
        static long s_nextCacheCheck;
        static string s_cacheLoadedPath = "";
        static DateTime s_cacheLoadedWrite = DateTime.MinValue;

        internal static int Ready => Volatile.Read(ref s_ready);
        internal static int Count => s_index?.Count ?? 0;
        internal static string CacheNote => s_cacheNote;

        internal static void Warmup()
        {
            RequestBuild(false);
            PollSaveCache(true);
        }

        // Checks once per 30 s whether work/latest.json appeared or was refreshed by the web workbench.
        internal static void PollSaveCache(bool force = false)
        {
            long now = Environment.TickCount64;
            if (!force && now < s_nextCacheCheck) return;
            s_nextCacheCheck = now + 30_000;
            if (s_cacheBusy) return;

            string path = null;
            try
            {
                string root = Paths.GameRootPath;
                if (string.IsNullOrEmpty(root)) root = AppDomain.CurrentDomain.BaseDirectory;
                string candidate = Path.Combine(root, "FM27-TierViewer", "work", "latest.json");
                if (File.Exists(candidate)) path = candidate;
            }
            catch { }

            if (path == null)
            {
                if (s_cache != null) { s_cache = null; s_cacheLoadedWrite = DateTime.MinValue; }
                s_cacheNote = "latest.json not found (using config age/scenario XP)";
                return;
            }

            DateTime write;
            try { write = File.GetLastWriteTimeUtc(path); } catch { return; }
            if (!force && s_cache != null && string.Equals(path, s_cacheLoadedPath, StringComparison.OrdinalIgnoreCase) && write == s_cacheLoadedWrite)
                return;

            s_cacheBusy = true;
            string p = path;
            DateTime w = write;
            new Thread(() =>
            {
                try
                {
                    var c = SaveCache.LoadFromFile(p);
                    s_cache = c;
                    s_cacheLoadedPath = p;
                    s_cacheLoadedWrite = w;
                    s_cacheNote = $"cache ready ({Path.GetFileName(p)}, training fac {c.DefaultTrainingFacilities})";
                    Plugin.L.LogInfo("[cache] " + s_cacheNote);
                }
                catch (Exception e)
                {
                    s_cacheNote = "cache read failed: " + e.Message;
                    Plugin.L.LogWarning("[cache] " + s_cacheNote);
                }
                finally { s_cacheBusy = false; }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "FM27 GrowthOverlay save cache" }.Start();
        }

        internal static string LastMissReason = "not tried";

        // Short 2-second snapshot cache: CA star label, PA star label, header label, hover tooltip and detail window
        // all request the same player in bursts; caching avoids repeating full snapshot reads for each label.
        static readonly Dictionary<int, (long at, PlayerSnapshot s)> s_snapCache = new();
        static long s_rpmCalls, s_rpmBytes, s_perfCount, s_perfMsSum;
        internal static long RpmCallsTotal => Interlocked.Read(ref s_rpmCalls);
        internal static long RpmBytesTotal => Interlocked.Read(ref s_rpmBytes);

        internal static bool TryGetSnapshot(int id, out PlayerSnapshot snap) => TryGetSnapshot(id, out snap, false);

        internal static bool TryGetSnapshot(int id, out PlayerSnapshot snap, bool fresh)
        {
            snap = null;
            long nowMs = Environment.TickCount64;
            if (!fresh)
            {
                lock (s_snapCache)
                {
                    if (s_snapCache.TryGetValue(id, out var hit) && nowMs - hit.at < 2000)
                    {
                        snap = hit.s;
                        LastMissReason = "ok (cached)";
                        return true;
                    }
                }
            }
            var index = s_index;
            if (index != null && index.TryGetValue(id, out var e))
            {
                long ms0 = Environment.TickCount64;
                if (TryReadSnapshot(e.p, e.kind, id, out snap))
                {
                    long msCost = Environment.TickCount64 - ms0;
                    long perfN = Interlocked.Increment(ref s_perfCount);
                    Interlocked.Add(ref s_perfMsSum, msCost);
                    if (perfN == 20 || perfN == 100)
                    {
                        double avgMs = (double)s_perfMsSum / perfN;
                        Plugin.L.LogInfo($"[perf] snapshot avg over {perfN} fresh reads: {avgMs:0.00} ms each, total RPM calls so far {s_rpmCalls}, bytes read {s_rpmBytes}");
                    }
                    lock (s_snapCache)
                    {
                        if (s_snapCache.Count > 2000) s_snapCache.Clear();
                        s_snapCache[id] = (Environment.TickCount64, snap);
                    }
                    LastMissReason = "ok";
                    return true;
                }
                // Only request a full rescan from per-frame lookups while the index is still incomplete.
                if (index.Count < 50000) RequestBuild(stale: true);
                return false;
            }
            LastMissReason = $"not-in-index (id={id}, indexed={index?.Count ?? 0}, status='{Status}')";
            if (index == null || index.Count < 50000) RequestBuild(stale: true);
            return false;
        }

        static int Disp(int raw) => (2 * raw + 5) / 10;

        static bool TryReadSnapshot(long p, int kind, int id, out PlayerSnapshot snap)
        {
            snap = null;
            // e.p stored in the index is B (start of db::ACTUAL_PLAYER). Read from p itself, not p - personAt!
            int len = BlockLength;
            var b = new Span<byte>(s_mem + ChunkSize + BlockLength, len); // main thread only
            if (!Read(p, b)) { LastMissReason = $"ReadProcessMemory failed for B=0x{p:X}"; return false; }
            if (BitConverter.ToInt64(b.Slice(0)) != s_playerVt[kind]) { LastMissReason = $"player vtable mismatch at B=0x{p:X}"; return false; }
            if (BitConverter.ToInt64(b.Slice(AttrAt)) != s_attrVt) { LastMissReason = $"attr vtable mismatch at B=0x{p:X}"; return false; }
            if (BitConverter.ToInt64(b.Slice(s_personAt[kind])) != s_personVt[kind]) { LastMissReason = $"person vtable mismatch (kind={kind})"; return false; }
            int memId = BitConverter.ToInt32(b.Slice(s_personAt[kind] + IdAt)) & 0xFFFFFF;
            if (memId != id) { LastMissReason = $"record id mismatch (mem={memId}, want={id})"; return false; }

            int ca = BitConverter.ToInt16(b.Slice(0x264));
            int pa = BitConverter.ToInt16(b.Slice(0x266));
            if (!(ca is >= 1 and <= 200 && pa is >= -200 and <= 200 && pa != 0))
            {
                LastMissReason = $"ca/pa out of range (id={id}, ca={ca}, pa={pa})";
                return false;
            }

            var s = new PlayerSnapshot
            {
                PersonId = id,
                Ca = ca, Pa = pa,
                Tier = b[0x272],
                Morale = b[0x26C],
                Amb = b[0x2F9],
                Pressure = b[0x2FB],
                Pro = b[0x2FC],
                Pos = new int[15],
                Sa = new int[23],
            };
            // Native real-time transfer value getter (RVA 0x168D840): if Q(B+0x130) != 0 return i32(B+0x234).
            long teamForTv = BitConverter.ToInt64(b.Slice(0x130));
            if (teamForTv >= 0x10000 && teamForTv <= 0x7FFFFFFFFFFF)
            {
                int tv = BitConverter.ToInt32(b.Slice(0x234));
                if (tv >= 0 && tv < 1_000_000_000) { s.TransferValue = tv; s.TvFromGame = true; }
            }
            for (int i = 0; i < 15; i++) s.Pos[i] = b[0x150 + i];
            s.IsGk = s.Pos[0] >= 15;
            for (int i = 0; i < 23; i++)
            {
                int off = SaOffsets[i];
                int v = off == -1 ? b[0x2FB]
                      : off == -2 ? Math.Min(Disp(b[0x177]), Disp(b[0x178]))
                      : Disp(b[off]);
                s.Sa[i] = Math.Max(1, Math.Min(20, v));
            }
            bool rawScaled = (b[0x278] & 0x80) != 0;
            s.Det = Math.Max(1, Math.Min(20, rawScaled ? Disp(b[0x192]) : b[0x192])); // native roll_score scaling rule
            s.Ldr = Math.Max(1, Math.Min(20, rawScaled ? Disp(b[0x187]) : b[0x187]));

            // Defaults before native & cache lookup
            var cfg = Plugin.S;
            s.Age = cfg.FallbackAge.Value;
            s.Facilities = cfg.Facilities.Value;
            s.XpPoints = cfg.ScenarioPoints.Value;
            s.XpCalc = new XpCalcInfo { Mode = "estimate", Age = s.Age, Monthly = s.XpPoints };

            // Native standalone enrichment (works with or without the desktop workbench cache):
            // age from birth date + current game date, club name & training facilities from the club pointer,
            // player name from FM's own UTF-8 string fields.
            try
            {
                if (TryReadNativeAge(b, out int natAge)) { s.Age = natAge; s.AgeFromGame = true; }
                if (TryReadNativeName(b, out string natName)) { s.PlayerName = natName; s.NameFromGame = true; }
                TryReadClubExtras(id, b, s);
                TryReadNativeSeason(p, s);
                TryReadRollFactors(p, b, s);
            }
            catch (Exception e) { LastMissReason = "native extras note: " + e.Message; }

            int cacheCu = 0;
            var cache = s_cache;
            if (cache != null && cache.TryMatchPlayer(ca, pa, s.Pro, s.Amb, s.Tier, s.Sa, s.Pos, out var cp))
            {
                s.CacheMatched = true;
                cacheCu = cp.Cu;
                if (string.IsNullOrEmpty(s.PlayerName)) s.PlayerName = cp.Name ?? "";
                if (string.IsNullOrEmpty(s.ClubName)) s.ClubName = cp.ClubName ?? "";
                if (cp.Age > 0 && !s.AgeFromGame) { s.Age = cp.Age; s.AgeFromCache = true; }
                if (!s.FacilitiesFromGame)
                {
                    s.Facilities = cache.FacilitiesFor(cp.Cu, s.Facilities);
                    s.FacilitiesFromCache = true;
                }
                if (s.NatMin == 0 && cp.HasSs && cp.Nc != 0) s.XpNonComp = true;
                if (cfg.UseSeasonXpForOwnPlayers.Value)
                {
                    var m = cache.MonthlyXp(cp);
                    if (m.HasValue)
                    {
                        s.XpPoints = m.Value; s.XpFromSeason = true;
                        s.XpCalc = BuildCacheXpDetail(cache, cp, m.Value);
                    }
                }
            }

            // Live native season stats take priority over latest.json cache when available (works for any club's player).
            if (s.NatMin > 0 && s.NatSt + s.NatSb > 0 && cfg.UseSeasonXpForOwnPlayers.Value)
            {
                s.XpPoints = ComputeNativeMonthlyXp(s.NatSt, s.NatSb, s.NatMin, s.NatPm, s.NatNc,
                    cacheCu != 0 && cacheCu == s.ClubUid ? cacheCu : 0, s.Age, out var xci);
                s.XpCalc = xci;
                s.XpFromSeason = true;
                s.XpFromNative = true;
            }
            if (s.XpCalc != null) { s.XpCalc.Monthly = s.XpPoints; }

            s.XpNote = s.XpFromNative
                ? "游戏内存直读本赛季数据：首发 " + s.NatSt + " 次、替补 " + s.NatSb + " 次、出场 " + s.NatMin + " 分钟、全场最佳 " + s.NatPm + " 次" + (s.NatNc != 0 ? "（非正式比赛统计）" : "") + "，折算月均比赛经验约 " + s.XpPoints.ToString("0.0") + " 分"
                : s.XpFromSeason
                    ? "按本赛季出场表现折算，平均每月比赛经验约 " + s.XpPoints.ToString("0.0") + " 分"
                    : "每月比赛经验按 " + s.XpPoints.ToString("0.0") + " 分估算（可在插件配置 ScenarioPoints 修改；下方附比赛强度对比）";

            s.RawScore = AttributeScore.ScoreOf(s.Sa, s.IsGk);
            s.Score = s.RawScore >= 0 ? AttributeScore.Normalize(s.RawScore) : -1;
            s.GrowthInput = pa > 0 ? new GrowthInput
            {
                Ca = ca, Pa = pa, Tier = s.Tier, Age = s.Age,
                Pro = s.Pro, Amb = s.Amb, Det = s.Det, Morale = s.Morale,
                Facilities = s.Facilities, XpPoints = s.XpPoints,
                NativeRollScore = s.RollNative ? (int?)s.RollNativeScore : null,
            } : null;
            s.Growth = s.GrowthInput != null ? GrowthModel.Estimate(s.GrowthInput) : null;
            snap = s;
            return true;
        }

        // ---- Native standalone player extras (read-only) ----
        // Layouts verified for FM27 build 27.2.1+2536568 (offsets/windows.json + 27.2.1-steam.json):
        //   B + 0x310 : uint32 packed birth date (year = v >> 16, dayOfYear = v & 0x1FF)
        //   B + 0x2C8 : full name string field pointer
        //   club vtable (RTTI db::CLUB); club + 0xC0 name field, club + 0xC id (u32),
        //   club + 0x100 -> club info struct; club info + 0x120 = training facilities byte (1..20).
        //   Current game date global: module + 0x58CAB00 (pointer or embedded object with vtable + 0x4E5AAD8),
        //   packed date uint32 at object + 0x7DC.
        static long s_mod, s_clubVt;
        static int s_gameYear, s_gameDoy;
        static long s_nextGameDateMs;
        static readonly Dictionary<int, long> s_clubPtrs = new();

        static bool ReadI64(long addr, out long v)
        {
            v = 0;
            Span<byte> tmp = stackalloc byte[8];
            if (!Read(addr, tmp)) return false;
            v = BitConverter.ToInt64(tmp);
            return true;
        }

        static bool TryReadGameDate(out int year, out int doy)
        {
            year = s_gameYear; doy = s_gameDoy;
            if (s_mod == 0)
            {
                s_mod = (long)GetModuleHandleW("game_plugin.dll");
                if (s_mod == 0) return false;
            }
            if (Environment.TickCount64 < s_nextGameDateMs && s_gameYear > 1990) return true;
            s_nextGameDateMs = Environment.TickCount64 + 60_000;
            if (s_mod == 0) return false;
            long globalAddr = s_mod + 0x58CAB00;
            long[] candidates = new long[2];
            candidates[0] = globalAddr;
            ReadI64(globalAddr, out candidates[1]);
            Span<byte> tmp = stackalloc byte[4];
            foreach (long obj in candidates)
            {
                if (obj < 0x10000 || obj > 0x7FFFFFFFFFFF) continue;
                if (!ReadI64(obj, out long gvt) || gvt != s_mod + 0x4E5AAD8) continue;
                if (!Read(obj + 0x7DC, tmp)) continue;
                uint packed = BitConverter.ToUInt32(tmp);
                int y = (int)(packed >> 16), d = (int)(packed & 0x1FF);
                if (y >= 1990 && y < 2300 && d >= 1 && d <= 366)
                {
                    s_gameYear = y; s_gameDoy = d;
                    year = y; doy = d;
                    return true;
                }
            }
            return false;
        }

        static bool TryReadNativeAge(ReadOnlySpan<byte> b, out int age)
        {
            age = 0;
            uint packed = BitConverter.ToUInt32(b.Slice(0x310));
            int dobY = (int)(packed >> 16), dobD = (int)(packed & 0x1FF);
            if (dobY < 1940 || dobY > 2035 || dobD < 1 || dobD > 366) return false;
            if (!TryReadGameDate(out int cy, out int cd)) return false;
            int a = cy - dobY - (dobD > cd ? 1 : 0);
            if (a < 12 || a > 55) return false;
            age = a;
            return true;
        }

        static string ReadUtf8StringStruct(long addr)
        {
            if (addr < 0x10000 || addr > 0x7FFFFFFFFFFF) return "";
            var buf = new byte[104];
            if (!Read(addr, buf)) return "";
            int len = BitConverter.ToInt32(buf, 0);
            if (len < 2 || len > 96) return "";
            string s;
            try { s = System.Text.Encoding.UTF8.GetString(buf, 4, len); }
            catch { return ""; }
            foreach (char c in s)
                if (char.IsControl(c)) return "";
            return s.Trim();
        }

        static bool TryReadNativeName(ReadOnlySpan<byte> b, out string name)
        {
            name = "";
            long p1 = BitConverter.ToInt64(b.Slice(0x2C8));
            if (p1 < 0x10000 || p1 > 0x7FFFFFFFFFFF) return false;
            string s = ReadUtf8StringStruct(p1);
            if (string.IsNullOrEmpty(s) && ReadI64(p1, out long p2))
                s = ReadUtf8StringStruct(p2);
            if (string.IsNullOrEmpty(s)) return false;
            name = s;
            return true;
        }

        static void TryReadClubExtras(int personId, ReadOnlySpan<byte> b, PlayerSnapshot s)
        {
            if (s_clubVt == 0) return;
            // Preferred verified chain: team = Q(B+0x130) (team vtable gp+0x4E9E6B8), club = Q(team+0x30).
            long cp = 0;
            long team = BitConverter.ToInt64(b.Slice(0x130));
            if (team >= 0x10000 && team <= 0x7FFFFFFFFFFF && ReadI64(team + 0x30, out long cl) && IsClubPtr(cl))
                cp = cl;

            if (cp == 0)
            {
                cp = s_clubPtrs.TryGetValue(personId, out long cached) ? cached : 0;
                if (cp != 0 && !IsClubPtr(cp)) { cp = 0; s_clubPtrs.Remove(personId); }
            }
            if (cp == 0)
            {
                for (int off = 0x100; off <= 0x398; off += 8)
                {
                    long val = BitConverter.ToInt64(b.Slice(off));
                    if (val < 0x10000 || val > 0x7FFFFFFFFFFF) continue;
                    if (!IsClubPtr(val)) continue;
                    cp = val;
                    if (s_clubPtrs.Count < 20000) s_clubPtrs[personId] = cp;
                    break;
                }
            }
            if (cp == 0) return;

            if (string.IsNullOrEmpty(s.ClubName))
            {
                long nf = 0;
                if (ReadI64(cp + 0xC0, out long q1)) nf = q1;
                string cn = ReadUtf8StringStruct(nf);
                if (string.IsNullOrEmpty(cn) && nf != 0 && ReadI64(nf, out long q2)) cn = ReadUtf8StringStruct(q2);
                if (!string.IsNullOrEmpty(cn)) s.ClubName = cn;
            }

            if (ReadI64(cp + 0x100, out long info) && info >= 0x10000 && info <= 0x7FFFFFFFFFFF)
            {
                var two = new byte[2];
                if (Read(info + 0x120, two))
                {
                    if (two[0] >= 1 && two[0] <= 20)
                    {
                        s.Facilities = two[0];
                        s.FacilitiesFromGame = true;
                    }
                    if (two[1] >= 1 && two[1] <= 20)
                    {
                        s.Atm = two[1];
                        s.AtmFromGame = true;
                    }
                }
            }
        }

        static bool IsClubPtr(long cl) =>
            cl >= 0x10000 && cl <= 0x7FFFFFFFFFFF && (s_clubVt == 0 || (ReadI64(cl, out long vt) && vt == s_clubVt));

        static bool ReadByteAt(long addr, out byte val)
        {
            val = 0;
            Span<byte> one = stackalloc byte[1];
            if (!Read(addr, one)) return false;
            val = one[0];
            return true;
        }

        // ---- Native season stats (object at S, self-pointer signature Q(S-32)==S+64 && Q(S-16)==S-160) ----
        // Relative to S: +0 u64 unique uid, +12 i32 club uid, +28 i32 starts, +32 i32 subApps,
        // +36 i32 minutes, +40 i32 potm, +44 i32 nonCompetitiveFlag. Verified 100% on 40/40 save pairs.
        static void TryReadNativeSeason(long B, PlayerSnapshot s)
        {
            var map = s_seasonByU;
            if (map == null || map.Count == 0) return;
            long S = 0;
            bool found = false;
            lock (s_seasonCache)
            {
                if (s_seasonCache.TryGetValue(B, out var ent)) { S = ent.S; found = true; }
            }

            byte[] buf = new byte[80]; // reads [S-32, S+48)
            if (found && Read(S - 32, buf))
            {
                if (BitConverter.ToInt64(buf, 0) != S + 64) found = false;
            }
            else if (found) found = false;

            if (!found)
            {
                // Locate full 64-bit u near B (verified at B-0x130, with window scan fallback).
                if (ReadI64(B - 0x130, out long u0) && u0 > 0 && map.TryGetValue(u0, out long s0))
                {
                    S = s0; found = true;
                }
                else
                {
                    var ub = new byte[384];
                    if (Read(B - 0x180, ub))
                    {
                        for (int i = 0; i <= 376; i += 4)
                        {
                            long cuCand = BitConverter.ToUInt32(ub, i);
                            if (cuCand == 0) continue;
                            if (map.TryGetValue(cuCand, out long sCand)) { S = sCand; found = true; break; }
                        }
                    }
                }
                if (!found) return;
                if (!Read(S - 32, buf) || BitConverter.ToInt64(buf, 0) != S + 64) return;
                lock (s_seasonCache)
                {
                    if (s_seasonCache.Count > 200000) s_seasonCache.Clear();
                    s_seasonCache[B] = (S, 0);
                }
            }

            int clubUid = BitConverter.ToInt32(buf, 44);  // S + 12
            int st = BitConverter.ToInt32(buf, 60);       // S + 28
            int sb = BitConverter.ToInt32(buf, 64);       // S + 32
            int min = BitConverter.ToInt32(buf, 68);      // S + 36
            int pm = BitConverter.ToInt32(buf, 72);       // S + 40
            int nc = BitConverter.ToInt32(buf, 76);       // S + 44
            if (!(clubUid is >= 1 and <= 100000000 && st is >= 0 and < 2000 && sb is >= 0 and < 2000
                  && min is >= 0 and < 500000 && pm is >= 0 and < 2000 && (nc == 0 || nc == 1))) return;

            s.ClubUid = clubUid;
            s.NatSt = st; s.NatSb = sb; s.NatMin = min; s.NatPm = pm; s.NatNc = nc;
        }

        static double ComputeNativeMonths(int year, int doy)
        {
            if (year < 1990 || doy < 1 || doy > 366) return 6.0;
            static bool Leap(int y) => (y % 4 == 0 && y % 100 != 0) || (y % 400 == 0);
            int jul1 = Leap(year) ? 183 : 182;
            int days = doy >= jul1 ? doy - jul1 : doy + (Leap(year - 1) ? 366 : 365) - jul1;
            return Math.Max(0.5, days / 30.44);
        }

        // Formula mirrors SaveCache.MonthlyXp / web xpEstimate.monthly.
        // cuForResultRate: pass matching club uid only when team's league W/L/N is known from cache; otherwise resultRate = 0.
        static double ComputeNativeMonthlyXp(int st, int sb, int min, int pm, int nc, int cuForResultRate, int age, out XpCalcInfo info)
        {
            int apps = st + sb;
            double avgMin = (double)min / apps;
            double baseSteps = apps * Math.Max(1, Math.Floor(avgMin / 5.0));
            var cache = s_cache;
            double lvl0 = 10, avgCa = 100, oppRep = 5000, resultRate = 0, xpW = 0, xpL = 0, xpN = 0;
            bool hasResultRate = false;
            if (cache != null && cache.HasXpCtx)
            {
                xpW = cache.XpW; xpL = cache.XpL; xpN = cache.XpN;
                if (cache.XpLevel > 0) lvl0 = cache.XpLevel;
                if (cache.XpAvgCa > 0) avgCa = cache.XpAvgCa;
                if (cache.XpOppRep > 0) oppRep = cache.XpOppRep;
                if (cuForResultRate != 0 && cache.XpN > 0) { resultRate = (cache.XpW - cache.XpL) / cache.XpN; hasResultRate = true; }
            }
            double steps = baseSteps + resultRate * apps + pm;
            bool isNc = nc != 0;
            double lvl = isNc ? 1.0 : Math.Max(1.0, lvl0);
            double F0 = (Math.Floor(avgCa / 10.0) + lvl + Math.Floor(oppRep / 500.0)) / 40.0 + 0.5;
            double F = isNc ? F0 : Math.Max(F0, 1.0);
            double r = age <= 18 ? 1.5 : age <= 20 ? 1.35 : age <= 22 ? 1.2 : 1.0;
            double xp = Math.Max(0.0, Math.Floor(F * r * steps));
            bool fromGameDate = TryReadGameDate(out int gy, out int gd);
            double months = fromGameDate ? ComputeNativeMonths(gy, gd)
                : (cache != null && cache.HasXpCtx && cache.XpMonths > 0 ? cache.XpMonths : 6.0);
            double monthly = xp / months;
            info = new XpCalcInfo
            {
                Mode = "native", St = st, Sb = sb, Apps = apps, Min = min, Pm = pm, Nc = nc, Age = age,
                AvgMin = avgMin, FloorMin5 = Math.Max(1, Math.Floor(avgMin / 5.0)), BaseSteps = baseSteps,
                LvlBase = lvl0, Lvl = lvl, AvgCa = avgCa, OppRep = oppRep,
                XpW = xpW, XpL = xpL, XpN = xpN, ResultRate = resultRate, HasResultRate = hasResultRate,
                Steps = steps, F0 = F0, F = F, R = r, RawXp = xp, Months = months, Monthly = monthly, MonthsFromGameDate = fromGameDate,
            };
            return monthly;
        }

        static XpCalcInfo BuildCacheXpDetail(SaveCache cache, CachePlayer cp, double monthly)
        {
            int apps = cp.St + cp.Sb;
            double avgMin = (double)cp.Min / apps;
            double floorMin5 = Math.Max(1, Math.Floor(avgMin / 5.0));
            double baseSteps = apps * floorMin5;
            double resultRate = cache.XpN > 0 ? (cache.XpW - cache.XpL) / cache.XpN : 0.0;
            double steps = baseSteps + resultRate * apps + cp.Pm;
            bool isNc = cp.Nc != 0;
            double lvl = isNc ? 1.0 : (cache.XpLevel > 0 ? cache.XpLevel : 1.0);
            double F0 = (Math.Floor(cache.XpAvgCa / 10.0) + lvl + Math.Floor(cache.XpOppRep / 500.0)) / 40.0 + 0.5;
            double F = isNc ? F0 : Math.Max(F0, 1.0);
            double r = cp.Age <= 18 ? 1.5 : cp.Age <= 20 ? 1.35 : cp.Age <= 22 ? 1.2 : 1.0;
            double xp = Math.Max(0.0, Math.Floor(F * r * steps));
            return new XpCalcInfo
            {
                Mode = "cache", St = cp.St, Sb = cp.Sb, Apps = apps, Min = cp.Min, Pm = cp.Pm, Nc = cp.Nc, Age = cp.Age,
                AvgMin = avgMin, FloorMin5 = floorMin5, BaseSteps = baseSteps,
                LvlBase = cache.XpLevel, Lvl = lvl, AvgCa = cache.XpAvgCa, OppRep = cache.XpOppRep,
                XpW = cache.XpW, XpL = cache.XpL, XpN = cache.XpN, ResultRate = resultRate, HasResultRate = cache.XpN > 0,
                Steps = steps, F0 = F0, F = F, R = r, RawXp = xp, Months = cache.XpMonths, Monthly = monthly, MonthsFromGameDate = false,
            };
        }

        // ---- Batched read helpers for roll-score factor replication ----
        // Almost every roll-score read touches small fields inside 1 KB object chunks. Caching aligned 1 KB chunks
        // per thread turns dozens of tiny ReadProcessMemory syscalls per object into 1-2 reads.
        const int RollChunkSize = 1024;
        const int RollCacheSlots = 16;
        [ThreadStatic] static byte[] t_rcBuf;
        [ThreadStatic] static long[] t_rcBase;
        [ThreadStatic] static bool[] t_rcValid;

        static bool RBytes(long addr, Span<byte> dst)
        {
            if (addr < 0x10000 || addr > 0x7FFFFFFFFFFF || dst.Length == 0) return false;
            long b0 = addr & ~(RollChunkSize - 1L);
            int off = (int)(addr - b0);
            if (off + dst.Length <= RollChunkSize)
            {
                int slot = (int)((b0 >> 10) & (RollCacheSlots - 1));
                if (t_rcBuf == null)
                {
                    t_rcBuf = new byte[RollChunkSize * RollCacheSlots];
                    t_rcBase = new long[RollCacheSlots];
                    t_rcValid = new bool[RollCacheSlots];
                }
                var chunk = t_rcBuf.AsSpan(slot * RollChunkSize, RollChunkSize);
                if (!t_rcValid[slot] || t_rcBase[slot] != b0)
                {
                    t_rcValid[slot] = false;
                    t_rcBase[slot] = b0;
                    if (Read(b0, chunk)) t_rcValid[slot] = true;
                }
                if (t_rcValid[slot])
                {
                    chunk.Slice(off, dst.Length).CopyTo(dst);
                    return true;
                }
            }
            if (t_rcValid != null) Array.Clear(t_rcValid);
            return Read(addr, dst);
        }

        static byte R8(long addr) { Span<byte> s = stackalloc byte[1]; return RBytes(addr, s) ? s[0] : (byte)0; }
        static ushort R16(long addr) { Span<byte> s = stackalloc byte[2]; return RBytes(addr, s) ? BitConverter.ToUInt16(s) : (ushort)0; }
        static int R32(long addr) { Span<byte> s = stackalloc byte[4]; return RBytes(addr, s) ? BitConverter.ToInt32(s) : 0; }
        static long R64(long addr) { Span<byte> s = stackalloc byte[8]; return RBytes(addr, s) ? BitConverter.ToInt64(s) : 0L; }
        static bool IsPtr(long p) => p >= 0x10000 && p <= 0x7FFFFFFFFFFF;

        // ---- Native roll_score factors (pure memory replication of game_plugin.dll RVA 0x387AE40) ----
        static void TryReadRollFactors(long B, ReadOnlySpan<byte> b, PlayerSnapshot s)
        {
            long v8 = BitConverter.ToInt64(b.Slice(8));
            int off8 = 0x2A8, off4 = 0x280;
            Span<byte> tmp = stackalloc byte[8];
            if (IsPtr(v8) && RBytes(v8 + 4, tmp))
            {
                int v4 = BitConverter.ToInt32(tmp.Slice(0, 4)), v8b = BitConverter.ToInt32(tmp.Slice(4, 4));
                if (v8b is > 0 and < 0x4000) off8 = v8b;
                if (v4 is > 0 and < 0x4000) off4 = v4;
            }
            if (off8 < 0x40 || off8 + 0x130 > b.Length) off8 = 0x2A8;

            int pro = unchecked((sbyte)b[off8 + 0x54]), amb = unchecked((sbyte)b[off8 + 0x51]);
            if (pro < 1 || pro > 20) pro = s.Pro;
            if (amb < 1 || amb > 20) amb = s.Amb;
            int det = s.Det;
            int pers = Math.Max(-4, Math.Min(16, (pro + amb + det) / 3 - 4));

            long team = BitConverter.ToInt64(b.Slice(0x130));
            long club = IsPtr(team) ? R64(team + 0x30) : 0;
            bool isFull = IsPtr(team) && IsPtr(club) && R8(team + 0x2F) == 0;

            long contract = BitConverter.ToInt64(b.Slice(off8 + 0x88));
            int listedTerm = IsPtr(contract) && (R8(contract + 0x57) & 1) != 0 ? -3 : 0;

            int morale = b[0x26C];
            int moraleTerm = (morale - 10) / 2; // C# integer division truncates toward zero, same as native

            int facTerm = 0, atmTerm = 0, capTerm = 0, m2Term = 0, m3Term = 0, m3Raw = 0, effFac = 0;
            int langInit = 0, staffRelSum = 0, teamRelSum = 0, relRawSigned = 0, relTerm = 0;
            bool langFallback = false;

            if (isFull && s_clubVt != 0 && IsClubPtr(club))
            {
                effFac = ReadFacEffCached(club);
                if (effFac > 0) facTerm = Math.Max(0, Math.Min(5, effFac / 4));
                long info = R64(club + 0x100);
                if (IsPtr(info))
                {
                    byte atmB = R8(info + 0x121);
                    if (atmB >= 1 && atmB <= 20) { s.Atm = atmB; s.AtmFromGame = true; }
                    atmTerm = (atmB - 10) / 3;
                }

                long keyPtr = B + off4 + 8;
                if (s.Ldr >= 9)
                {
                    if (R64(team + 0x88) == keyPtr) capTerm = 2;
                    else if (R64(team + 0x90) == keyPtr) capTerm = 1;
                }

                // Language / staff-relationship / club-relationship term (native RVA 0x387AF85..0x387B4C5)
                ComputeRelFactors(B, off8, team, club, ref langInit, ref staffRelSum, ref teamRelSum, ref relRawSigned, ref relTerm, ref langFallback);

                // Pure-memory team-status bonus m2 (native helper RVA 0x126BBE0) and club-status m3 when m2 == 0.
                long c18b = R64(club + 0x18), c18e = R64(club + 0x20);
                long item0 = (IsPtr(c18b) && c18e != c18b) ? R64(c18b) : 0;
                if (IsPtr(item0))
                {
                    long i30 = R64(item0 + 0x30), i50 = R64(item0 + 0x50);
                    if (i30 != 0 && i50 != 0 && Sub126BBE0(i50)) m2Term = 1;
                }
                if (m2Term == 0)
                    m3Term = ComputeM3(club, out m3Raw);
            }

            int sumRaw = isFull
                ? pers + facTerm + listedTerm + moraleTerm + atmTerm + relTerm + capTerm + m2Term + (m2Term == 0 ? m3Term : 0)
                : pers + listedTerm + moraleTerm;
            int total = Math.Max(1, Math.Min(20, sumRaw));

            s.RollNative = true;
            s.RollFullBranch = isFull;
            s.RollEffFac = effFac > 0 ? effFac : s.Facilities;
            s.RollBasePers = pers;
            s.RollFacTerm = facTerm;
            s.RollListedTerm = listedTerm;
            s.RollMoraleTerm = moraleTerm;
            s.RollAtmTerm = atmTerm;
            s.RollCapTerm = capTerm;
            s.RollM2Term = m2Term;
            s.RollM3Term = m2Term == 0 ? m3Term : 0;
            s.RollM3Raw = m3Raw;
            s.RollLangInit = langInit;
            s.RollStaffRelSum = staffRelSum;
            s.RollTeamRelSum = teamRelSum;
            s.RollRelRawSigned = relRawSigned;
            s.RollRelTerm = relTerm;
            s.RollLangFallback = langFallback;
            s.RollNativeScore = total;
        }

        // Pure memory equivalent of native RVA 0x1155D00 (exact port incl. 0x1001F0 parent mask and link-flag rules).
        static readonly Dictionary<long, (long at, int eff)> s_facEffCache = new();
        static int ReadFacEffCached(long club)
        {
            long now = Environment.TickCount64;
            lock (s_facEffCache)
            {
                if (s_facEffCache.TryGetValue(club, out var v) && now - v.at < 15000) return v.eff;
            }
            int eff = ReadFacEff(club, true, 0);
            lock (s_facEffCache)
            {
                if (s_facEffCache.Count > 5000) s_facEffCache.Clear();
                s_facEffCache[club] = (now, eff);
            }
            return eff;
        }

        static int ReadFacEff(long club, bool withChildren, int depth)
        {
            if (!IsPtr(club) || depth > 8) return 0;
            // Parent club inheritance (tail recursion in native; loop here with cycle guard)
            var seen = new HashSet<long>();
            while (seen.Add(club))
            {
                long cb = R64(club + 0x118), ce = R64(club + 0x120);
                bool validVec = IsPtr(cb) && ce > cb && (ce - cb) <= 16384;
                if ((R8(club + 0x163) & 0x10) == 0 && validVec)
                {
                    byte[] links = new byte[ce - cb];
                    if (Read(cb, links))
                    {
                        long parent = 0;
                        for (int i = 0; i + 8 <= links.Length; i += 8)
                        {
                            long r9 = BitConverter.ToInt64(links, i);
                            if (!IsPtr(r9) || R64(r9 + 8) != club) continue;
                            int t = R8(r9 + 0x30);
                            if (t <= 20 && ((0x1001F0 >> t) & 1) != 0)
                            {
                                long par = R64(r9);
                                if (IsPtr(par)) { parent = par; break; }
                            }
                        }
                        if (parent != 0) { club = parent; continue; }
                    }
                }
                break;
            }

            long info = R64(club + 0x100);
            int baseFac = IsPtr(info) ? R8(info + 0x120) : 0;
            if (!withChildren) return baseFac;

            int best = baseFac, lastAl = baseFac;
            long vb = R64(club + 0x118), ve = R64(club + 0x120);
            if (IsPtr(vb) && ve > vb && (ve - vb) <= 16384)
            {
                byte[] raw = new byte[ve - vb];
                if (Read(vb, raw))
                {
                    for (int i = 0; i + 8 <= raw.Length; i += 8)
                    {
                        long rcx = BitConverter.ToInt64(raw, i);
                        if (!IsPtr(rcx)) continue;
                        long rdi = R64(rcx), rsi = R64(rcx + 8);
                        if (!IsPtr(rdi) || !IsPtr(rsi)) continue;
                        int t = R8(rcx + 0x30);
                        if (t >= 4 && t <= 8 || t == 20) continue;
                        int flags = R32(rcx + 0x1C);
                        if (rsi == club && (flags & 0x400) != 0) lastAl = ReadFacEff(rdi, false, depth + 1) / 2;
                        if (rsi == club && (flags & 0x10000) != 0) lastAl = ReadFacEff(rdi, false, depth + 1);
                        if (rdi == club && (flags & 0x40000) != 0) lastAl = ReadFacEff(rsi, false, depth + 1);
                        sbyte sal = unchecked((sbyte)lastAl), sbpl = unchecked((sbyte)baseFac), sbest = unchecked((sbyte)best);
                        if (sal > sbpl && sal > sbest) best = lastAl & 0xFF;
                    }
                }
            }
            return best;
        }

        // Pure memory equivalent of RVA 0x126BBE0 (input is i50 = Q[item0+0x50]; native first reads c = Q[i50+0xB0]).
        static bool Sub126BBE0(long item)
        {
            if (!IsPtr(item)) return false;
            long c = R64(item + 0xB0);
            if (!IsPtr(c)) return false;
            if (R8(c + 0x4A8) == 3) return true;
            if (R64(c + 0x4F8) != 0) return true;
            if ((R8(c + 0x36) & 2) != 0) return true;
            if (R16(c + 0x39E) == 0xFFFD) return false;
            long rax = R64(c + 0x370);
            if (!IsPtr(rax)) return false;
            byte subB = R8(rax + 0x22C);
            if (subB == 3) return true;
            if (subB != 1) return false;
            int b3a6 = R8(c + 0x3A6);
            if (b3a6 >= 0x69 && b3a6 < 0x69 + 6 || b3a6 == 8) return true;
            return b3a6 >= 0x6F && b3a6 < 0x6F + 12 || b3a6 == 0x17;
        }

        // Pure memory equivalent of team-state correction m3 (native RVA 0x387B642..0x387B6D0; input helper RVA 0x1C9D6F0).
        static int ComputeM3(long club, out int rawVal)
        {
            rawVal = 0;
            long c18b = R64(club + 0x18), c18e = R64(club + 0x20);
            if (!IsPtr(c18b) || c18e == c18b) return 0;
            long item0 = R64(c18b);
            if (!IsPtr(item0)) return 0;
            long pA0 = R64(item0 + 0xA0);
            long m3obj = IsPtr(pA0) ? R64(pA0 + 0xC8) : 0;
            if (!IsPtr(m3obj)) return 0;
            int v74 = R8(m3obj + 0x74);
            if (v74 > 4 || ((0x1A >> v74) & 1) == 0) return 0;
            int raw = unchecked((sbyte)R8(m3obj + 0xCB));
            rawVal = raw;
            if (raw > 70) return 2;
            if (raw > 40) return 1;
            if (raw >= -40) return 0;
            if (raw >= -70) return -1;
            return -2;
        }

        // ---- Pure memory equivalent of native relationship check RVA 0x122BE90 ----
        static int RelTableVal(int b28)
        {
            switch (b28)
            {
                case 9: return 23; case 10: return 21; case 11: return 19; case 12: return 18;
                case 18: return 20; case 21: return 21; case 29: return 17; case 33: return 22;
                case 36: return 19; case 37: return 18; case 43: return 23;
                default: break;
            }
            if ((b28 >= 13 && b28 <= 17) || b28 == 19 || b28 == 20 || (b28 >= 22 && b28 <= 28)
                || b28 == 30 || b28 == 31 || b28 == 32 || b28 == 34 || b28 == 35 || (b28 >= 38 && b28 <= 42))
                return 100;
            return 100; // 10/21 also map to 21 via table above; all remaining default keys map to 100
        }

        static int RelCheck(long obj)
        {
            if (!IsPtr(obj)) return 0;
            long p30 = R64(obj + 0x30);
            if (IsPtr(p30))
            {
                byte b2f = R8(obj + 0x2F);
                long baseAddr = R64(p30 + (b2f == 0 ? 0xD8 : 0x170));
                if (IsPtr(baseAddr))
                {
                    int idx = R8(p30 + 0xB9);
                    long t = R64(baseAddr + idx * 8L + 0x108);
                    if (IsPtr(t))
                    {
                        int limit = R8(t + 0x884);
                        int v2c = R8(obj + 0x2C);
                        int sV2c = unchecked((sbyte)v2c);
                        int cl;
                        if (sV2c > 0 && v2c != 100) cl = v2c;
                        else
                        {
                            uint r8d = unchecked(0xFFF76B23u + (uint)R32(obj + 0xC));
                            if (r8d < 2) cl = 0x15;
                            else
                            {
                                int b28 = R8(obj + 0x28);
                                cl = RelTableVal(b28);
                            }
                        }
                        return (cl > 0 && cl <= limit) ? 1 : 0;
                    }
                }
            }
            int fb28 = R8(obj + 0x28);
            int d = (fb28 - 10) & 0xFF;
            if (d < 0x1C && ((0x0C800907u >> d) & 1u) != 0) return 1;
            return (fb28 == 9 || fb28 == 0x2B) ? 1 : 0;
        }

        static int Vt50Val(long obj)
        {
            if (!IsPtr(obj)) return 0;
            long vt = R64(obj);
            long fn = IsPtr(vt) ? R64(vt + 0x50) : 0;
            if (s_mod != 0 && fn - s_mod == 0x3265b0) return R8(obj + 0x26);
            if (IsPtr(fn))
            {
                Span<byte> code = stackalloc byte[8];
                if (RBytes(fn, code))
                {
                    if (code[0] == 0x0F && code[1] == 0xB6 && code[2] == 0x41 && code[4] == 0xC3) return R8(obj + code[3]);
                    if (code[0] == 0x8A && code[1] == 0x41 && code[3] == 0xC3) return R8(obj + code[2]);
                }
            }
            return 0;
        }

        static long GetInner3C0(long adj)
        {
            if (!IsPtr(adj)) return 0;
            long vt = R64(adj);
            long fn = IsPtr(vt) ? R64(vt + 0x3C0) : 0;
            if (s_mod != 0 && fn - s_mod == 0x18d29e0)
            {
                int eax = unchecked(-R32(adj - 4));
                long rdx = adj + (long)eax;
                long X = R64(adj + (long)eax - 0x100);
                if (!IsPtr(X)) return 0;
                int offX = R32(X + 8);
                return R64(offX + rdx - 0x80);
            }
            return 0;
        }

        static bool FilterItemBa0(long p)
        {
            if (!IsPtr(p)) return false;
            long adj = p + R32(R64(p) + 4);
            long rsi = GetInner3C0(adj);
            if (!IsPtr(rsi)) return false;
            long c10 = R64(rsi + 0x10);
            int bpl = (c10 != 0 && R8(c10 + 0x28) == 0) ? 1 : 0;
            int x50 = Vt50Val(rsi) & 0xFE;
            uint ux = (uint)(x50 - 2);
            if (ux <= 0x3Eu && ((0x4000000101140001UL >> (int)ux) & 1UL) != 0) return c10 != 0;
            if ((bpl | (x50 != 0x10 ? 1 : 0)) == 0) return c10 != 0;
            return R64(rsi + 0xA0) != 0;
        }

        static readonly Dictionary<long, (long at, List<long> items)> s_staffListCache = new();
        static List<long> StaffListCached(long club)
        {
            long now = Environment.TickCount64;
            lock (s_staffListCache)
            {
                if (s_staffListCache.TryGetValue(club, out var v) && now - v.at < 10000) return v.items;
            }
            var items = StaffList(club);
            lock (s_staffListCache)
            {
                if (s_staffListCache.Count > 2000) s_staffListCache.Clear();
                s_staffListCache[club] = (now, items);
            }
            return items;
        }

        static List<long> StaffList(long club)
        {
            var raw = new List<long>();
            if (!IsPtr(club)) return raw;
            long vb = R64(club + 0x78), ve = R64(club + 0x80);
            if (!IsPtr(vb) || ve <= vb || (ve - vb) > 8 * 1024) return raw;
            byte[] buf = new byte[ve - vb];
            if (!Read(vb, buf)) return raw;
            int count = buf.Length / 8;
            var ptrs = new long[count];
            for (int i = 0; i < count; i++) ptrs[i] = BitConverter.ToInt64(buf, i * 8);

            long gobj = s_mod != 0 ? R64(s_mod + 0x58D9628) : 0;
            bool flagOk = IsPtr(gobj) && (R8(gobj + 0x5A) & 4) != 0;
            byte ba = R8(club + 0xBA);
            foreach (long p in ptrs)
            {
                if (!IsPtr(p)) continue;
                if (!flagOk || ba != 0 || FilterItemBa0(p)) raw.Add(p);
            }
            return raw;
        }

        static void ComputeRelFactors(long B, int off8, long team, long club,
            ref int langInit, ref int staffRelSum, ref int teamRelSum, ref int relRawSigned, ref int relTerm, ref bool langFallback)
        {
            long langKey = 0, item0 = 0;
            long c18b = R64(club + 0x18), c18e = R64(club + 0x20);
            if (IsPtr(c18b) && c18e != c18b) item0 = R64(c18b);
            if (IsPtr(item0))
            {
                long p80 = R64(item0 + 0x80);
                if (IsPtr(p80))
                {
                    long vtp = R64(p80);
                    if (IsPtr(vtp)) langKey = p80 + R32(vtp + 4);
                }
                else langFallback = true;
            }
            else langFallback = true;
            if (langKey == 0) langFallback = true;

            // Player language vector: 16-byte entries (key +0, type +0xB, flag +0xC)
            long vp = R64(B + off8 + 0x58);
            long lb = IsPtr(vp) ? R64(vp) : 0, le = IsPtr(vp) ? R64(vp + 8) : 0;
            long[] lkeys = Array.Empty<long>(); byte[] ltypes = Array.Empty<byte>(), lflags = Array.Empty<byte>();
            int nLang = 0;
            if (IsPtr(lb) && le > lb && (le - lb) % 16 == 0 && (le - lb) <= 16 * 4096)
            {
                byte[] raw = new byte[le - lb];
                if (Read(lb, raw))
                {
                    nLang = raw.Length / 16;
                    lkeys = new long[nLang]; ltypes = new byte[nLang]; lflags = new byte[nLang];
                    for (int i = 0; i < nLang; i++)
                    {
                        int b0 = i * 16;
                        lkeys[i] = BitConverter.ToInt64(raw, b0);
                        ltypes[i] = raw[b0 + 11];
                        lflags[i] = raw[b0 + 12];
                    }
                }
            }

            int li = 0; bool foundLang1 = false;
            for (int i = 0; i < nLang; i++)
            {
                if (lkeys[i] == langKey && ltypes[i] == 1)
                {
                    li = 3;
                    if (lflags[i] != 0) foundLang1 = true;
                    break;
                }
            }
            if (!foundLang1)
            {
                li = 0;
                for (int i = 0; i < nLang; i++)
                {
                    if (lkeys[i] == langKey && ltypes[i] == 2)
                    {
                        li = lflags[i] != 0 ? -3 : 0;
                        break;
                    }
                }
            }
            langInit = li;

            int r14b = IsPtr(team) ? ((RelCheck(team) ^ 1) & 0xFF) : 1;
            int staffSum = 0;
            var staffItems = StaffListCached(club);
            foreach (long p in staffItems)
            {
                if (!IsPtr(p)) continue;
                long vt = R64(p);
                if (!IsPtr(vt)) continue;
                int offB8 = R32(vt + 8);
                long r15 = R64(p + (long)offB8 + 0x80);
                bool skip;
                if (IsPtr(r15))
                {
                    int v50 = Vt50Val(r15);
                    long c10 = R64(r15 + 0x10);
                    if (v50 >= 2 && c10 != 0) skip = r14b == RelCheck(c10);
                    else skip = r14b == 0;
                }
                else skip = r14b == 0;
                if (skip) continue;

                long keyR8 = p + R32(vt + 4);
                bool m1Hit = false;
                for (int i = 0; i < nLang; i++)
                {
                    if (lkeys[i] == keyR8 && ltypes[i] == 1)
                    {
                        if (lflags[i] != 0) m1Hit = true;
                        break;
                    }
                }
                int Val20()
                {
                    int v;
                    if (IsPtr(r15)) v = Vt50Val(r15);
                    else
                    {
                        long alt = R64(p + (long)offB8 + 0x88);
                        long inner = IsPtr(alt) ? R64(alt) : 0;
                        v = IsPtr(inner) ? Vt50Val(inner) : 0;
                    }
                    return (v & 0xFE) == 0x14 ? 1 : 0;
                }
                if (m1Hit) staffSum += Val20() == 1 ? 2 : 1;
                else
                {
                    for (int i = 0; i < nLang; i++)
                    {
                        if (lkeys[i] == keyR8 && ltypes[i] == 2)
                        {
                            if (lflags[i] != 0) staffSum -= (Val20() == 1 ? 2 : 1);
                            break;
                        }
                    }
                }
            }
            staffRelSum = staffSum;

            int teamSum = 0;
            long t38 = IsPtr(team) ? R64(team + 0x38) : 0, t40 = IsPtr(team) ? R64(team + 0x40) : 0;
            if (IsPtr(t38) && t40 > t38 && (t40 - t38) <= 8 * 4096 && nLang > 0)
            {
                byte[] tbuf = new byte[t40 - t38];
                if (Read(t38, tbuf))
                {
                    int cnt = tbuf.Length / 8;
                    for (int k = 0; k < cnt; k++)
                    {
                        long r9p = BitConverter.ToInt64(tbuf, k * 8);
                        long key3 = 0;
                        if (IsPtr(r9p))
                        {
                            long r9p8 = R64(r9p + 8);
                            if (IsPtr(r9p8)) key3 = r9p + R32(r9p8 + 4) + 8;
                        }
                        int addv = 0; bool got = false;
                        for (int i = 0; i < nLang; i++)
                        {
                            if (lkeys[i] == key3 && ltypes[i] == 1)
                            {
                                if (lflags[i] != 0) { addv = 1; got = true; }
                                break;
                            }
                        }
                        if (!got)
                        {
                            for (int i = 0; i < nLang; i++)
                            {
                                if (lkeys[i] == key3 && ltypes[i] == 2)
                                {
                                    addv = lflags[i] != 0 ? -1 : 0;
                                    break;
                                }
                            }
                        }
                        teamSum += addv;
                    }
                }
            }
            teamRelSum = teamSum;
            int totalR13 = li + staffSum + teamSum;
            relRawSigned = unchecked((sbyte)(totalR13 & 0xFF));
            relTerm = Math.Max(-5, Math.Min(5, relRawSigned));
        }

        static bool IsPlayer(ReadOnlySpan<byte> b, int at, int kind, int id) =>
            BitConverter.ToInt64(b.Slice(at)) == s_playerVt[kind] &&
            BitConverter.ToInt64(b.Slice(at + AttrAt)) == s_attrVt &&
            BitConverter.ToInt64(b.Slice(at + s_personAt[kind])) == s_personVt[kind] &&
            (id < 0 || (BitConverter.ToInt32(b.Slice(at + s_personAt[kind] + IdAt)) & 0xFFFFFF) == id);

        static void SetStatus(string st, bool alwaysLog = false)
        {
            Status = st;
            if (st != s_lastLoggedStatus || alwaysLog)
            {
                s_lastLoggedStatus = st;
                if (st.Contains("not loaded") || st.Contains("not found") || st.Contains("failed"))
                    Plugin.L.LogInfo("[index] " + st + " (will retry automatically)");
                else
                    Plugin.L.LogInfo("[index] " + st);
            }
        }

        // Called from Driver's 1-second slow tick: keeps retrying until game_plugin.dll is loaded and players are indexed.
        static int s_smallRetries;

        internal static void Maintain()
        {
            if (s_busy) return;
            // Never scan 6 GB of memory on the main menu before a save is loaded:
            // the game date global is only valid once a career is active.
            if (!TryReadGameDate(out _, out _)) return;
            long now = Environment.TickCount64;

            // Detect save reload (old player blocks freed/reallocated) by sampling cached B pointers.
            var idx = s_index;
            if (idx != null && idx.Count >= 50000 && now >= s_nextSampleCheck)
            {
                s_nextSampleCheck = now + 30_000;
                int sampled = 0, bad = 0;
                foreach (var kv in idx)
                {
                    if (sampled >= 16) break;
                    sampled++;
                    if (!ReadI64(kv.Value.p, out long vt) || (vt != s_playerVt[0] && vt != s_playerVt[1])) { bad++; continue; }
                    if (!ReadI32(kv.Value.p + s_personAt[kv.Value.kind] + IdAt, out int rid) || (rid & 0xFFFFFF) != kv.Key) bad++;
                }
                if (sampled >= 8 && bad * 4 >= sampled * 3)
                {
                    Plugin.L.LogInfo("[index] Cached player blocks invalidated (likely save reload); rebuilding index.");
                    s_smallRetries = 0;
                    RequestBuild(true, force: true);
                    return;
                }
            }

            if (Count < 50000 && s_smallRetries < 8 && now >= s_nextEmptyRetry)
            {
                s_smallRetries++;
                s_nextEmptyRetry = now + 45_000;
                RequestBuild(true);
            }
        }
        static long s_nextSampleCheck;

        static void RequestBuild(bool stale, bool force = false)
        {
            if (s_busy) return;
            long now = Environment.TickCount64;
            if (!force && now - Interlocked.Read(ref s_lastBuild) < Logic.RebuildDelayMs(stale, Count, s_previousIndexed)) return;
            Interlocked.Exchange(ref s_lastBuild, now);
            s_busy = true;
            new Thread(Build) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "FM27 GrowthOverlay index" }.Start();
        }

        static void Build()
        {
            var started = Environment.TickCount64;
            try
            {
                if (!TryReadGameDate(out _, out _))
                {
                    SetStatus("waiting for career load");
                    return;
                }
                if (s_personVt[0] == 0 && !FindClasses()) return; // game_plugin.dll may not be loaded yet; Maintain() retries
                if (!TryReadGameDate(out _, out _))
                {
                    SetStatus("waiting for career load");
                    return;
                }
                SetStatus("indexing players...");
                var index = new Dictionary<int, (long, int)>(400_000);
                var seasonCands = new List<(long u, long sAddr, long tag)>(130_000);
                var tagVotes = new Dictionary<long, int>(16);
                var buf = new Span<byte>(s_mem, ChunkSize);
                var block = new Span<byte>(s_mem + ChunkSize + BlockLength, BlockLength);
                var hits = new List<int>();
                long scanned = 0;
                int regionsCount = 0;
                int k0 = 0, k1 = 0;
                foreach (var (start, size) in Regions())
                {
                    regionsCount++;
                    if (start < MemEnd && start + size > MemStart) continue;
                    for (long off = 0; off < size; off += ChunkSize)
                    {
                        int len = (int)Math.Min(ChunkSize, size - off);
                        long chunk = start + off;
                        var data = buf.Slice(0, len);
                        if (!Read(chunk, data)) continue;
                        scanned += len;
                        if ((scanned & 0x7FFFFFF) == 0) Thread.Sleep(2); // yield to FM main thread
                        for (int kind = 0; kind < s_class.Length; kind++)
                        {
                            if (s_personVt[kind] == 0) continue;
                            int personAt = s_personAt[kind];
                            hits.Clear();
                            MemoryScan.FindQwords(data, s_personVt[kind], hits);
                            foreach (int h in hits)
                            {
                                int at = h - personAt;
                                if (at >= 0 && h + 0x10 <= len)
                                {
                                    if (IsPlayer(data, at, kind, -1))
                                    {
                                        int key = BitConverter.ToInt32(data.Slice(h + IdAt)) & 0xFFFFFF;
                                        if (!index.ContainsKey(key)) { if (kind == 0) k0++; else k1++; }
                                        index[key] = (chunk + at, kind);
                                    }
                                }
                                else if (at >= 0 && Read(chunk + at, block.Slice(0, personAt + 0x10)) && IsPlayer(block, 0, kind, -1))
                                {
                                    int key = BitConverter.ToInt32(block.Slice(personAt + IdAt)) & 0xFFFFFF;
                                    if (!index.ContainsKey(key)) { if (kind == 0) k0++; else k1++; }
                                    index[key] = (chunk + at, kind);
                                }
                            }
                        }

                        // Also locate native season-stats summary records via two fixed self-pointers:
                        // Q(S-32) == S+64 and Q(S-16) == S-160 (ASLR-independent structural invariant).
                        var longs = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(data);
                        int nl = longs.Length;
                        for (int qi = 5; qi < nl - 12; qi++)
                        {
                            long sAddr = chunk + (long)qi * 8 + 32;
                            if (longs[qi] != sAddr + 64) continue;
                            if (longs[qi + 2] != sAddr - 160) continue;
                            int bOff = (qi + 4) * 8;
                            ulong u = BitConverter.ToUInt64(data.Slice(bOff, 8));
                            int cu = BitConverter.ToInt32(data.Slice(bOff + 12, 4));
                            int nc = BitConverter.ToInt32(data.Slice(bOff + 44, 4));
                            if (u == 0 || cu < 1 || cu > 100000000 || (nc != 0 && nc != 1)) continue;
                            long tag = longs[qi - 1]; // Q(S-40)
                            seasonCands.Add(((long)u, sAddr, tag));
                            tagVotes.TryGetValue(tag, out int tv); tagVotes[tag] = tv + 1;
                        }
                    }
                }
                if (tagVotes.Count > 0)
                {
                    long bestTag = 0; int bestCnt = 0;
                    foreach (var kv in tagVotes) if (kv.Value > bestCnt) { bestCnt = kv.Value; bestTag = kv.Key; }
                    if (bestCnt > 500)
                    {
                        var mapU = new Dictionary<long, long>(seasonCands.Count + 1024);
                        foreach (var (u, sAddr, tag) in seasonCands)
                            if (tag == bestTag) mapU[u] = sAddr;
                        s_seasonByU = mapU;
                        lock (s_seasonCache) s_seasonCache.Clear();
                        Plugin.L.LogInfo($"[index] Native season stats indexed: {mapU.Count} records (tag 0x{bestTag:X})");
                    }
                }

                s_previousIndexed = Count;
                s_index = index;
                Interlocked.Increment(ref s_ready);
                SetStatus($"{index.Count} players indexed, {(s_seasonByU?.Count ?? 0)} season-stat records (k0={k0}, k1={k1}, {regionsCount} regions, {scanned >> 20} MB scanned in {(Environment.TickCount64 - started) / 1000.0:0.0} s)", true);
            }
            catch (Exception e)
            {
                SetStatus("index failed: " + e.Message);
                Plugin.L.LogError($"[index] {e}");
            }
            finally { s_busy = false; }
        }

        static bool FindClasses()
        {
            Status = "finding FM classes...";
            long mod = (long)GetModuleHandleW("game_plugin.dll");
            if (mod == 0) { SetStatus("game_plugin.dll not loaded yet"); return false; }
            var secs = Sections(mod);
            long person = MemoryScan.FindVtable(secs, mod, "ACTUAL_PLAYER", 0x288);
            long player = MemoryScan.FindVtable(secs, mod, "ACTUAL_PLAYER", 0);
            long attr = MemoryScan.FindVtable(secs, mod, "PLAYING_DATA", 0);
            if (person == 0 || player == 0 || attr == 0)
            {
                SetStatus($"FM classes not found in this build (person {person:X}, player {player:X}, attr {attr:X})");
                Plugin.L.LogError(Status);
                return false;
            }
            long staffPerson = MemoryScan.FindVtable(secs, mod, s_class[1], s_personAt[1]);
            long staffPlayer = MemoryScan.FindVtable(secs, mod, s_class[1], 0);
            if (staffPerson == 0 || staffPlayer == 0)
                Plugin.L.LogWarning($"{s_class[1]} not found in this build; some players may show no label.");
            else { s_playerVt[1] = staffPlayer; s_personVt[1] = staffPerson; }
            s_playerVt[0] = player;
            s_attrVt = attr;
            s_personVt[0] = person;
            s_mod = mod;
            try { s_clubVt = MemoryScan.FindVtable(secs, mod, "CLUB", 0); } catch { s_clubVt = 0; }
            Plugin.L.LogInfo($"FM classes found: person 0x{person - mod:X} player 0x{player - mod:X} attr 0x{attr - mod:X} clubVt={(s_clubVt != 0 ? "0x" + (s_clubVt - mod).ToString("X") : "none")}");
            return true;
        }

        static List<Section> Sections(long mod)
        {
            var list = new List<Section>();
            if (!ReadI32(mod + 0x3C, out var peAt)) return list;
            long pe = mod + peAt;
            Span<byte> head = stackalloc byte[24];
            if (!Read(pe, head)) return list;
            int count = BitConverter.ToUInt16(head.Slice(6)), optSize = BitConverter.ToUInt16(head.Slice(20));
            var table = new byte[count * 40];
            if (!Read(pe + 24 + optSize, table)) return list;
            for (int i = 0; i < count; i++)
            {
                int size = BitConverter.ToInt32(table, i * 40 + 8), va = BitConverter.ToInt32(table, i * 40 + 12);
                uint flags = BitConverter.ToUInt32(table, i * 40 + 36);
                if (size <= 0 || size > 160 << 20 || (flags & 0x40000000) == 0) continue;
                var data = new byte[size];
                for (int o = 0; o < size; o += 1 << 20)
                    Read(mod + va + o, data.AsSpan(o, Math.Min(1 << 20, size - o)));
                list.Add(new Section(mod + va, data));
            }
            return list;
        }

        static bool IsReadableProtect(uint prot)
        {
            if ((prot & 0x100) != 0) return false; // PAGE_GUARD
            switch (prot & 0xFF)
            {
                case 0x02: // PAGE_READONLY
                case 0x04: // PAGE_READWRITE
                case 0x08: // PAGE_WRITECOPY
                case 0x20: // PAGE_EXECUTE_READ
                case 0x40: // PAGE_EXECUTE_READWRITE
                case 0x80: // PAGE_EXECUTE_WRITECOPY
                    return true;
                default:
                    return false;
            }
        }

        static List<(long start, long size)> Regions()
        {
            var list = new List<(long, long)>();
            long addr = 0x10000;
            while (VirtualQuery((IntPtr)addr, out var m, (IntPtr)sizeof(MBI)) != IntPtr.Zero)
            {
                long size = (long)m.RegionSize;
                if (size <= 0) break;
                // Include MEM_PRIVATE (0x20000) and MEM_MAPPED (0x40000) — FM's DB arena can live in mapped or copy-on-write heaps.
                // Skip MEM_IMAGE (0x1000000) (DLL/EXE code) and non-readable pages.
                if (m.State == 0x1000 && (m.Type == 0x20000 || m.Type == 0x40000) && IsReadableProtect(m.Protect))
                    list.Add(((long)m.BaseAddress, size));
                long next = (long)m.BaseAddress + size;
                if (next <= addr) break;
                addr = next;
            }
            return list;
        }

        static bool Read(long addr, Span<byte> dst)
        {
            int len = dst.Length;
            long r;
            fixed (byte* d = dst)
                r = ReadProcessMemory(s_proc, (IntPtr)addr, d, (IntPtr)len, out var n) && (long)n == len ? 1 : 0;
            Interlocked.Increment(ref s_rpmCalls);
            Interlocked.Add(ref s_rpmBytes, len);
            return r == 1;
        }

        static bool ReadI32(long addr, out int v) { int x; bool ok = Read(addr, new Span<byte>(&x, 4)); v = x; return ok; }

        [StructLayout(LayoutKind.Sequential)]
        struct MBI
        {
            public IntPtr BaseAddress, AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public IntPtr RegionSize;
            public uint State, Protect, Type;
        }

        [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32")] static extern IntPtr VirtualQuery(IntPtr addr, out MBI info, IntPtr length);
        [DllImport("kernel32")] static extern bool ReadProcessMemory(IntPtr process, IntPtr addr, byte* buffer, IntPtr size, out IntPtr read);
    }
}
