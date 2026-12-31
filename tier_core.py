"""FM27 球员隐藏档位（Progression Factor）读取核心。

原理（社区逆向结论，已在 FM27 27.2.1 存档上实测验证）：
  存档 game_db 段中，每位球员的记录以 CA 字段开头：
    +0  uint16  CA（当前能力）
    +2  int16   PA（潜在能力；负数表示随机潜力范围码）
    +7  uint8   档位 0..5（0 = 尚未掷骰；1..5 = 该球员的 CA 上限档位）
  档位 1..5 分别把 CA 上限压到 PA 的 70% / 75% / 85% / 95% / 100%。

本模块只读取存档副本（绝不修改原存档）。
"""

from __future__ import annotations

import json
import os
import shutil
import sys
import time
import warnings
from collections import Counter, defaultdict
from datetime import date, datetime
from pathlib import Path

import cn_names


def _app_dir() -> Path:
    """工作数据目录：源码运行取脚本目录；PyInstaller 打包后取 exe 所在目录（便携，缓存/快照跟着 exe 走）。"""
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parent


APP_DIR = _app_dir()
WORK_DIR = APP_DIR / "work"
SNAPSHOT_DIR = APP_DIR / "snapshots"
CACHE_FILE = WORK_DIR / "latest.json"
CACHE_BACKUP = WORK_DIR / "latest.json.bak"

DATA_SCHEMA = 6  # 2: 属性打分；3: 位置熟练度/合同/身价/赛季统计/最近一场；4: 中文名 cn；5: 梯队 sq；6: nid/并行读档
APP_VERSION = "1.1.0"  # 与插件 Plugin.Version 及 GitHub Release 标签 v1.1.0 保持一致

# fmsave TeamType 枚举名 → 前端使用的梯队标识
TEAM_KINDS = {
    "FIRST_TEAM": "first",
    "U21": "u21",
    "U18": "u18",
    "U23": "u23",
    "U19": "u19",
    "U20": "u20",
    "RESERVES": "reserves",
    "B_TEAM": "b",
    "C_TEAM": "c",
}

# fmsave Player.positions 的字段顺序
POSITION_KEYS = ("gk", "sw", "dl", "dc", "dr", "dm", "ml", "mc", "mr", "aml", "amc", "amr", "stc", "wbl", "wbr")


def _enum_name(coded) -> str | None:
    """从 fmsave CodedValue / Enum 取枚举名（如 STAR_PLAYER / FULL_TIME）。"""
    if coded is None:
        return None
    label = getattr(coded, "label", coded)
    name = getattr(label, "name", None)
    if name:
        return str(name)
    try:
        return str(label).split(".")[-1]
    except Exception:  # noqa: BLE001
        return str(label)


def _safe_call(fn, default):
    try:
        return fn()
    except Exception:  # noqa: BLE001
        return default


# 由参赛俱乐部平均声望估算赛事级别（1–20，用于比赛经验 F 估算，非官方值）
def _level_from_avg_rep(avg_rep: float) -> int:
    if not avg_rep or avg_rep <= 0:
        return 1
    return max(1, min(20, int(round(avg_rep / 400.0))))

TIER_CAP = {1: 0.70, 2: 0.75, 3: 0.85, 4: 0.95, 5: 1.00}
TIER_CAP_TEXT = {1: "70%", 2: "75%", 3: "85%", 4: "95%", 5: "100%"}

# 《球员打分权重 v20261225 新版本》中权重非零的 23 项属性，顺序与前端 SCORE_ATTRS 一致。
# 取值全部为 1–20 显示属性；抗压取自隐藏性格 personality.pressure，弱势脚取左右脚较低值。
SCORE_ATTR_NAMES = (
    "pace", "acceleration", "stamina", "jumping_reach",
    "pressure", "anticipation", "concentration", "work_rate",
    "strength", "balance", "finishing", "dribbling",
    "consistency", "agility", "composure", "vision",
    "long_shots", "weaker_foot", "determination", "decisions",
    "heading", "important_matches", "first_touch",
)

# --------------------------------------------------------------------------- 存档发现

def _documents_dir() -> Path | None:
    """Windows 的“文档”已知文件夹（用户可能把文档重定向到其它盘，例如 D:）。"""
    if os.name == "nt":
        try:
            import winreg

            with winreg.OpenKey(
                winreg.HKEY_CURRENT_USER,
                r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
            ) as k:
                val, _ = winreg.QueryValueEx(k, "Personal")
            path = Path(os.path.expandvars(val))
            if path.is_dir():
                return path
        except Exception:  # noqa: BLE001
            pass
    for cand in (Path.home() / "Documents", Path.home() / "OneDrive" / "Documents"):
        if cand.is_dir():
            return cand
    return None


def _xml_value(path: Path, node: str = "string", key: str = "id", want: str = "value") -> str | None:
    try:
        import xml.etree.ElementTree as ET

        root = ET.parse(path).getroot()
        for el in root.iter(node):
            if el.get(key) == want and el.get("value"):
                return el.get("value")
    except Exception:  # noqa: BLE001
        pass
    return None


def _fm_prefs_dir() -> Path | None:
    """%LOCALAPPDATA%\\Sports Interactive\\Football Manager 27\\Preferences\\version N"""
    base = os.environ.get("LOCALAPPDATA")
    if not base:
        return None
    prefs = Path(base) / "Sports Interactive" / "Football Manager 27" / "Preferences"
    if not prefs.is_dir():
        return None
    vers = [p for p in prefs.iterdir() if p.is_dir()]
    vers.sort(key=lambda p: int("".join(ch for ch in p.name if ch.isdigit()) or 0), reverse=True)
    return vers[0] if vers else None


def _save_dir_candidates() -> list[Path]:
    cands: list[Path] = []

    def add(p: Path | None):
        if p is not None and p not in cands:
            cands.append(p)

    # 1) 游戏内“用户数据文件夹”设置（玩家可能改到其它盘，如 D:////Sports Interactive）
    prefs = _fm_prefs_dir()
    if prefs is not None:
        loc = _xml_value(prefs / "user_data_location.xml")
        if loc:
            p = Path(loc)
            add(p if p.name.lower() == "games" else p / "games")
        last = _xml_value(prefs / "last_saved_career.xml")
        if last:
            add(Path(last).parent)
    # 2) 默认：文档\Sports Interactive\Football Manager 27\games
    docs = _documents_dir()
    if docs is not None:
        add(docs / "Sports Interactive" / "Football Manager 27" / "games")
    add(Path.home() / "Documents" / "Sports Interactive" / "Football Manager 27" / "games")
    add(Path.home() / "OneDrive" / "Documents" / "Sports Interactive" / "Football Manager 27" / "games")
    add(Path.home() / "OneDrive" / "文档" / "Sports Interactive" / "Football Manager 27" / "games")
    return cands


def save_dir() -> Path:
    env = os.environ.get("FM27_GAMES_DIR")
    if env and Path(env).is_dir():
        return Path(env)
    cands = _save_dir_candidates()
    for d in cands:
        if d.is_dir():
            return d
    return cands[0] if cands else Path("games")


def list_saves() -> list[dict]:
    """列出存档目录中的 .fm 存档，按修改时间倒序（备份文件排最后）。"""
    folder = save_dir()
    out: list[dict] = []
    if not folder.is_dir():
        return out
    for p in folder.glob("*.fm"):
        try:
            st = p.stat()
        except OSError:
            continue
        if st.st_size < 1_000_000:
            continue
        out.append({
            "name": p.name,
            "size": st.st_size,
            "mtime": st.st_mtime,
            "backup": "backup" in p.name.lower(),
        })
    out.sort(key=lambda x: (x["backup"], -x["mtime"]))
    return out


def _resolve_save(save_name: str | None) -> tuple[str, Path]:
    saves = list_saves()
    if not saves:
        raise FileNotFoundError(f"未在存档目录找到 .fm 存档：{save_dir()}")
    if save_name:
        for s in saves:
            if s["name"] == save_name:
                return s["name"], save_dir() / s["name"]
        # 允许不带 .fm 后缀
        for s in saves:
            if s["name"].lower() == (save_name + ".fm").lower():
                return s["name"], save_dir() / s["name"]
        raise FileNotFoundError(f"找不到存档：{save_name}")
    for s in saves:
        if not s["backup"]:
            return s["name"], save_dir() / s["name"]
    return saves[0]["name"], save_dir() / saves[0]["name"]


# --------------------------------------------------------------------------- 工具

def _atomic_write_json(path: Path, obj) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, separators=(",", ":"))
    if path.exists():
        try:
            shutil.copyfile(path, path.with_suffix(path.suffix + ".bak"))
        except OSError:
            pass
    os.replace(tmp, path)


def _copy_save(src: Path) -> Path:
    """复制一份存档用于解析，避免锁文件/写入中读到半截。"""
    WORK_DIR.mkdir(parents=True, exist_ok=True)
    last_err: Exception | None = None
    for attempt in range(3):
        dst = WORK_DIR / f".copy-{os.getpid()}-{int(time.time() * 1000)}.fm"
        try:
            size0 = src.stat().st_size
            shutil.copyfile(src, dst)
            size1 = dst.stat().st_size
            if size1 != size0 or size1 < 1_000_000:
                raise IOError(f"存档复制不完整（{size1} != {size0}），游戏可能正在保存")
            return dst
        except Exception as e:  # noqa: BLE001
            last_err = e
            try:
                dst.unlink(missing_ok=True)
            except OSError:
                pass
            time.sleep(1.5 + attempt)
    raise IOError(f"无法读取存档副本：{last_err}")


def _as_int(v, default=0) -> int:
    try:
        return int(v)
    except (TypeError, ValueError):
        return default


def _facilities_for(s, managed_uid: int | None) -> tuple[int | None, list[dict]]:
    """尝试读取俱乐部训练设施（FM27 部分构建支持）。"""
    rows: list[dict] = []
    if not managed_uid:
        return None, rows
    try:
        table = s.facilities()
    except Exception:  # noqa: BLE001
        return None, rows
    managed_value = None
    for row in table:
        if isinstance(row, dict):
            d = dict(row)
        else:
            try:
                import dataclasses

                if dataclasses.is_dataclass(row):
                    d = {f.name: getattr(row, f.name, None) for f in dataclasses.fields(row)}
                else:
                    d = {k: v for k, v in vars(row).items() if not k.startswith("_")}
            except Exception:  # noqa: BLE001
                d = {}
        uid = _as_int(d.get("club_uid"), 0)
        d["club_uid"] = uid
        rows.append(d)
        if uid == managed_uid:
            for key in ("training_facilities", "training", "training_ground"):
                v = d.get(key)
                if isinstance(v, (int, float)):
                    managed_value = int(v)
                    break
    return managed_value, rows


# --------------------------------------------------------------------------- 解析主流程

# 统一球员行元组字段顺序（并行/串行两条读取路径共用）：
# 0:uid 1:name 2:first 3:last 4:nation_id 5:second_nations 6:age 7:club_name 8:club_uid
# 9:ca 10:pa 11:prc 12:tier 13:pos_str 14:gk 15:sa(23项) 16:pro 17:amb 18:det 19:ldr
# 20:mor 21:crep 22:tv 23:wage 24:cs 25:ce 26:st 27:loan 28:team_id 29:posq 30:natural_positions

_P_DEFAULTS_CACHE: list = []


def _extract_player_row(p, tier_byte: int) -> tuple:
    """把 fmsave Player 与对应记录的档位字节提取为纯 Python 元组（便于跨进程序列化）。"""
    ab = p.ability
    pers = p.personality
    a = p.attributes
    pos = list(getattr(p, "natural_positions", None) or ())
    gk = 1 if "GK" in pos else 0
    lf = _as_int(getattr(p, "left_foot", 0), 0)
    rf = _as_int(getattr(p, "right_foot", 0), 0)
    weaker = min(lf, rf) if (lf > 0 and rf > 0) else (lf or rf)
    if a:
        sa = [
            _as_int(getattr(a, "pace", 0), 0),
            _as_int(getattr(a, "acceleration", 0), 0),
            _as_int(getattr(a, "stamina", 0), 0),
            _as_int(getattr(a, "jumping_reach", 0), 0),
            _as_int(getattr(pers, "pressure", 0), 0) if pers else 0,
            _as_int(getattr(a, "anticipation", 0), 0),
            _as_int(getattr(a, "concentration", 0), 0),
            _as_int(getattr(a, "work_rate", 0), 0),
            _as_int(getattr(a, "strength", 0), 0),
            _as_int(getattr(a, "balance", 0), 0),
            _as_int(getattr(a, "finishing", 0), 0),
            _as_int(getattr(a, "dribbling", 0), 0),
            _as_int(getattr(a, "consistency", 0), 0),
            _as_int(getattr(a, "agility", 0), 0),
            _as_int(getattr(a, "composure", 0), 0),
            _as_int(getattr(a, "vision", 0), 0),
            _as_int(getattr(a, "long_shots", 0), 0),
            weaker,
            _as_int(getattr(a, "determination", 0), 0),
            _as_int(getattr(a, "decisions", 0), 0),
            _as_int(getattr(a, "heading", 0), 0),
            _as_int(getattr(a, "important_matches", 0), 0),
            _as_int(getattr(a, "first_touch", 0), 0),
        ]
    else:
        sa = [0] * len(SCORE_ATTR_NAMES)
    contract = getattr(p, "contract", None)
    c_start = getattr(contract, "start", None) if contract else None
    c_end = getattr(contract, "end", None) if contract else None
    wage = _as_int(getattr(contract, "wage", 0), 0) if contract else 0
    squad_status = _enum_name(getattr(contract, "squad_status", None)) if contract else None
    on_loan = 1 if (getattr(p, "on_loan", False) or (contract and getattr(contract, "on_loan", False))) else 0
    pos_obj = getattr(p, "positions", None)
    posq = [_as_int(getattr(pos_obj, k, 0), 0) for k in POSITION_KEYS] if pos_obj is not None else []
    pa = ab.potential
    return (
        p.uid, p.name or "", getattr(p, "first_name", "") or "", getattr(p, "last_name", "") or "",
        _as_int(getattr(p, "nation_id", 0), 0), tuple(_as_int(x, 0) for x in (getattr(p, "second_nation_ids", ()) or ())),
        p.age if p.age is not None else -1, p.club_name or "", _as_int(p.club_uid, 0),
        ab.current, pa if pa is not None else 0, ab.potential_range_code,
        tier_byte if tier_byte in (0, 1, 2, 3, 4, 5) else -1,
        "/".join(pos[:3]), gk, sa,
        _as_int(getattr(pers, "professionalism", 0), 0) if pers else 0,
        _as_int(getattr(pers, "ambition", 0), 0) if pers else 0,
        _as_int(getattr(a, "determination", 0), 0) if a else 0,
        _as_int(getattr(a, "leadership", 0), 0) if a else 0,
        _as_int(p.raw_morale, 0), _as_int(p.club_reputation, 0), _as_int(getattr(p, "transfer_value", 0), 0),
        wage, str(c_start) if c_start else None, str(c_end) if c_end else None,
        squad_status, on_loan, _as_int(getattr(p, "team_id", 0), 0), posq, tuple(pos),
    )


def _meta_from_save(s) -> tuple:
    """在打开的 fmsave 会话内读取经理俱乐部、训练设施、球队声望与梯队映射（轻量对象）。"""
    try:
        managed = s.managed_clubs()
    except Exception:  # noqa: BLE001
        managed = []
    managed_rows = []
    for c in managed:
        managed_rows.append({
            "uid": _as_int(getattr(c, "club_uid", 0)),
            "name": getattr(c, "club_name", None) or getattr(c, "name", None) or "我的俱乐部",
        })
    managed_uid = managed_rows[0]["uid"] if managed_rows else None
    facilities_value, facilities_rows = _facilities_for(s, managed_uid)
    clubs = _safe_call(s.clubs, [])
    facilities_map: dict[str, int] = {}
    for row in facilities_rows:
        uid = row.get("club_uid")
        tf = row.get("training_facilities")
        if isinstance(uid, int) and uid and isinstance(tf, (int, float)):
            facilities_map[str(uid)] = int(tf)

    team_kind: dict[int, str] = {}
    club_rep: dict[int, int] = {}
    for c in clubs:
        uid = _as_int(getattr(c, "uid", 0), 0)
        if uid:
            club_rep[uid] = _as_int(getattr(c, "reputation", 0), 0)
        if uid != managed_uid:
            continue
        for t in (getattr(c, "teams", None) or ()):
            tid = int(getattr(t, "team_id", 0) or 0)
            if tid:
                tt = _enum_name(getattr(t, "team_type", None)) or ""
                team_kind[tid] = TEAM_KINDS.get(tt, "other" if tt else "")
    return (managed_rows, managed_uid, facilities_value, facilities_map, team_kind, club_rep)


# ------------------------- 多进程并行读取（子进程入口函数必须位于模块顶层以便 pickle） -------------------------

def _p_worker_init(cache_path: str) -> None:
    import pickle

    with open(cache_path, "rb") as fh:
        _P_WORKER_CACHE["cache"] = pickle.load(fh)


_P_WORKER_CACHE: dict = {}


def _p_slice_worker(args):
    """阶段 1：一个子进程解码一个球员分片，直接读 game_db[ro+7] 档位字节并返回 31 字段元组。"""
    copy_path, idx, k = args
    import warnings

    import fmsave
    from fmsave._save import (
        GAME_DB_SECTION,
        PersonBlockLayout,
        ContractLayout,
        find_layout,
        window_end,
        FM27_27_1_1_BUILD,
        FM27_27_2_0_BUILD,
        FM27_27_2_1_BUILD,
    )
    from fmsave.readers.players import build_player_decoder

    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        with fmsave.open(copy_path) as s:
            s._context._cache.update(_P_WORKER_CACHE["cache"])
            ctx = s._context
            info = s.info
            schema = info.section_schemas.get(GAME_DB_SECTION)
            with ctx.section(GAME_DB_SECTION) as game_db:
                pr = ctx.player_records()
                pl = find_layout(PersonBlockLayout, GAME_DB_SECTION, schema, info.build).layout
                cl = find_layout(ContractLayout, GAME_DB_SECTION, schema, info.build).layout
                decoder = build_player_decoder(
                    pr.layout, ctx.club_index(), ctx.name_pools(), info.game_date, pl, cl,
                    info.file_name,
                    has_individual_training=(info.game == "FM27" and schema == 4000),
                    has_verified_training_intensity=(info.build in (FM27_27_1_1_BUILD, FM27_27_2_0_BUILD, FM27_27_2_1_BUILD)),
                )
                offsets = pr.record_offsets
                n = len(offsets)
                lo = idx * n // k
                hi = (idx + 1) * n // k
                amb = pr.ambiguous_positions
                last = n - 1
                glen = len(game_db)
                rows = []
                for pos in range(lo, hi):
                    if pos in amb:
                        continue
                    ro = offsets[pos]
                    p, _c = decoder.decode(
                        game_db, ro, window_end(pr, pos, glen),
                        is_last_record=(pos == last),
                        next_record_ambiguous=(pos + 1) in amb,
                        suspension_entries=(),
                        retirement_dates=(None, None),
                    )
                    rows.append(_extract_player_row(p, game_db[ro + 7]))
                return rows


def _p_table_worker(args):
    """阶段 2：在独立子进程并行读取赛季统计、最近比赛、赛程与本队元信息。"""
    kind, copy_path, stage2_cache_path, season_start_year = args
    import pickle
    import warnings

    import fmsave

    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        with open(stage2_cache_path, "rb") as fh:
            obj = pickle.load(fh)
        base_cache, min_rows = obj["cache"], obj["min_rows"]

        with fmsave.open(copy_path) as s:
            cache = dict(base_cache)
            if kind in ("season", "match"):
                from fmsave.table import Table
                from fmsave.models.players import Player
                from fmsave._save import PLAYERS_TABLE_CACHE_KEY

                # 构造最小字段的真实 Player 实例表（统计函数只用 uid/name/team_id/natural_positions）
                if "player_defaults" not in _P_WORKER_CACHE:
                    import dataclasses

                    _P_WORKER_CACHE["player_defaults"] = tuple(
                        (f.name, f.default if f.default is not dataclasses.MISSING else None)
                        for f in dataclasses.fields(Player)
                    )
                defaults = _P_WORKER_CACHE["player_defaults"]
                min_players = []
                for r in min_rows:
                    mp_obj = object.__new__(Player)
                    object.__setattr__(mp_obj, "uid", r[0])
                    object.__setattr__(mp_obj, "name", r[1])
                    object.__setattr__(mp_obj, "team_id", r[2])
                    object.__setattr__(mp_obj, "natural_positions", r[3])
                    min_players.append(mp_obj)
                cache[PLAYERS_TABLE_CACHE_KEY] = Table(min_players, Player)
                _ = defaults  # 仅供调试时查看

            s._context._cache.update(cache)
            if kind == "season":
                rows = [(r.player_uid, str(getattr(r, "kind", "")), _as_int(getattr(r, "starts", 0)),
                         _as_int(getattr(r, "substitute_appearances", 0)), _as_int(getattr(r, "minutes", 0)),
                         getattr(r, "average_rating", None), _as_int(getattr(r, "player_of_the_match", 0)),
                         _as_int(getattr(r, "goals", 0)), _as_int(getattr(r, "assists", 0)))
                        for r in s.player_season_stats()]
                return kind, rows
            if kind == "match":
                rows = [(r.player_uid, str(r.date), _as_int(getattr(r, "minutes", 0)),
                         getattr(r, "rating", None), _as_int(getattr(r, "opponent_club_uid", 0)),
                         getattr(r, "opponent_club_name", None) or "", _as_int(getattr(r, "competition_id", 0)))
                        for r in s.player_match_stats() if getattr(r, "date", None) is not None]
                return kind, rows
            if kind == "fixtures":
                fx = []
                for f in s.fixtures():
                    if getattr(f, "season_start_year", None) != season_start_year:
                        continue
                    fdate = getattr(f, "date", None)
                    fx.append((_as_int(getattr(f, "competition_id", 0)), _as_int(getattr(f, "home_club_uid", 0)),
                               _as_int(getattr(f, "away_club_uid", 0)), getattr(f, "home_goals", None),
                               getattr(f, "away_goals", None), str(fdate) if fdate else None,
                               1 if getattr(f, "played", False) else 0))
                return kind, fx
            if kind == "meta":
                return kind, _meta_from_save(s)
    raise ValueError(f"unknown parallel task {kind}")


def _picklable_cache(cache: dict) -> dict:
    """筛出可 pickle 的上下文缓存项（跨进程共享已预热的索引，避免子进程重复建索引）。"""
    import pickle

    out = {}
    for k, v in cache.items():
        try:
            pickle.dumps(v, protocol=pickle.HIGHEST_PROTOCOL)
            out[k] = v
        except Exception:  # noqa: BLE001
            pass
    return out


def _read_bundle_parallel(copy_path: Path, progress, step) -> dict:
    """多进程并行读取：预热共享索引 → 8 进程分片解码球员 → 共享球员表并行读取统计与赛程。

    任何异常都向上抛出，由 parse_save 捕获并回退到标准串行读取。
    """
    import dataclasses  # noqa: F401
    import fmsave
    import multiprocessing as mp
    import pickle
    from concurrent.futures import ProcessPoolExecutor

    t0 = time.time()
    ctx1_path = WORK_DIR / f".ctx1-{os.getpid()}-{int(t0 * 1000)}.pkl"
    ctx2_path = WORK_DIR / f".ctx2-{os.getpid()}-{int(t0 * 1000)}.pkl"
    cp_str = str(copy_path)
    try:
        step("正在预热存档索引（并行读取准备）…")
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            with fmsave.open(copy_path) as s:
                ctx = s._context
                ctx.player_records()
                ctx.club_index()
                ctx.competition_index()
                ctx.name_pools()
                ctx.stage_index()
                s.clubs()
                base_cache = _picklable_cache(ctx._cache)
                gd = s.info.game_date
                season_start_year = gd.year if gd.month >= 7 else gd.year - 1
                game_date_str = str(gd)
                build_str = str(s.info.build)
        WORK_DIR.mkdir(parents=True, exist_ok=True)
        with open(ctx1_path, "wb") as fh:
            pickle.dump(base_cache, fh, protocol=pickle.HIGHEST_PROTOCOL)

        cpu = os.cpu_count() or 4
        n_workers = max(2, min(8, cpu))
        step(f"正在并行读取 {n_workers} 个球员分片（已预热索引）…")

        all_rows: list[tuple] = []
        results: dict = {}
        with ProcessPoolExecutor(
            max_workers=n_workers,
            mp_context=mp.get_context("spawn"),
            initializer=_p_worker_init,
            initargs=(str(ctx1_path.resolve()),),
        ) as ex:
            # 用 map 保序遍历分片（顺序不影响后续字典按 UID 聚合）
            for part in ex.map(_p_slice_worker, [(cp_str, i, n_workers) for i in range(n_workers)]):
                all_rows.extend(part)
            step(f"球员主体读取完成（{len(all_rows)} 人），正在并行读取赛季/比赛/赛程统计…")

            min_rows = [(t[0], t[1], t[28], t[30]) for t in all_rows]
            with open(ctx2_path, "wb") as fh:
                pickle.dump({"cache": base_cache, "min_rows": min_rows}, fh, protocol=pickle.HIGHEST_PROTOCOL)

            futs = [
                ex.submit(_p_table_worker, (k, cp_str, str(ctx2_path.resolve()), season_start_year))
                for k in ("season", "match", "fixtures", "meta")
            ]
            for f in futs:
                kind, val = f.result()
                results[kind] = val

        managed_rows, managed_uid, facilities_value, facilities_map, team_kind, club_rep = results.get("meta") or (None,) * 6
        if managed_rows is None:
            raise RuntimeError("meta task returned empty")
        if not all_rows:
            raise RuntimeError("parallel player slice returned 0 players")

        return {
            "rows": all_rows,
            "managed": managed_rows,
            "managed_uid": managed_uid,
            "facilities_value": facilities_value,
            "facilities_map": facilities_map,
            "team_kind": team_kind,
            "club_rep": club_rep,
            "season": results["season"],
            "match": results["match"],
            "fixtures": results["fixtures"],
            "gd_date": gd,
            "game_date": game_date_str,
            "build": build_str,
            "season_start_year": season_start_year,
            "read_mode": "parallel",
            "read_wall_seconds": round(time.time() - t0, 2),
        }
    finally:
        ctx1_path.unlink(missing_ok=True)
        ctx2_path.unlink(missing_ok=True)


def _read_bundle_serial(copy_path: Path, progress, step) -> dict:
    """标准串行读取（同时作为并行路径异常时的自动回退）。"""
    import fmsave

    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        with fmsave.open(copy_path) as s:
            info = s.info
            gd = info.game_date
            season_start_year = gd.year if gd.month >= 7 else gd.year - 1
            step("正在串行解码球员记录…")
            players_tbl = s.players()
            pr = s._context.player_records()
            game_db = s._read_section("game_db")
            step("正在读取赛季统计、比赛与俱乐部信息…")
            season_stats = _safe_call(s.player_season_stats, [])
            match_stats = _safe_call(s.player_match_stats, [])
            fixtures = _safe_call(s.fixtures, [])
            meta = _meta_from_save(s)

    offsets = list(pr.record_offsets)
    rec_uids = list(pr.uids)
    n = len(players_tbl)
    if len(offsets) != n:
        raise RuntimeError(f"球员记录数不一致：players={n}, records={len(offsets)}")
    aligned = all(players_tbl[i].uid == rec_uids[i] for i in (0, n // 3, n // 2, n - 2, n - 1))
    by_uid = None if aligned else {u: o for u, o in zip(rec_uids, offsets)}

    rows = []
    for i, p in enumerate(players_tbl):
        off = offsets[i] if aligned else by_uid.get(p.uid)
        if off is None:
            continue
        rows.append(_extract_player_row(p, game_db[off + 7]))

    season_rows = [
        (r.player_uid, str(getattr(r, "kind", "")), _as_int(getattr(r, "starts", 0)),
         _as_int(getattr(r, "substitute_appearances", 0)), _as_int(getattr(r, "minutes", 0)),
         getattr(r, "average_rating", None), _as_int(getattr(r, "player_of_the_match", 0)),
         _as_int(getattr(r, "goals", 0)), _as_int(getattr(r, "assists", 0)))
        for r in season_stats
    ]
    match_rows = [
        (r.player_uid, str(r.date), _as_int(getattr(r, "minutes", 0)),
         getattr(r, "rating", None), _as_int(getattr(r, "opponent_club_uid", 0)),
         getattr(r, "opponent_club_name", None) or "", _as_int(getattr(r, "competition_id", 0)))
        for r in match_stats if getattr(r, "date", None) is not None
    ]
    fx_rows = []
    for f in fixtures:
        if getattr(f, "season_start_year", None) != season_start_year:
            continue
        fdate = getattr(f, "date", None)
        fx_rows.append((_as_int(getattr(f, "competition_id", 0)), _as_int(getattr(f, "home_club_uid", 0)),
                        _as_int(getattr(f, "away_club_uid", 0)), getattr(f, "home_goals", None),
                        getattr(f, "away_goals", None), str(fdate) if fdate else None,
                        1 if getattr(f, "played", False) else 0))

    managed_rows, managed_uid, facilities_value, facilities_map, team_kind, club_rep = meta
    return {
        "rows": rows,
        "managed": managed_rows,
        "managed_uid": managed_uid,
        "facilities_value": facilities_value,
        "facilities_map": facilities_map,
        "team_kind": team_kind,
        "club_rep": club_rep,
        "season": season_rows,
        "match": match_rows,
        "fixtures": fx_rows,
        "gd_date": gd,
        "game_date": str(gd),
        "build": str(info.build),
        "season_start_year": season_start_year,
        "read_mode": "serial",
        "read_wall_seconds": None,
    }


def apply_chinese_names(data: dict, progress=None) -> dict:
    """在不重新读取存档的情况下，为已解析的数据（含 n/fn/ln/nid）补齐中文显示名。"""
    try:
        nd = cn_names.load_name_dict(WORK_DIR, progress=progress)
    except Exception:  # noqa: BLE001
        nd = None
    translated = 0
    if nd:
        for r in data.get("players", []):
            name = r.get("n", "")
            cn = cn_names.chinese_name(
                name, nd, first=r.get("fn", "") or "", last=r.get("ln", "") or "",
                nation_id=_as_int(r.get("nid", 0)), second_nations=r.get("sn") or (),
            )
            if cn and cn != name:
                r["cn"] = cn
                translated += 1
            else:
                r["cn"] = ""
    data["cn_names"] = {"enabled": bool(nd), "entries": len(nd) if nd else 0, "translated": translated}
    return data


def parse_save(save_name: str | None = None, progress=None, use_cn: bool = True) -> dict:
    """解析存档，返回可直接 JSON 序列化的数据包（含全部球员的 CA/PA/档位）。

    use_cn=False 时跳过中文词典加载与翻译（结果里保留 nid/fn/ln，之后可用 apply_chinese_names 秒级补译）。
    """
    t0 = time.time()
    debug = bool(os.environ.get("FM27TV_DEBUG"))

    def step(msg: str) -> None:
        if debug:
            print(f"[{time.time() - t0:6.1f}s] {msg}", flush=True)
        if progress:
            try:
                progress(msg)
            except Exception:  # noqa: BLE001
                pass
    name, src = _resolve_save(save_name)
    step(f"正在复制存档副本：{name}")
    copy_path = _copy_save(src)
    try:
        bundle = None
        if not os.environ.get("FM27TV_SERIAL"):
            try:
                bundle = _read_bundle_parallel(copy_path, progress, step)
            except Exception as e:  # noqa: BLE001
                step(f"并行读取失败，自动改用标准读取（{type(e).__name__}）…")
                print(f"[tier_core] parallel read failed, fallback to serial: {type(e).__name__}: {e}", flush=True)
        if bundle is None:
            bundle = _read_bundle_serial(copy_path, progress, step)

        rows = bundle["rows"]
        managed_rows = bundle["managed"]
        managed_uid = bundle["managed_uid"]
        facilities_value = bundle["facilities_value"]
        facilities_map = bundle["facilities_map"]
        team_kind = bundle["team_kind"]
        club_rep = bundle["club_rep"]
        season_stats = bundle["season"]
        match_stats = bundle["match"]
        fixtures = bundle["fixtures"]
        gd = bundle["gd_date"]
        season_start_year = bundle["season_start_year"]
        season_start = date(season_start_year, 7, 1)

        comp_clubs: dict[int, set] = defaultdict(set)
        fx_result: dict[tuple, tuple] = {}
        club_played: list[tuple] = []
        for cid, hu, au, hg, ag, fdate, played in fixtures:
            if hu:
                comp_clubs[cid].add(hu)
            if au:
                comp_clubs[cid].add(au)
            if not played or hg is None or ag is None or fdate is None:
                continue
            if managed_uid and (hu == managed_uid or au == managed_uid):
                fx_result[(fdate, hu, au)] = (int(hg), int(ag))
                club_played.append((cid, hu, au, int(hg), int(ag)))

        comp_level: dict[int, int] = {}
        comp_avg_rep: dict[int, float] = {}
        for cid, uids in comp_clubs.items():
            reps = [club_rep.get(u, 0) for u in uids if club_rep.get(u, 0) > 0]
            if reps:
                ar = sum(reps) / len(reps)
                comp_avg_rep[cid] = ar
                comp_level[cid] = _level_from_avg_rep(ar)

        squad_uids = {t[0] for t in rows if managed_uid and t[8] == managed_uid}

        # 赛季统计：优先 overall，其次 non_competitive（与历史口径一致）
        season_overall: dict[int, tuple] = {}
        season_noncomp: dict[int, tuple] = {}
        for r in season_stats:
            uid = r[0]
            if uid not in squad_uids:
                continue
            k = r[1]
            if k == "overall":
                cur = season_overall.get(uid)
                if cur is None or r[4] > cur[4]:
                    season_overall[uid] = r
            elif k == "non_competitive":
                cur = season_noncomp.get(uid)
                if cur is None or r[4] > cur[4]:
                    season_noncomp[uid] = r
        season_by_uid: dict[int, tuple] = {}
        nc_by_uid: set = set()
        for uid in squad_uids:
            ov = season_overall.get(uid)
            nc = season_noncomp.get(uid)
            if ov is not None and ov[4] > 0:
                season_by_uid[uid] = ov
            elif nc is not None and nc[4] > 0:
                season_by_uid[uid] = nc
                nc_by_uid.add(uid)
            elif ov is not None:
                season_by_uid[uid] = ov

        match_by_uid: dict[int, tuple] = {}
        for r in match_stats:
            uid = r[0]
            if uid not in squad_uids:
                continue
            cur = match_by_uid.get(uid)
            if cur is None or r[1] > cur[1]:
                match_by_uid[uid] = r

        xp_ctx = None
        if managed_uid:
            league_cid = None
            w = d = l = 0
            opp_reps: list[int] = []
            if club_played:
                league_cid = Counter(f[0] for f in club_played).most_common(1)[0][0]
                for cid, hu, au, hg, ag in club_played:
                    if cid != league_cid:
                        continue
                    is_home = hu == managed_uid
                    gf = hg if is_home else ag
                    ga = ag if is_home else hg
                    if gf > ga:
                        w += 1
                    elif gf == ga:
                        d += 1
                    else:
                        l += 1
                    opp = au if is_home else hu
                    rr = club_rep.get(opp, 0)
                    if rr > 0:
                        opp_reps.append(rr)
            avg_ca = 0
            if squad_uids:
                cas = sorted((t[9] for t in rows if t[0] in squad_uids), reverse=True)
                top = cas[:16]
                avg_ca = round(sum(top) / len(top)) if top else 0
            xp_ctx = {
                "level": comp_level.get(league_cid, 0) if league_cid is not None else 0,
                "level_avg_rep": round(comp_avg_rep.get(league_cid, 0)) if league_cid is not None else 0,
                "comp_id": league_cid,
                "avg_ca": avg_ca,
                "opp_rep": round(sum(opp_reps) / len(opp_reps)) if opp_reps else 0,
                "w": w, "d": d, "l": l, "n": w + d + l,
                "months": round(max(0.5, (gd - season_start).days / 30.44), 1),
                "season_start": str(season_start),
                "season_start_year": season_start_year,
            }

        # 中文姓名词典（可选）：不开启时直接跳过词典加载，节省内存与时间
        cn_nd = None
        cn_entries = 0
        if use_cn:
            step("正在加载中文姓名词典…")
            try:
                cn_nd = cn_names.load_name_dict(WORK_DIR, progress=step)
                cn_entries = len(cn_nd)
            except Exception:  # noqa: BLE001
                cn_nd = None
        cn_translated = 0

        step("正在整理球员数据与中文名…")
        out_players: list[dict] = []
        for t in rows:
            uid, pname, fn, ln, nid, second_nations, age, club_name, club_uid, ca, pa, prc, tier = t[:13]
            p_str, gk, sa = t[13], t[14], t[15]
            pro, amb, det, ldr, mor, crep, tv, wage, cs, ce, squad_status, on_loan, team_id, posq = t[16:30]
            cn = ""
            if cn_nd:
                cn = cn_names.chinese_name(
                    pname, cn_nd, first=fn, last=ln, nation_id=nid, second_nations=second_nations,
                )
                if cn and cn != pname:
                    cn_translated += 1
                else:
                    cn = ""
            rec = {
                "u": uid,
                "n": pname,
                "cn": cn,
                "a": age,
                "c": club_name,
                "cu": club_uid,
                "ca": ca,
                "pa": pa,
                "prc": prc,
                "t": tier,
                "p": p_str,
                "gk": gk,
                "sa": sa,
                "pro": pro,
                "amb": amb,
                "det": det,
                "ldr": ldr,
                "mor": mor,
                "crep": crep,
                "tv": tv,
                "we": wage,
                "cs": cs,
                "ce": ce,
                "st": squad_status,
                "loan": on_loan,
                "sq": team_kind.get(team_id, ""),
                "posq": posq,
                "nid": nid,
            }
            if second_nations:
                rec["sn"] = list(second_nations)
            if nid in cn_names.CJK_NAME_NATIONS or any(x in cn_names.CJK_NAME_NATIONS for x in (second_nations or ())):
                rec["fn"] = fn
                rec["ln"] = ln

            if uid in squad_uids:
                srow = season_by_uid.get(uid)
                if srow is not None:
                    ar = srow[5]
                    rec["ss"] = {
                        "st": srow[2], "sb": srow[3], "min": srow[4],
                        "ar": round(float(ar), 2) if ar is not None else None,
                        "pm": srow[6], "g": srow[7], "a": srow[8],
                        "nc": 1 if uid in nc_by_uid else 0,
                    }
                mrow = match_by_uid.get(uid)
                if mrow is not None:
                    opp_uid = mrow[4]
                    dstr = mrow[1]
                    res = None
                    key1 = (dstr, managed_uid, opp_uid)
                    key2 = (dstr, opp_uid, managed_uid)
                    if key1 in fx_result:
                        hg, ag = fx_result[key1]
                        gf, ga = hg, ag
                    elif key2 in fx_result:
                        hg, ag = fx_result[key2]
                        gf, ga = ag, hg
                    else:
                        gf = ga = None
                    if gf is not None:
                        res = "W" if gf > ga else ("D" if gf == ga else "L")
                    cid = mrow[6]
                    rt = mrow[3]
                    rec["lm"] = {
                        "d": dstr,
                        "opp": mrow[5],
                        "min": mrow[2],
                        "rt": round(float(rt), 2) if rt is not None else None,
                        "res": res,
                        "orep": club_rep.get(opp_uid, 0),
                        "lvl": comp_level.get(cid, 0),
                    }
            out_players.append(rec)

        # 变化检测：与上一次读取的快照比较（检测重掷/新生成球员）
        safe = "".join(ch if ch.isalnum() or ch in "-_" else "_" for ch in name.rsplit(".", 1)[0])
        snap_path = SNAPSHOT_DIR / f"{safe}.json"
        prev_tiers: dict[str, list[int]] = {}
        prev_at = None
        if snap_path.exists():
            try:
                snap = json.loads(snap_path.read_text(encoding="utf-8"))
                prev_tiers = snap.get("players", {})
                prev_at = snap.get("generated_at")
            except Exception:  # noqa: BLE001
                prev_tiers = {}

        changes: dict[str, dict] = {}
        new_players = 0
        if prev_tiers:
            for rec in out_players:
                old = prev_tiers.get(str(rec["u"]))
                if old is None:
                    new_players += 1
                    continue
                if old[0] != rec["t"]:
                    changes[str(rec["u"])] = {"ft": old[0], "tt": rec["t"], "fc": old[1], "tc": rec["ca"]}

        generated_at = datetime.now().astimezone().isoformat(timespec="seconds")
        _atomic_write_json(snap_path, {
            "save": name,
            "game_date": bundle["game_date"],
            "generated_at": generated_at,
            "players": {str(r["u"]): [r["t"], r["ca"]] for r in out_players},
        })

        tier_counts: dict[str, int] = {}
        for r in out_players:
            k = str(r["t"])
            tier_counts[k] = tier_counts.get(k, 0) + 1

        data = {
            "schema": DATA_SCHEMA,
            "app_version": APP_VERSION,
            "save": name,
            "save_dir": str(save_dir()),
            "save_mtime": src.stat().st_mtime,
            "game_date": bundle["game_date"],
            "build": bundle["build"],
            "generated_at": generated_at,
            "parse_seconds": round(time.time() - t0, 1),
            "read_mode": bundle.get("read_mode", "serial"),
            "read_wall_seconds": bundle.get("read_wall_seconds"),
            "managed": managed_rows,
            "training_facilities": facilities_value,
            "facilities": facilities_map,
            "xp_ctx": xp_ctx,
            "tier_counts": tier_counts,
            "changes": changes,
            "new_players": new_players,
            "prev_at": prev_at,
            "player_count": len(out_players),
            "cn_names": {
                "enabled": bool(cn_nd),
                "entries": cn_entries,
                "translated": cn_translated,
            },
            "players": out_players,
        }
        return data
    finally:
        try:
            copy_path.unlink(missing_ok=True)
        except OSError:
            pass


# --------------------------------------------------------------------------- 缓存

def load_cache() -> dict | None:
    for p in (CACHE_FILE, CACHE_BACKUP):
        if p.exists():
            try:
                return json.loads(p.read_text(encoding="utf-8"))
            except Exception:  # noqa: BLE001
                continue
    return None


def save_cache(data: dict) -> None:
    _atomic_write_json(CACHE_FILE, data)


if __name__ == "__main__":
    import sys

    def _p(msg):
        print(msg, flush=True)

    nm = sys.argv[1] if len(sys.argv) > 1 else None
    d = parse_save(nm, progress=_p)
    print("OK", d["save"], d["game_date"], d["build"], "players:", d["player_count"])
    print("tier_counts:", d["tier_counts"])
    print("managed:", d["managed"], "facilities:", d["training_facilities"])
    print("changes:", len(d["changes"]), "new:", d["new_players"])
