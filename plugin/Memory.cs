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
    public sealed class PlayerSnapshot
    {
        public int PersonId;
        public int Ca, Pa, Tier, Morale, Pro, Amb, Pressure, Det, Ldr;
        public bool IsGk;
        public int[] Pos, Sa;
        public int Age, Facilities;
        public double XpPoints;
        public bool AgeFromCache, AgeFromGame, XpFromSeason, FacilitiesFromCache, FacilitiesFromGame, CacheMatched, XpNonComp, NameFromGame;
        public bool XpFromNative, AtmFromGame, RollNative, RollFullBranch;
        public int NatSt, NatSb, NatMin, NatPm, NatNc, Atm, ClubUid;
        public int RollBasePers, RollFacTerm, RollListedTerm, RollMoraleTerm, RollAtmTerm, RollCapTerm, RollM2Term, RollNativeScore, RollEffFac;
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

        internal static bool TryGetSnapshot(int id, out PlayerSnapshot snap)
        {
            snap = null;
            var index = s_index;
            if (index != null && index.TryGetValue(id, out var e))
            {
                if (TryReadSnapshot(e.p, e.kind, id, out snap)) { LastMissReason = "ok"; return true; }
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
                    if (m.HasValue) { s.XpPoints = m.Value; s.XpFromSeason = true; }
                }
            }

            // Live native season stats take priority over latest.json cache when available (works for any club's player).
            if (s.NatMin > 0 && s.NatSt + s.NatSb > 0 && cfg.UseSeasonXpForOwnPlayers.Value)
            {
                s.XpPoints = ComputeNativeMonthlyXp(s.NatSt, s.NatSb, s.NatMin, s.NatPm, s.NatNc,
                    cacheCu != 0 && cacheCu == s.ClubUid ? cacheCu : 0, s.Age);
                s.XpFromSeason = true;
                s.XpFromNative = true;
            }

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
        static double ComputeNativeMonthlyXp(int st, int sb, int min, int pm, int nc, int cuForResultRate, int age)
        {
            int apps = st + sb;
            double avgMin = (double)min / apps;
            double baseSteps = apps * Math.Max(1, Math.Floor(avgMin / 5.0));
            var cache = s_cache;
            double lvl0 = 10, avgCa = 100, oppRep = 5000, resultRate = 0;
            if (cache != null && cache.HasXpCtx)
            {
                if (cache.XpLevel > 0) lvl0 = cache.XpLevel;
                if (cache.XpAvgCa > 0) avgCa = cache.XpAvgCa;
                if (cache.XpOppRep > 0) oppRep = cache.XpOppRep;
                if (cuForResultRate != 0 && cache.XpN > 0) resultRate = (cache.XpW - cache.XpL) / cache.XpN;
            }
            double steps = baseSteps + resultRate * apps + pm;
            bool isNc = nc != 0;
            double lvl = isNc ? 1.0 : Math.Max(1.0, lvl0);
            double F = (Math.Floor(avgCa / 10.0) + lvl + Math.Floor(oppRep / 500.0)) / 40.0 + 0.5;
            if (!isNc) F = Math.Max(F, 1.0);
            double r = age <= 18 ? 1.5 : age <= 20 ? 1.35 : age <= 22 ? 1.2 : 1.0;
            double xp = Math.Max(0.0, Math.Floor(F * r * steps));
            double months = TryReadGameDate(out int gy, out int gd) ? ComputeNativeMonths(gy, gd)
                : (cache != null && cache.HasXpCtx && cache.XpMonths > 0 ? cache.XpMonths : 6.0);
            return xp / months;
        }

        // ---- Native roll_score factors (pure memory replication of game_plugin.dll RVA 0x387AE40) ----
        static void TryReadRollFactors(long B, ReadOnlySpan<byte> b, PlayerSnapshot s)
        {
            long v8 = BitConverter.ToInt64(b.Slice(8));
            int off8 = 0x2A8, off4 = 0x280;
            Span<byte> tmp = stackalloc byte[8];
            if (v8 >= 0x10000 && v8 <= 0x7FFFFFFFFFFF && Read(v8 + 4, tmp))
            {
                int v4 = BitConverter.ToInt32(tmp.Slice(0, 4)), v8b = BitConverter.ToInt32(tmp.Slice(4, 4));
                if (v8b is > 0 and < 0x4000) off8 = v8b;
                if (v4 is > 0 and < 0x4000) off4 = v4;
            }

            int pro = off8 + 0x54 < b.Length ? b[off8 + 0x54] : s.Pro;
            int amb = off8 + 0x51 < b.Length ? b[off8 + 0x51] : s.Amb;
            if (pro <= 0 || amb <= 0) { pro = s.Pro; amb = s.Amb; }
            int det = s.Det;
            int pers = Math.Max(-4, Math.Min(16, (pro + amb + det) / 3 - 4));

            long team = BitConverter.ToInt64(b.Slice(0x130));
            long club = (team >= 0x10000 && team <= 0x7FFFFFFFFFFF && ReadI64(team + 0x30, out long cl)) ? cl : 0;
            bool isFull = false;
            if (team != 0 && club != 0 && ReadByteAt(team + 0x2F, out byte b2f)) isFull = b2f == 0;

            long contract = (off8 + 0x88 + 8 <= b.Length) ? BitConverter.ToInt64(b.Slice(off8 + 0x88)) : 0;
            int listedTerm = 0;
            if (contract >= 0x10000 && contract <= 0x7FFFFFFFFFFF && ReadByteAt(contract + 0x57, out byte c57))
                listedTerm = (c57 & 1) != 0 ? -3 : 0;

            int morale = b[0x26C];
            int moraleTerm = (morale - 10) / 2; // C# integer division truncates toward zero, same as native

            int facTerm = 0, atmTerm = 0, capTerm = 0, m2Term = 0, effFac = 0;
            if (isFull && s_clubVt != 0 && IsClubPtr(club))
            {
                effFac = ReadFacEff(club, true, 0);
                if (effFac > 0) facTerm = Math.Max(0, Math.Min(5, effFac / 4));
                if (ReadI64(club + 0x100, out long info) && info >= 0x10000 && info <= 0x7FFFFFFFFFFF
                    && ReadByteAt(info + 0x121, out byte atmB))
                {
                    s.Atm = atmB; s.AtmFromGame = true;
                    atmTerm = (atmB - 10) / 3;
                }

                long keyPtr = B + off4 + 8;
                if (s.Ldr >= 9)
                {
                    if (ReadI64(team + 0x88, out long capP) && capP == keyPtr) capTerm = 2;
                    else if (ReadI64(team + 0x90, out long viceP) && viceP == keyPtr) capTerm = 1;
                }

                // Pure-memory team-status bonus (native helper RVA 0x126BBE0 + 0x3DD520)
                if (ReadI64(club + 0x18, out long vBeg) && ReadI64(club + 0x20, out long vEnd) && vBeg != 0 && vEnd > vBeg
                    && ReadI64(vBeg, out long item0) && item0 >= 0x10000 && item0 <= 0x7FFFFFFFFFFF)
                {
                    if (ReadI64(item0 + 0x30, out long i30) && i30 != 0 && ReadI64(item0 + 0x50, out long i50) && i50 != 0
                        && Sub126BBE0(item0))
                        m2Term = 1;
                }
            }

            int total = isFull
                ? pers + facTerm + listedTerm + moraleTerm + atmTerm + capTerm + m2Term
                : pers + listedTerm + moraleTerm;
            total = Math.Max(1, Math.Min(20, total));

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
            s.RollNativeScore = total;
        }

        // Pure memory equivalent of native RVA 0x1155D00: inherits parent club facilities and takes max with linked clubs.
        static int ReadFacEff(long club, bool withChildren, int depth)
        {
            if (club < 0x10000 || club > 0x7FFFFFFFFFFF || depth > 6) return 0;
            long cb = 0, ce = 0;
            ReadI64(club + 0x118, out cb); ReadI64(club + 0x120, out ce);
            bool validVec = cb >= 0x10000 && cb < ce && (ce - cb) <= 1024;
            bool flag163 = ReadByteAt(club + 0x163, out byte f163) && (f163 & 0x10) != 0;

            if (!flag163 && validVec)
            {
                for (long p = cb; p < ce; p += 8)
                {
                    if (!ReadI64(p, out long e) || e < 0x10000) continue;
                    ReadI64(e + 8, out long e8);
                    if (e8 != club) continue;
                    int t = ReadByteAt(e + 0x30, out byte tb) ? tb : 0;
                    if (t == 4 || t == 5 || t == 6 || t == 7 || t == 16 || t == 20)
                    {
                        if (ReadI64(e, out long parent) && parent >= 0x10000 && parent != club)
                            return ReadFacEff(parent, true, depth + 1);
                    }
                }
            }

            int baseFac = 0;
            if (ReadI64(club + 0x100, out long info) && info >= 0x10000 && info <= 0x7FFFFFFFFFFF
                && ReadByteAt(info + 0x120, out byte bf)) baseFac = bf;
            if (!withChildren) return baseFac;

            int best = baseFac;
            Span<byte> tmp = stackalloc byte[4];
            if (validVec)
            {
                for (long p = cb; p < ce; p += 8)
                {
                    if (!ReadI64(p, out long e) || e < 0x10000) continue;
                    ReadI64(e, out long c1); ReadI64(e + 8, out long c2);
                    if (c1 < 0x10000 || c2 < 0x10000) continue;
                    int t = ReadByteAt(e + 0x30, out byte tb) ? tb : 0;
                    if ((t >= 4 && t <= 8) || t == 20) continue;
                    int flags = 0;
                    if (Read(e + 0x1C, tmp)) flags = BitConverter.ToInt32(tmp);
                    int val = ReadFacEff(c1, false, depth + 1);
                    if (c2 == club)
                    {
                        if ((flags & 0x400) != 0) val /= 2;
                        if ((flags & 0x10000) != 0) val = ReadFacEff(c1, false, depth + 1);
                    }
                    if (c1 == c2 && (flags & 0x40000) != 0) val = ReadFacEff(c2, false, depth + 1);
                    if (val > best) best = val;
                }
            }
            return best;
        }

        static bool Sub126BBE0(long item)
        {
            if (!ReadI64(item + 0xB0, out long c) || c < 0x10000 || c > 0x7FFFFFFFFFFF) return false;
            byte[] d = new byte[0x510];
            if (!Read(c, d)) return false;
            if (d[0x4A8] == 3) return true;
            if (BitConverter.ToInt64(d, 0x4F8) != 0) return false;
            if ((d[0x36] & 2) != 0) return false;
            if (BitConverter.ToUInt16(d, 0x39E) == 0xFFFD) return false;
            long rax = BitConverter.ToInt64(d, 0x370);
            if (rax < 0x10000 || rax > 0x7FFFFFFFFFFF || !ReadByteAt(rax + 0x22C, out byte subB)) return false;
            if (subB == 3) return true;
            if (subB != 1) return false;
            int b3a6 = d[0x3A6];
            if (b3a6 >= 0x69 && b3a6 < 0x69 + 6 || b3a6 == 8) return true;
            return b3a6 >= 0x6F && b3a6 < 0x6F + 12 || b3a6 == 0x17;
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
            fixed (byte* d = dst)
                return ReadProcessMemory(s_proc, (IntPtr)addr, d, (IntPtr)dst.Length, out var n) && (long)n == dst.Length;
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
