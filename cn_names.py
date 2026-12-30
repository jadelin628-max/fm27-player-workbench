"""球员中文名：从游戏安装目录自带的语言数据库（lang_db.dat）提取中文姓名词典。

原理（v4）
----------
`lang_db.dat` 中的中文姓名表由约 53 万条 CJK 记录组成，每条记录为
`u24 pool_id + u32 len + UTF-8 中文 zh + 若干字段 + 4 字节结尾字`：

* `len(aliases) == 3`：多为 `[法定名, 法定姓, 游戏显示名]`，`zh` 是该球员在游戏内显示名
  对应的官方中文译名（如 `Vinícius Júnior` → `维尼修斯·儒尼奥尔`、`Gavi` → `加维`）。
  这类记录直接建立“显示名 → 官方中文名”整名表，并按间隔号位置反推单词级译名。
* `len(aliases) == 1`：单词或复合词组译名（如 `Haaland` → `哈兰德`）。同一拉丁写法在不同
  姓名池可能有不同译法（如 `Saka` 在英格兰池译 `萨卡`、少数派译 `佐加`），因此同时维护
  全局候选权重和按姓名池（`pool_id`）的局部偏好，翻译时按球员国籍池做软优先。
* `pool_id` 与存档 `Player.nation_id` 对应（0..250 的国家行索引：中国 55、日本 61、韩国 80，
  英格兰 139、法国 143、西班牙 170、巴西 189 等）。

东亚球员（中、日、韩）按“姓 + 名”无间隔号拼接，并优先采用对应国家姓名池中的汉字写法。
词典首次提取后缓存在本机 `work/name_dict_v4.pkl`（之后加载 < 1 秒），不修改游戏文件，
也不把游戏数据上传到仓库。可在 `work/cn_overrides.json` 中写 `{"英文": "中文"}` 覆盖任意译名。
"""

from __future__ import annotations

import json
import os
import pickle
import re
import struct
import sys
import time
import unicodedata
from collections import Counter, defaultdict
from pathlib import Path

DICT_SCHEMA = 4
BUILDER_REV = "v4.1"

# 东亚“姓前名后”国家的 nation_id（存档 nations 表行索引）：中国 55、日本 61、韩国 80
CJK_NAME_NATIONS = {55, 61, 80}

# 少数经游戏内/官方中文确认的常用词级译名修正（用户可在 work/cn_overrides.json 继续覆盖）
CURATED_TOKENS = {
    "Erling": "埃尔林",
    "Ødegaard": "厄德高",
    "Odegaard": "厄德高",
    "Gavi": "加维",
    "Júnior": "儒尼奥尔",
    "Bernardo": "贝尔纳多",
    "Takefusa": "建英",
    "Muto": "武藤",
}

CURATED_FULL = {
    "Erling Haaland": "埃尔林·哈兰德",
    "Martin Ødegaard": "马丁·厄德高",
    "Jude Bellingham": "裘德·贝林厄姆",
    "Phil Foden": "菲尔·福登",
    "Bukayo Saka": "布卡约·萨卡",
    "Kylian Mbappé": "基利安·姆巴佩",
    "Mohamed Salah": "穆罕默德·萨拉赫",
    "Harry Kane": "哈里·凯恩",
    "Julián Álvarez": "胡利安·阿尔瓦雷斯",
    "Virgil van Dijk": "维吉尔·范戴克",
    "Kevin De Bruyne": "凯文·德布劳内",
}

# 用户覆盖文件名
USER_OVERRIDES_FILE = "cn_overrides.json"

_ZSTD_MAGIC = b"\x28\xb5\x2f\xfd"
_TAD_MAGIC = b"\x03\x01tad."
_CJK_RE = re.compile(r"[\u4e00-\u9fff]")
_UNPACK_I = struct.Struct("<I").unpack_from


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

    if getattr(sys, "frozen", False):
        here = Path(sys.executable).resolve().parent
    else:
        here = Path(__file__).resolve().parent
    for base in (here, here.parent):
        yield emit(base)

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


# --------------------------------------------------------------------------- 解析中文姓名帧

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


def _parse_records_exact(buf: bytes) -> list[tuple[int, str, list[str]]]:
    """精确顺序解析姓名帧，返回 CJK 记录 [(pool_id, zh, [latin...])]。

    每条记录固定消费结尾的 4 字节字（0xffffffff 哨兵或内部链指针/哈希值），下一条记录紧接其后。
    """
    n = len(buf)
    out: list[tuple[int, str, list[str]]] = []

    def parse_at(s: int):
        if s + 11 > n:
            return None
        id24 = buf[s] | (buf[s + 1] << 8) | (buf[s + 2] << 16)
        l1 = _UNPACK_I(buf, s + 3)[0]
        if not (1 <= l1 <= 200) or s + 7 + l1 > n:
            return None
        try:
            zh = buf[s + 7 : s + 7 + l1].decode("utf-8")
        except UnicodeDecodeError:
            return None
        if not zh or not all(ch.isprintable() for ch in zh):
            return None
        q = s + 7 + l1
        al: list[str] = []
        while q + 4 <= n:
            v = _UNPACK_I(buf, q)[0]
            if v == 0xFFFFFFFF:
                return q + 4, id24, zh, al
            if v == 0:
                q += 4
                continue
            if 1 <= v <= 200 and q + 4 + v <= n:
                try:
                    s2 = buf[q + 4 : q + 4 + v].decode("utf-8")
                except UnicodeDecodeError:
                    return None
                if not s2 or not all(ch.isprintable() for ch in s2):
                    return None
                al.append(s2)
                q += 4 + v
                continue
            return q + 4, id24, zh, al
        return None

    pos = 5  # 跳过 "tad" 文件头后的 3 字节表标签
    while pos < n - 11:
        r = parse_at(pos)
        if r is None:
            # 分节边界或异常字节：在有限窗口内重同步到下一个中文记录
            found = None
            for cand in range(pos + 1, min(n - 11, pos + 512)):
                r2 = parse_at(cand)
                if r2 is not None and _CJK_RE.search(r2[2]) and r2[3] and r2[1] < 65536:
                    found = cand
                    break
            if found is None:
                break
            pos = found
            continue
        if r[3] and _CJK_RE.search(r[2]):
            out.append((r[1], r[2].strip(), [a.strip() for a in r[3] if a.strip()]))
        pos = r[0]
    return out


def strip_acc(text: str) -> str:
    return "".join(c for c in unicodedata.normalize("NFKD", text) if not unicodedata.combining(c)).casefold()


def _is_clean_part_zh(zh: str) -> bool:
    return bool(zh) and bool(_CJK_RE.search(zh)) and not any(ch in zh for ch in "·- ") and len(zh) <= 6


def _pick_global(counter: Counter) -> str | None:
    best = None
    bs = -1e18
    for zh, w in counter.items():
        sc = w
        if any(ch in zh for ch in "·-"):
            sc -= 1.5
        if sc > bs:
            bs, best = sc, zh
    return best


def _pick_cjk_local(counter: Counter) -> str | None:
    """东亚姓名池局部优选：同票时优先短汉字（如 Takefusa → 建英 优于 塔克弗萨）。"""
    best = None
    bs = -1e18
    for zh, cnt in counter.items():
        clean = _is_clean_part_zh(zh)
        sc = cnt * 4.0 + (10.0 if clean and len(zh) <= 2 else (5.0 if clean and len(zh) <= 3 else 0.0)) - 0.4 * len(zh)
        if sc > bs:
            bs, best = sc, zh
    return best


def _build_dicts_from_records(recs: list[tuple[int, str, list[str]]]) -> dict:
    full_c: dict[str, Counter] = defaultdict(Counter)
    tok_c: dict[str, Counter] = defaultdict(Counter)
    nat_c: dict[int, dict[str, Counter]] = defaultdict(lambda: defaultdict(Counter))

    def add_vote(token: str, zh: str, w: float, nid: int | None) -> None:
        if not token or not zh or _CJK_RE.search(token):
            return
        tok_c[token][zh] += w
        if nid is not None and 0 <= nid <= 250:
            nat_c[nid][token][zh] += w

    for nid, zh, al in recs:
        if not al:
            continue
        if len(al) == 3:
            disp = al[2]
            full_c[disp][zh] += 1
            toks = disp.split()
            if "·" in zh and 2 <= len(toks) <= 4:
                zparts = [p for p in zh.split("·") if p]
                if len(zparts) == len(toks):
                    for t, zp in zip(toks, zparts):
                        if " " not in t and _is_clean_part_zh(zp):
                            add_vote(t, zp, 2.0, nid)
            elif " " not in disp and _is_clean_part_zh(zh):
                add_vote(disp, zh, 2.0, nid)
        elif len(al) == 2:
            key = f"{al[0]} {al[1]}"
            if "·" in zh:
                full_c[key][zh] += 1
            toks = key.split()
            if "·" in zh:
                zparts = [p for p in zh.split("·") if p]
                if len(zparts) == len(toks) and len(toks) <= 4:
                    for t, zp in zip(toks, zparts):
                        if " " not in t and _is_clean_part_zh(zp):
                            add_vote(t, zp, 1.0, nid)
        elif len(al) == 1:
            a = al[0]
            nt = len(a.split())
            if nt == 1:
                if not _is_clean_part_zh(zh):
                    continue
                add_vote(a, zh, 1.0, nid)
            elif nt <= 3:
                if "·" not in zh and len(zh) < 3:
                    continue
                # 多词组只进全局跨度词典，不混入单词按池优选
                tok_c[a][zh] += 0.6

    # 全局单词词典（不含空格短语）与全局多词组词典
    tok_single: dict[str, str] = {}
    tok_multi: dict[str, str] = {}
    for token, cs in tok_c.items():
        best = _pick_global(cs)
        if not best:
            continue
        if " " in token:
            tok_multi[token] = best
        else:
            tok_single[token] = best

    for k, v in CURATED_TOKENS.items():
        tok_single[k] = v

    # 按姓名池的稀疏覆盖表：只保存局部优选与全局不同的词，减小缓存体积
    nat_diff: dict[int, dict[str, str]] = {}
    for nid, tmap in nat_c.items():
        diff = {}
        for token, cs in tmap.items():
            if " " in token or not cs:
                continue
            if nid in CJK_NAME_NATIONS:
                local_best = _pick_cjk_local(cs)
                if local_best and (token not in tok_single or local_best != tok_single[token]):
                    diff[token] = local_best
            else:
                l_best = _pick_global(cs)
                if not l_best:
                    continue
                g_best = tok_single.get(token)
                if g_best is None:
                    diff[token] = l_best
                elif l_best != g_best:
                    # 局部候选需在全局也有相当支持度，避免把生僻错译强加给本池
                    g_w = sum(w for zh, w in tok_c[l_best].items()) if l_best in tok_c else 0.0
                    best_w = sum(tok_c.get(token, {g_best: 1.0}).values())
                    cand_w = tok_c.get(token, {}).get(l_best, 0.0)
                    ref_w = tok_c.get(token, {}).get(g_best, 1.0)
                    if cand_w >= 0.35 * ref_w or cand_w >= 4.0:
                        diff[token] = l_best
        if diff:
            nat_diff[nid] = diff
    for k in CURATED_TOKENS:
        for _nd in nat_diff.values():
            _nd.pop(k, None)

    # 去重音/小写回退表：指向最有代表性的单词译法
    acc_groups: dict[str, list[str]] = defaultdict(list)
    for token in tok_single:
        acc_groups[strip_acc(token)].append(token)
    acc_map: dict[str, str] = {}
    for na, tokens in acc_groups.items():
        best_t = max(tokens, key=lambda t: sum(tok_c[t].values()))
        acc_map[na] = tok_single[best_t]

    full_map: dict[str, str] = {}
    for k, cs in full_c.items():
        best = _pick_global(cs)
        if best and _CJK_RE.search(best):
            full_map[k] = best
    full_map.update(CURATED_FULL)

    # 东亚名（given name）全局优选：偏短汉字、过滤含分隔符译法（如 Wataru → 航 优于 瓦塔鲁）
    cjk_given: dict[str, str] = {}
    for token, cs in tok_c.items():
        if " " in token:
            continue
        best_g = None
        bs_g = -1e18
        for zh, w in cs.items():
            if "·" in zh or not _CJK_RE.search(zh):
                continue
            clean = _is_clean_part_zh(zh)
            sc = w * 2.0 + (4.0 if clean and len(zh) <= 2 else (2.5 if clean and len(zh) == 3 else -1.0)) - 1.2 * max(0, len(zh) - 2)
            if sc > bs_g:
                bs_g, best_g = sc, zh
        if best_g:
            cjk_given[token] = best_g
    for k, v in CURATED_TOKENS.items():
        cjk_given[k] = v

    return {
        "schema": DICT_SCHEMA,
        "full": full_map,
        "tok": tok_single,
        "multi": tok_multi,
        "acc": acc_map,
        "nat_diff": nat_diff,
        "cjk_given": cjk_given,
        "entries": len(full_map) + len(tok_single),
    }


def extract_name_dict(lang_db: Path, progress=None) -> dict:
    """从 lang_db.dat 中找到中文姓名帧并构建词典（返回 dict 结构）。"""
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
        if len(chunk) > 4_000_000 and chunk.startswith(_TAD_MAGIC):
            cjk_head = _CJK_RE.search(chunk[:200_000].decode("utf-8", "ignore"))
            if cjk_head:
                if progress:
                    try:
                        progress(f"正在提取中文姓名词典（第 {frame_no} 帧）…")
                    except Exception:  # noqa: BLE001
                        pass
                recs = _parse_records_exact(chunk)
                if len(recs) >= 200_000:
                    if debug:
                        print(f"[cn_names] frame {frame_no} ({len(chunk)} B) parsed {len(recs)} CJK records in {time.time() - t_start:.1f}s", flush=True)
                    return _build_dicts_from_records(recs)
    raise ValueError("游戏语言数据库中未找到中文姓名表")


# --------------------------------------------------------------------------- 加载与缓存

class NameDict:
    """内存中的姓名词典，支持按国籍池与整名翻译。"""

    __slots__ = ("full", "tok", "multi", "acc", "nat_diff", "cjk_given", "user_full", "user_tok")

    def __init__(self, raw: dict):
        self.full: dict[str, str] = raw.get("full", {})
        self.tok: dict[str, str] = raw.get("tok", {})
        self.multi: dict[str, str] = raw.get("multi", {})
        self.acc: dict[str, str] = raw.get("acc", {})
        self.nat_diff: dict[int, dict[str, str]] = raw.get("nat_diff", {})
        self.cjk_given: dict[str, str] = raw.get("cjk_given", {})
        self.user_full: dict[str, str] = {}
        self.user_tok: dict[str, str] = {}

    def __bool__(self) -> bool:
        return bool(self.tok or self.full)

    def __len__(self) -> int:
        return len(self.full) + len(self.tok)

    def lookup_token(self, token: str, nid: int = 0) -> str | None:
        if token in self.user_tok:
            return self.user_tok[token]
        nd = self.nat_diff.get(nid)
        if nd and token in nd:
            return nd[token]
        zh = self.tok.get(token)
        if zh:
            return zh
        return self.acc.get(strip_acc(token))

    def translate_phrase(self, phrase: str, nid: int = 0) -> str | None:
        """多词组跨度查询（优先匹配复合姓/带间隔号的固定词组）。"""
        zh = self.multi.get(phrase) or self.acc.get(strip_acc(phrase)) if " " not in phrase else self.multi.get(phrase)
        if not zh:
            # 复合词组也允许查单词词典中的多词键（某些键未被归类）
            nd = self.nat_diff.get(nid)
            zh = (nd or {}).get(phrase) or self.tok.get(phrase)
        return zh

    def translate_cjk_part(self, text: str, nid: int, is_given: bool = False) -> str:
        text = (text or "").strip()
        if not text:
            return ""
        if is_given and text in self.user_tok:
            zh0 = self.user_tok[text]
            if zh0 and _CJK_RE.search(zh0):
                return zh0.replace("·", "")
        if is_given and text in self.cjk_given:
            return self.cjk_given[text]
        zh = self.lookup_token(text, nid)
        if zh and _CJK_RE.search(zh) and "·" not in zh:
            return zh
        # 连字符或空格分隔的部分逐段查，去掉间隔号拼接
        pieces = [p for p in re.split(r"[\-\s']+", text) if p]
        if len(pieces) > 1:
            out = []
            ok = True
            for p in pieces:
                zp = (self.cjk_given.get(p) or self.user_tok.get(p) or self.lookup_token(p, nid)) if is_given else self.lookup_token(p, nid)
                if zp and _CJK_RE.search(zp):
                    out.append(zp.replace("·", ""))
                else:
                    ok = False
                    break
            if ok and out:
                return "".join(out)
        if zh and _CJK_RE.search(zh):
            return zh.replace("·", "")
        return ""


def _load_user_overrides(cache_dir: Path, nd: NameDict) -> None:
    path = cache_dir / USER_OVERRIDES_FILE
    if path.is_file():
        try:
            extra = json.loads(path.read_text(encoding="utf-8"))
            if isinstance(extra, dict):
                for k, v in extra.items():
                    if isinstance(k, str) and isinstance(v, str) and k.strip() and v.strip():
                        k, v = k.strip(), v.strip()
                        if " " in k:
                            nd.user_full[k] = v
                        else:
                            nd.user_tok[k] = v
        except Exception:  # noqa: BLE001
            pass


def load_name_dict(cache_dir: Path, progress=None) -> NameDict:
    """带缓存地加载中文姓名词典（首次构建后写 pickle，后续 < 1 秒加载）。

    找不到游戏语言库时返回空词典（界面回退英文名）。
    """
    cache_file = Path(cache_dir) / "name_dict_v4.pkl"
    lang_db = find_lang_db()
    if lang_db is None:
        return NameDict({})
    try:
        st = lang_db.stat()
        sig = [DICT_SCHEMA, BUILDER_REV, str(lang_db), st.st_size, st.st_mtime_ns]
    except OSError:
        return NameDict({})

    raw = None
    if cache_file.exists():
        try:
            with open(cache_file, "rb") as fh:
                obj = pickle.load(fh)
            if obj.get("sig") == sig and obj.get("dict", {}).get("schema") == DICT_SCHEMA:
                raw = obj["dict"]
        except Exception:  # noqa: BLE001
            raw = None

    if raw is None:
        if progress:
            try:
                progress("正在从游戏语言库提取中文姓名词典（首次约 10 秒，之后秒开）…")
            except Exception:  # noqa: BLE001
                pass
        raw = extract_name_dict(lang_db, progress=progress)
        try:
            Path(cache_dir).mkdir(parents=True, exist_ok=True)
            tmp = cache_file.with_suffix(".pkl.tmp")
            with open(tmp, "wb") as fh:
                pickle.dump({"sig": sig, "dict": raw}, fh, protocol=pickle.HIGHEST_PROTOCOL)
            os.replace(tmp, cache_file)
        except OSError:
            pass

    nd = NameDict(raw)
    _load_user_overrides(Path(cache_dir), nd)
    return nd


# --------------------------------------------------------------------------- 翻译球员名

def _tokens(text: str) -> list[str]:
    return [t for t in re.split(r"\s+", (text or "").strip()) if t]


def chinese_name(
    name: str,
    nd: NameDict | None,
    *,
    first: str = "",
    last: str = "",
    nation_id: int = 0,
    second_nations: tuple[int, ...] | list[int] = (),
) -> str:
    """返回球员的中文显示名；无法翻译或原名已是中文时返回空字符串。"""
    if not name or not nd or _CJK_RE.search(name):
        return ""
    name = name.strip()
    if name in nd.user_full:
        return nd.user_full[name]

    cjk_nat = nation_id in CJK_NAME_NATIONS
    cjk_second = any(n in CJK_NAME_NATIONS for n in (second_nations or ()))

    whole = nd.full.get(name)
    if whole and _CJK_RE.search(whole):
        if "·" in whole or " " not in name or cjk_nat or cjk_second:
            return whole

    # 东亚姓名：姓 + 名（无间隔号），优先对应国家姓名池中的汉字写法
    if cjk_nat or (cjk_second and nation_id not in CJK_NAME_NATIONS):
        cn_pool = nation_id if cjk_nat else next(n for n in second_nations if n in CJK_NAME_NATIONS)
        f_src = first or (_tokens(name)[0] if _tokens(name) else "")
        l_src = last or (_tokens(name)[-1] if len(_tokens(name)) > 1 else "")
        # 若存档 name 本身已是“姓 名”（常见中国球员），按 last 字段优先仍最稳；last 为空时回退尾词
        last_zh = nd.translate_cjk_part(l_src, cn_pool, is_given=False)
        first_zh = nd.translate_cjk_part(f_src, cn_pool, is_given=True)
        # 仅双方都像东亚汉字名（姓≤3字、名≤2字）时才做无间隔号拼接，避免归化外援名字连成长串
        if last_zh and first_zh and _is_clean_part_zh(last_zh) and _is_clean_part_zh(first_zh) and len(last_zh) <= 3 and len(first_zh) <= 2:
            return last_zh + first_zh

    # 一般拉丁姓名：按 3/2/1 词组最长匹配翻译显示名 p.name
    toks = _tokens(name)
    out: list[str] = []
    i = 0
    while i < len(toks):
        matched = False
        for span in (3, 2):
            if i + span <= len(toks):
                phrase = " ".join(toks[i : i + span])
                zh = nd.multi.get(phrase) or nd.lookup_token(phrase, nation_id)
                if zh and zh != phrase and _CJK_RE.search(zh):
                    # 多词跨度必须含间隔号（复合姓/固定译法），避免把“名+姓”错配成半截译名
                    if "·" in zh:
                        out.append(zh)
                        i += span
                        matched = True
                        break
        if matched:
            continue
        tok = toks[i]
        zh = nd.lookup_token(tok, nation_id)
        if zh and zh != tok and _CJK_RE.search(zh):
            out.append(zh)
            i += 1
            continue
        parts = [p for p in tok.split("-") if p]
        if len(parts) > 1 and any(nd.lookup_token(p, nation_id) for p in parts):
            out.append("-".join(nd.lookup_token(p, nation_id) or p for p in parts))
        else:
            out.append(tok)
        i += 1

    cn = "·".join(out)
    if not cn or cn == name or not _CJK_RE.search(cn):
        return ""
    return cn
