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
        public int Ca, Pa, Tier, Morale, Pro, Amb, Pressure, Det, Ldr;
        public bool IsGk;
        public int[] Pos, Sa;
        public int Age, Facilities;
        public double XpPoints;
        public bool AgeFromCache, XpFromSeason, FacilitiesFromCache, CacheMatched, XpNonComp;
        public string PlayerName = "", ClubName = "", XpNote = "";
        public GrowthInput GrowthInput; // exact input used for Estimate (for multi-scenario comparison)
        public double Score = -1;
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
                // e.p may be stale or failed validation; trigger a prompt background rebuild (throttled).
                RequestBuild(stale: true);
                return false;
            }
            LastMissReason = $"not-in-index (id={id}, indexed={index?.Count ?? 0}, status='{Status}')";
            RequestBuild(stale: true);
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
            s.Det = s.Sa[18]; // determination: verified 100% identical to displayed determination
            s.Ldr = Math.Max(1, Math.Min(20, Disp(b[0x187])));

            // Defaults before cache lookup
            var cfg = Plugin.S;
            s.Age = cfg.FallbackAge.Value;
            s.Facilities = cfg.Facilities.Value;
            s.XpPoints = cfg.ScenarioPoints.Value;

            var cache = s_cache;
            if (cache != null && cache.TryMatchPlayer(ca, pa, s.Pro, s.Amb, s.Tier, s.Sa, s.Pos, out var cp))
            {
                s.CacheMatched = true;
                s.PlayerName = cp.Name ?? "";
                s.ClubName = cp.ClubName ?? "";
                if (cp.Age > 0) { s.Age = cp.Age; s.AgeFromCache = true; }
                s.Facilities = cache.FacilitiesFor(cp.Cu, s.Facilities);
                s.FacilitiesFromCache = true;
                if (cp.HasSs && cp.Nc != 0) s.XpNonComp = true;
                if (cfg.UseSeasonXpForOwnPlayers.Value)
                {
                    var m = cache.MonthlyXp(cp);
                    if (m.HasValue) { s.XpPoints = m.Value; s.XpFromSeason = true; }
                }
            }
            s.XpNote = s.XpFromSeason
                ? "本队本赛季月均比赛经验估算（赛季出场步数×赛事/赛果/对手系数×年龄系数÷赛季月数，来自工作台 latest.json）"
                : (s.CacheMatched
                    ? "未取到本队赛季出场经验，使用配置情景月经验分 ScenarioPoints（外队球员或赛季初出场少）"
                    : "未匹配工作台 latest.json 缓存，使用配置默认年龄与情景月经验分（用工作台读取一次存档后可获得精确年龄）");

            s.Score = AttributeScore.ScoreOf(s.Sa, s.IsGk);
            s.GrowthInput = pa > 0 ? new GrowthInput
            {
                Ca = ca, Pa = pa, Tier = s.Tier, Age = s.Age,
                Pro = s.Pro, Amb = s.Amb, Det = s.Det, Morale = s.Morale,
                Facilities = s.Facilities, XpPoints = s.XpPoints,
            } : null;
            s.Growth = s.GrowthInput != null ? GrowthModel.Estimate(s.GrowthInput) : null;
            snap = s;
            return true;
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
            long now = Environment.TickCount64;
            // Retry periodically until the index is built and looks like a full database (not a tiny partial pass).
            // Capped so a genuinely small custom database does not rescan forever; on-screen misses still request builds.
            if (Count < 50000 && s_smallRetries < 6 && now >= s_nextEmptyRetry)
            {
                s_smallRetries++;
                s_nextEmptyRetry = now + 20_000;
                RequestBuild(true);
            }
        }

        static void RequestBuild(bool stale)
        {
            if (s_busy) return;
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref s_lastBuild) < Logic.RebuildDelayMs(stale, Count, s_previousIndexed)) return;
            Interlocked.Exchange(ref s_lastBuild, now);
            s_busy = true;
            new Thread(Build) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "FM27 GrowthOverlay index" }.Start();
        }

        static void Build()
        {
            var started = Environment.TickCount64;
            try
            {
                if (s_personVt[0] == 0 && !FindClasses()) return; // game_plugin.dll may not be loaded yet; Maintain() retries
                SetStatus("indexing players...");
                var index = new Dictionary<int, (long, int)>(400_000);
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
                    }
                }
                s_previousIndexed = Count;
                s_index = index;
                Interlocked.Increment(ref s_ready);
                SetStatus($"{index.Count} players indexed (k0={k0}, k1={k1}, {regionsCount} regions, {scanned >> 20} MB scanned in {(Environment.TickCount64 - started) / 1000.0:0.0} s)", true);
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
            Plugin.L.LogInfo($"FM classes found: person 0x{person - mod:X} player 0x{player - mod:X} attr 0x{attr - mod:X}");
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
