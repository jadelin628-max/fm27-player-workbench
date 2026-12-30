"""球员中文名：从游戏安装目录自带的语言数据库（lang_db.dat）提取中文姓名词典，
把存档里的英文球员名翻译成中文显示名。

原理
----
FM 的界面中文（包括球员、职员、俱乐部等名称）由游戏安装目录下的
`shared/data/database/db/<版本>/<版本>_fm/lang_db.dat` 提供。该文件是若干
Zstandard 帧的集合，每帧对应一种语言的一张名称表；其中中文姓名表是一张
“中文译名 <-> 拉丁写法”的对照表（例如 哈兰德 <-> Haaland、姆巴佩 <-> Mbappé）。

本模块只读取玩家自己机器上的游戏文件，不联网、不向仓库分发任何游戏数据；
提取结果只缓存在本机 work/ 目录。中文名是**按词机器翻译**，与游戏内实际显示的
中文名可能略有出入（同名多译、生僻译名等），所以界面上始终同时保留英文原名。
"""

from __future__ import annotations

import json
import math
import os
import re
import struct
import sys
import time
from collections import Counter, defaultdict
from pathlib import Path

DICT_SCHEMA = 3

# 姓在前、名在后的国家/地区（fmsave nation_id）：中国、日本、韩国
CJK_NAME_NATIONS = {55, 61, 80}

# 游戏语言库里的译名按游戏内口径选择；少数经对照游戏内显示确认的修正。
# 想补充自己的译名，可在 work/cn_overrides.json 写 {"英文词或英文全名": "中文译名"}（优先于本表）。
CN_OVERRIDES = {
    "Hao": "郝",
    "Gang": "刚",
    "Quinn": "坎",
    "Jorge": "若热",
    "Dionísio": "迪奥尼索",
    "Hayan": "哈燕",
}

_ZSTD_MAGIC = b"\x28\xb5\x2f\xfd"
_TAD_MAGIC = b"\x03\x01tad."
_CJK_RE = re.compile(r"[\u4e00-\u9fff]")


# --------------------------------------------------------------------------- 定位游戏目录

def _candidate_game_dirs():
    """可能包含游戏本体的目录（按优先级）。"""
    seen = set()

    def emit(p: Path):
        try:
            rp = p.resolve()
        except OSError:
            rp = p
        if rp in seen:
            return None
        seen.add(rp)
        return rp

    env = os.environ.get("FM27_GAME_DIR")
    if env:
        yield emit(Path(env))

    # 查看器通常就在游戏目录里（游戏目录/FM27-TierViewer），或 exe 被放在游戏目录
    if getattr(sys, "frozen", False):
        here = Path(sys.executable).resolve().parent
    else:
        here = Path(__file__).resolve().parent
    for base in (here, here.parent):
        yield emit(base)

    # Steam 安装的常见位置
    roots: list[Path] = []
    if os.name == "nt":
        try:
            import winreg

            for hive, key, value in (
                (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
            ):
                try:
                    with winreg.OpenKey(hive, key) as k:
                        p, _ = winreg.QueryValueEx(k, value)
                        if p:
                            roots.append(Path(p))
                except OSError:
                    continue
        except Exception:  # noqa: BLE001
            pass
    roots += [
        Path(r"C:\Program Files (x86)\Steam"),
        Path(r"C:\Program Files\Steam"),
        Path(r"D:\Steam"),
        Path(r"D:\steam"),
        Path(r"E:\Steam"),
    ]
    libraries: list[Path] = []
    for root in roots:
        libraries.append(root)
        vdf = root / "steamapps" / "libraryfolders.vdf"
        try:
            text = vdf.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            continue
        for m in re.finditer(r'"path"\s+"([^"]+)"', text):
            libraries.append(Path(m.group(1).replace("\\\\", "\\")))
    for lib in libraries:
        yield emit(lib / "steamapps" / "common" / "Football Manager 27")


def find_lang_db() -> Path | None:
    """返回当前游戏版本使用的 lang_db.dat（取版本号最大的数据库目录）。"""
    env = os.environ.get("FM27_LANG_DB")
    if env and Path(env).is_file():
        return Path(env)
    for game in _candidate_game_dirs():
        if game is None:
            continue
        db = game / "shared" / "data" / "database" / "db"
        if not db.is_dir():
            continue
        try:
            cands = sorted(db.glob("*/*_fm/lang_db.dat"), key=lambda p: p.parent.parent.name, reverse=True)
        except OSError:
            continue
        cands = [c for c in cands if c.is_file()]
        if cands:
            return cands[0]
    return None


# --------------------------------------------------------------------------- 解析姓名帧

def _skip_zeros(d: bytes, pos: int, limit: int = 12) -> int:
    z = 0
    n = len(d)
    while pos + z < n and d[pos + z] == 0 and z < limit:
        z += 1
    return pos + z


def _parse_name_frame(d: bytes) -> list[tuple[str, list[str]]] | None:
    """把一张“中文译名 <-> 拉丁写法”表解析为 [(中文, [别名...])]。

    不是姓名帧（或结构异常）时返回 None。
    """
    if not d.startswith(_TAD_MAGIC) or len(d) < 100_000:
        return None
    n = len(d)
    pos = 5  # 5 字节文件头（03 01 + "tad"），随后是 3 字节标签 + 长度前缀字符串
    recs: list[tuple[str, list[str]]] = []
    fails = 0
    while pos + 14 < n:
        start = pos
        pos += 3
        l1 = struct.unpack_from("<I", d, pos)[0]
        pos += 4
        if not (1 <= l1 <= 400) or pos + l1 > n:
            fails += 1
            if fails > 200:
                return None
            m = d.find(b"\xff\xff\xff\xff", start + 1)
            if m < 0:
                break
            pos = m + 4
            continue
        try:
            s1 = d[pos : pos + l1].decode("utf-8")
        except UnicodeDecodeError:
            pos = start + 1
            fails += 1
            if fails > 200:
                return None
            continue
        pos = _skip_zeros(d, pos + l1)
        aliases: list[str] = []
        ok = False
        while pos + 8 < n:
            x = struct.unpack_from("<I", d, pos)[0]
            if x == 0xFFFFFFFF:
                pos += 4
                ok = bool(aliases)
                break
            if 1 <= x <= 400 and pos + 4 + x <= n:
                try:
                    s2 = d[pos + 4 : pos + 4 + x].decode("utf-8")
                except UnicodeDecodeError:
                    s2 = None
                if s2 and all(ch.isprintable() for ch in s2):
                    aliases.append(s2)
                    pos = _skip_zeros(d, pos + 4 + x)
                    continue
            # 4 字节指针（通常不是 0xffffffff 就是文件内偏移）：记录结束
            pos += 4
            ok = bool(aliases)
            break
        if not ok:
            fails += 1
            if fails > 200:
                return None
            m = d.find(b"\xff\xff\xff\xff", start + 1)
            if m < 0:
                break
            pos = m + 4
            continue
        recs.append((s1, aliases))
    if len(recs) < 20_000:
        return None
    cjk = sum(1 for zh, _ in recs if _CJK_RE.search(zh))
    if cjk < len(recs) * 0.8:
        return None
    return recs


def _build_choice(recs: list[tuple[str, list[str]]]) -> tuple[dict[str, str], dict[str, str]]:
    """把姓名表整理成两本词典，返回 (names, short)。

    FM 的姓名表里有两类记录：
      * 单别名记录：一个单词 ↔ 一个译名（如 Haaland ↔ 哈兰德），同名多译时按出现
        次数为主、译名用字常见程度为辅选一个；这就是球员名的“零件”翻译。
      * 组合名记录（多别名）：aliases 通常是 [名, 姓(, 常用全名)] 或 [名, 姓]，中文
        是该球员的完整译名（如 Nico / Paz ↔ 尼科·帕斯）。这类记录只登记整名键，
        不能再把其中的单词拆出来污染单字词典——之前中文名与游戏不一致的主要根源。
    另外保留 short（每个词的简短译法，优先 2 字以内），用于东亚球员的名（建英、兴慜）。
    """
    single: dict[str, Counter] = defaultdict(Counter)
    full_counts: dict[str, Counter] = defaultdict(Counter)
    for zh, aliases in recs:
        if not _CJK_RE.search(zh):
            continue
        if len(aliases) == 1:
            single[aliases[0]][zh] += 1
            continue
        keys: set[str] = set()
        parts = [a.strip() for a in aliases if a and a.strip()]
        if len(parts) == 2:
            # [名, 姓]（如 Nico / Paz -> 尼科·帕斯）；若本身就是带空格的写法则直接作键
            if " " in parts[0] and " " not in parts[1]:
                keys.add(parts[0])
            elif " " in parts[1] and " " not in parts[0]:
                keys.add(parts[1])
            elif " " not in parts[0] and " " not in parts[1]:
                keys.add(f"{parts[0]} {parts[1]}")
        elif len(parts) >= 3:
            # [名, 姓, 常用名/全名]：只有最后一项才是该球员的显示名/全名（例如
            # Lamine Yamal / Nasraoui / Lamine Yamal -> 拉明·亚马尔），前两项只是零件
            if " " in parts[-1]:
                keys.add(parts[-1])
        if len(parts) == 2 and "·" not in zh:
            # 两段式记录只有带间隔号才是可靠的全名译法（避免把只译了半截的记录当整名）
            keys = set()
        for k in keys:
            full_counts[k][zh] += 1

    char_freq: Counter = Counter()
    for cs in single.values():
        for zh, n in cs.items():
            for ch in zh:
                char_freq[ch] += n

    def char_score(zh: str) -> float:
        return sum(math.log(char_freq.get(ch, 1) + 1) for ch in zh) / max(1, len(zh))

    chosen: dict[str, str] = {}
    short: dict[str, str] = {}
    for alias, cs in single.items():
        best = None
        best_score = -1e18
        for zh, cnt in cs.items():
            score = cnt + 0.55 * char_score(zh)
            if "·" in zh or "-" in zh or " " in zh:
                score -= 3.0
            if len(zh) > 6:
                score -= 2.0
            if score > best_score:
                best_score, best = score, zh
        if best:
            chosen[alias] = best
        pure = [(zh, cnt) for zh, cnt in cs.items() if _CJK_RE.search(zh) and not any(ch in zh for ch in "·- ")]
        if pure:
            pure.sort(key=lambda kv: (len(kv[0]), -kv[1], -char_score(kv[0])))
            short[alias] = pure[0][0]

    # 组合名（整名）译名：同名多条时取出现次数最多者，长译名优先保留间隔号
    for key, cs in full_counts.items():
        best = None
        best_score = -1e18
        for zh, cnt in cs.items():
            score = cnt + 0.55 * char_score(zh)
            if "·" in zh:
                score += 1.0
            if score > best_score:
                best_score, best = score, zh
        if best:
            chosen[key] = best

    chosen.update(CN_OVERRIDES)
    short.update({k: v for k, v in CN_OVERRIDES.items() if len(v) <= 3})
    return chosen, short


def _zframe_end(d: bytes, pos: int) -> int:
    """返回从 pos 开始的 Zstandard 帧的结束偏移（按帧头与块头遍历，不复制数据）。"""
    n = len(d)
    if pos + 5 > n or d[pos : pos + 4] != _ZSTD_MAGIC:
        raise ValueError("not a zstd frame")
    fhd = d[pos + 4]
    fcs_flag = fhd >> 6
    single = (fhd >> 5) & 1
    checksum = (fhd >> 2) & 1
    dict_flag = fhd & 3
    p = pos + 5
    if not single:
        p += 1
    p += (0, 1, 2, 4)[dict_flag]
    p += (1 if single else 0, 2, 4, 8)[fcs_flag]
    while True:
        if p + 3 > n:
            raise ValueError("truncated zstd block")
        hdr = d[p] | (d[p + 1] << 8) | (d[p + 2] << 16)
        last = hdr & 1
        btype = (hdr >> 1) & 3
        bsize = hdr >> 3
        p += 3
        if btype == 0 or btype == 2:
            p += bsize
        elif btype == 1:
            p += 1
        else:
            raise ValueError("reserved zstd block type")
        if last:
            break
    if checksum:
        p += 4
    if p > n:
        raise ValueError("truncated zstd frame")
    return p


def extract_name_dict(lang_db: Path, progress=None) -> tuple[dict[str, str], dict[str, str]]:
    """从 lang_db.dat 中找出中文姓名帧并构建 英文/拉丁写法 -> 中文 词典。"""
    try:
        import zstandard as zstd
    except ImportError:  # 打包环境里可能只有 backports.zstd
        from backports import zstd  # type: ignore[no-redef]

    debug = bool(os.environ.get("FM27TV_DEBUG"))
    t_start = time.time()
    data = lang_db.read_bytes()
    start = data.find(_ZSTD_MAGIC)
    if start < 0:
        raise ValueError("lang_db.dat 格式无法识别")
    pos = start
    frame_no = 0
    total = len(data)
    dctx = zstd.ZstdDecompressor()
    while pos < total:
        try:
            end = _zframe_end(data, pos)
            chunk = dctx.decompressobj().decompress(data[pos:end])
        except Exception:  # noqa: BLE001
            break
        pos = end
        frame_no += 1
        # 候选帧：较大的以 tad 开头的帧；先粗筛含中文，再解析
        if len(chunk) > 4_000_000 and chunk.startswith(_TAD_MAGIC) and _CJK_RE.search(chunk[:200_000].decode("utf-8", "ignore")):
            if progress:
                try:
                    progress(f"正在提取中文姓名词典（第 {frame_no} 帧）…")
                except Exception:  # noqa: BLE001
                    pass
            recs = _parse_name_frame(chunk)
            if recs:
                if debug:
                    print(f"[cn_names] frame {frame_no} ({len(chunk)} B) parsed {len(recs)} records in {time.time() - t_start:.1f}s", flush=True)
                return _build_choice(recs)
    raise ValueError("游戏语言数据库中未找到中文姓名表")


_EMPTY: tuple[dict[str, str], dict[str, str]] = ({}, {})


def load_name_dict(cache_dir: Path, progress=None) -> tuple[dict[str, str], dict[str, str]]:
    """带缓存地加载中文姓名词典，返回 (names, short)。

    找不到游戏语言库时返回空词典（界面回退英文名）。
    """
    cache_file = cache_dir / "name_dict.json"
    lang_db = find_lang_db()
    if lang_db is None:
        return _EMPTY
    try:
        st = lang_db.stat()
        sig = [DICT_SCHEMA, str(lang_db), st.st_size, st.st_mtime_ns]
    except OSError:
        return _EMPTY
    if cache_file.exists():
        try:
            obj = json.loads(cache_file.read_text(encoding="utf-8"))
            if obj.get("sig") == sig and isinstance(obj.get("names"), dict):
                return _with_user_overrides(cache_dir, obj["names"], obj.get("short", {}))
        except Exception:  # noqa: BLE001
            pass
    if progress:
        try:
            progress("正在从游戏语言库提取中文姓名词典…")
        except Exception:  # noqa: BLE001
            pass
    t0 = time.time()
    names, short = extract_name_dict(lang_db, progress=progress)
    try:
        cache_dir.mkdir(parents=True, exist_ok=True)
        tmp = cache_file.with_suffix(".json.tmp")
        tmp.write_text(
            json.dumps(
                {"sig": sig, "built_seconds": round(time.time() - t0, 1), "names": names, "short": short},
                ensure_ascii=False,
                separators=(",", ":"),
            ),
            encoding="utf-8",
        )
        os.replace(tmp, cache_file)
    except OSError:
        pass
    return _with_user_overrides(cache_dir, names, short)


def _with_user_overrides(cache_dir: Path, names: dict[str, str], short: dict[str, str]):
    """work/cn_overrides.json（可选）：{"英文": "中文"}，覆盖词典里任何译名。"""
    path = cache_dir / "cn_overrides.json"
    if path.is_file():
        try:
            extra = json.loads(path.read_text(encoding="utf-8"))
            if isinstance(extra, dict):
                for k, v in extra.items():
                    if isinstance(k, str) and isinstance(v, str) and k and v:
                        names[k] = v
                        if len(v) <= 3:
                            short[k] = v
        except Exception:  # noqa: BLE001
            pass
    return names, short


# --------------------------------------------------------------------------- 翻译球员名

def _tokens(text: str) -> list[str]:
    return [t for t in re.split(r"\s+", (text or "").strip()) if t]


def translate_text(
    text: str,
    names: dict[str, str],
    short: dict[str, str] | None = None,
    *,
    whole_guard: bool = False,
) -> str:
    """按词翻译一段拉丁文字姓名；查不到的词保留原文。词与词之间用 · 连接。

    short 不为空时，单个词优先取其中的“简短译法”（用于东亚球员的名）。
    whole_guard=True 时，若整串姓名命中的译名不含间隔号（多半只译了前半截），
    不采用整名匹配，改为逐词翻译。
    """
    toks = _tokens(text)
    if not toks:
        return ""
    out: list[str] = []
    i = 0
    while i < len(toks):
        matched = False
        for span in (3, 2, 1):
            if i + span <= len(toks):
                phrase = " ".join(toks[i : i + span])
                zh = names.get(phrase)
                if span == 1 and short:
                    zh = short.get(phrase) or zh
                if zh:
                    if whole_guard and span == len(toks) and span > 1 and "·" not in zh:
                        continue
                    out.append(zh)
                    i += span
                    matched = True
                    break
        if matched:
            continue
        tok = toks[i]
        i += 1
        zh = (short or {}).get(tok) or names.get(tok)
        if zh:
            out.append(zh)
            continue
        parts = [p for p in tok.split("-") if p]
        if len(parts) > 1 and any(p in names or (short and p in short) for p in parts):
            out.append("-".join((short or {}).get(p) or names.get(p, p) for p in parts))
        else:
            out.append(tok)
    return "·".join(out)


def chinese_name(
    name: str,
    names: dict[str, str],
    *,
    first: str = "",
    last: str = "",
    nation_id: int = 0,
    second_nations: tuple[int, ...] | list[int] = (),
    short: dict[str, str] | None = None,
) -> str:
    """返回球员的中文显示名；无法翻译或原名已是中文时返回空字符串。"""
    if not name or not names or _CJK_RE.search(name):
        return ""
    cjk_nation = nation_id in CJK_NAME_NATIONS or any(n in CJK_NAME_NATIONS for n in (second_nations or ()))
    if cjk_nation and first and last:
        # 东亚姓名：姓在前、名在后，通常不加间隔号（孙兴慜、久保建英、张林桐）
        last_zh = translate_text(last, names)
        first_zh = translate_text(first, names, short)
        if _CJK_RE.search(last_zh) and _CJK_RE.search(first_zh):
            cn = first_zh if first_zh.startswith(last_zh) else (last_zh + first_zh)
            if cn != name and _CJK_RE.search(cn):
                return cn
    whole = names.get(name)
    if whole and _CJK_RE.search(whole):
        if not (" " in name and "·" not in whole):
            return whole
    cn = translate_text(name, names, whole_guard=True)
    if not cn or cn == name or not _CJK_RE.search(cn):
        return ""
    return cn
