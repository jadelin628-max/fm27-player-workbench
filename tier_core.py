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

DATA_SCHEMA = 5  # 2: 属性打分；3: 位置熟练度/合同/身价/赛季统计/最近一场；4: 中文名 cn；5: 梯队 sq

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

def parse_save(save_name: str | None = None, progress=None) -> dict:
    """解析存档，返回可直接 JSON 序列化的数据包（含全部球员的 CA/PA/档位）。"""
    import fmsave  # 延迟导入，避免服务启动即加载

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
        step("正在解压并解析存档（约 20–40 秒）…")
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            with fmsave.open(copy_path) as s:
                info = s.info
                players_tbl = s.players()
                pr = s._context.player_records()
                game_db = s._read_section("game_db")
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
                # 必须在 with 块内读取（fmsave 关闭后不再可读）
                facilities_value, facilities_rows = _facilities_for(s, managed_uid)
                step("正在读取赛季统计、比赛与俱乐部声望（约 20–30 秒）…")
                season_stats = _safe_call(s.player_season_stats, [])
                match_stats = _safe_call(s.player_match_stats, [])
                fixtures = _safe_call(s.fixtures, [])
                clubs = _safe_call(s.clubs, [])

                # 本队梯队：team_id → 一线队 / U21 / U18 等（球员记录的 team_id 指向所属梯队）
                team_kind: dict[int, str] = {}
                for c in clubs:
                    if _as_int(getattr(c, "uid", 0), 0) != managed_uid:
                        continue
                    for t in (getattr(c, "teams", None) or ()):
                        tid = _as_int(getattr(t, "team_id", 0), 0)
                        if not tid:
                            continue
                        tt = _enum_name(getattr(t, "team_type", None)) or ""
                        team_kind[tid] = TEAM_KINDS.get(tt, "other" if tt else "")

        offsets = list(pr.record_offsets)
        rec_uids = list(pr.uids)
        n = len(players_tbl)
        if len(offsets) != n:
            raise RuntimeError(f"球员记录数不一致：players={n}, records={len(offsets)}")
        # 正常情况下顺序一一对应；若某构建顺序不同，则按 uid 建索引回退。
        aligned = all(players_tbl[i].uid == rec_uids[i] for i in (0, n // 3, n // 2, n - 2, n - 1))
        by_uid = None
        if not aligned:
            by_uid = {u: o for u, o in zip(rec_uids, offsets)}

        managed_rows = managed_rows
        managed_uid = managed_rows[0]["uid"] if managed_rows else None
        facilities_map: dict[str, int] = {}
        for row in facilities_rows:
            uid = row.get("club_uid")
            tf = row.get("training_facilities")
            if isinstance(uid, int) and uid and isinstance(tf, (int, float)):
                facilities_map[str(uid)] = int(tf)

        # ---------------- 比赛经验 / 合同身价 / 位置熟练度所需数据 ----------------
        gd = info.game_date
        season_start_year = gd.year if gd.month >= 7 else gd.year - 1
        season_start = date(season_start_year, 7, 1)

        club_rep: dict[int, int] = {}
        for c in clubs:
            uid = _as_int(getattr(c, "uid", 0), 0)
            if uid:
                club_rep[uid] = _as_int(getattr(c, "reputation", 0), 0)

        comp_clubs: dict[int, set] = defaultdict(set)
        fx_result: dict[tuple, tuple] = {}
        club_played: list = []
        for f in fixtures:
            if getattr(f, "season_start_year", None) != season_start_year:
                continue
            cid = _as_int(getattr(f, "competition_id", 0), 0)
            hu = _as_int(getattr(f, "home_club_uid", 0), 0)
            au = _as_int(getattr(f, "away_club_uid", 0), 0)
            if hu:
                comp_clubs[cid].add(hu)
            if au:
                comp_clubs[cid].add(au)
            if not getattr(f, "played", False):
                continue
            hg, ag = getattr(f, "home_goals", None), getattr(f, "away_goals", None)
            fdate = getattr(f, "date", None)
            if hg is None or ag is None or fdate is None:
                continue
            if managed_uid and (hu == managed_uid or au == managed_uid):
                fx_result[(str(fdate), hu, au)] = (int(hg), int(ag))
                club_played.append(f)

        comp_level: dict[int, int] = {}
        comp_avg_rep: dict[int, float] = {}
        for cid, uids in comp_clubs.items():
            reps = [club_rep.get(u, 0) for u in uids if club_rep.get(u, 0) > 0]
            if reps:
                ar = sum(reps) / len(reps)
                comp_avg_rep[cid] = ar
                comp_level[cid] = _level_from_avg_rep(ar)

        squad_uids = {p.uid for p in players_tbl if managed_uid and p.club_uid == managed_uid}

        # 赛季统计：本队球员优先取 overall（分钟>0），没有则回退到青年/非竞争赛事 non_competitive
        season_overall: dict[int, object] = {}
        season_noncomp: dict[int, object] = {}
        for r in season_stats:
            if r.player_uid not in squad_uids:
                continue
            k = str(getattr(r, "kind", ""))
            if k == "overall":
                cur = season_overall.get(r.player_uid)
                if cur is None or _as_int(r.minutes, 0) > _as_int(cur.minutes, 0):
                    season_overall[r.player_uid] = r
            elif k == "non_competitive":
                cur = season_noncomp.get(r.player_uid)
                if cur is None or _as_int(r.minutes, 0) > _as_int(cur.minutes, 0):
                    season_noncomp[r.player_uid] = r
        season_by_uid: dict[int, object] = {}
        nc_by_uid: set = set()
        for uid in squad_uids:
            ov = season_overall.get(uid)
            nc = season_noncomp.get(uid)
            if ov is not None and _as_int(ov.minutes, 0) > 0:
                season_by_uid[uid] = ov
            elif nc is not None and _as_int(nc.minutes, 0) > 0:
                season_by_uid[uid] = nc
                nc_by_uid.add(uid)
            elif ov is not None:
                season_by_uid[uid] = ov

        # 最近一场：每位球员保留一行（取日期最新）
        match_by_uid: dict[int, object] = {}
        for r in match_stats:
            if r.player_uid not in squad_uids or getattr(r, "date", None) is None:
                continue
            cur = match_by_uid.get(r.player_uid)
            if cur is None or str(r.date) > str(cur.date):
                match_by_uid[r.player_uid] = r

        # 本队比赛经验估算上下文
        xp_ctx = None
        if managed_uid:
            league_cid = None
            w = d = l = 0
            opp_reps: list[int] = []
            if club_played:
                league_cid = Counter(_as_int(f.competition_id, 0) for f in club_played).most_common(1)[0][0]
                for f in club_played:
                    if _as_int(f.competition_id, 0) != league_cid:
                        continue
                    hu, au = _as_int(f.home_club_uid, 0), _as_int(f.away_club_uid, 0)
                    is_home = hu == managed_uid
                    gf = int(f.home_goals if is_home else f.away_goals)
                    ga = int(f.away_goals if is_home else f.home_goals)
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
                cas = sorted((p.ability.current for p in players_tbl if p.uid in squad_uids), reverse=True)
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

        # 中文姓名词典：来自游戏安装目录的 lang_db.dat；找不到时全部回退英文名
        cn_names_map: dict[str, str] = {}
        cn_short_map: dict[str, str] = {}
        try:
            step("正在加载中文姓名词典…")
            cn_names_map, cn_short_map = cn_names.load_name_dict(WORK_DIR, progress=step)
        except Exception:  # noqa: BLE001
            cn_names_map, cn_short_map = {}, {}
        cn_translated = 0

        step("正在读取每位球员的档位字节…")
        out_players: list[dict] = []
        for i, p in enumerate(players_tbl):
            off = offsets[i] if aligned else by_uid.get(p.uid)
            if off is None:
                continue
            tier = game_db[off + 7]
            if tier not in (0, 1, 2, 3, 4, 5):
                tier = -1  # 非预期值，标记为未知
            ab = p.ability
            pa = ab.potential
            pers = p.personality
            attrs = p.attributes
            pos = getattr(p, "natural_positions", None) or ()
            pos_list = list(pos)
            gk = 1 if "GK" in pos_list else 0

            # 按《球员打分权重 v20261225》顺序收集 23 项计分属性（1–20 显示值）
            a = attrs
            lf = _as_int(getattr(p, "left_foot", 0), 0)
            rf = _as_int(getattr(p, "right_foot", 0), 0)
            weaker = min(lf, rf) if (lf > 0 and rf > 0) else (lf or rf)
            if a:
                sa = [
                    _as_int(getattr(a, "pace", 0), 0),
                    _as_int(getattr(a, "acceleration", 0), 0),
                    _as_int(getattr(a, "stamina", 0), 0),
                    _as_int(getattr(a, "jumping_reach", 0), 0),
                    _as_int(getattr(pers, "pressure", 0), 0),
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
            cn = ""
            if cn_names_map:
                cn = cn_names.chinese_name(
                    p.name or "",
                    cn_names_map,
                    first=getattr(p, "first_name", "") or "",
                    last=getattr(p, "last_name", "") or "",
                    nation_id=_as_int(getattr(p, "nation_id", 0), 0),
                    second_nations=tuple(_as_int(x, 0) for x in (getattr(p, "second_nation_ids", ()) or ())),
                    short=cn_short_map,
                )
                if cn and cn != p.name:
                    cn_translated += 1
                else:
                    cn = ""
            rec = {
                "u": p.uid,
                "n": p.name or "",
                "cn": cn,
                "a": p.age if p.age is not None else -1,
                "c": p.club_name or "",
                "cu": _as_int(p.club_uid, 0),
                "ca": ab.current,
                "pa": pa if pa is not None else 0,
                "prc": ab.potential_range_code,
                "t": tier,
                "p": "/".join(pos_list[:3]),
                "gk": gk,
                "sa": sa,
                "pro": _as_int(getattr(pers, "professionalism", 0), 0),
                "amb": _as_int(getattr(pers, "ambition", 0), 0),
                "det": _as_int(getattr(attrs, "determination", 0), 0) if attrs else 0,
                "ldr": _as_int(getattr(attrs, "leadership", 0), 0) if attrs else 0,
                "mor": _as_int(p.raw_morale, 0),
                "crep": _as_int(p.club_reputation, 0),
                # 身价与合同
                "tv": _as_int(getattr(p, "transfer_value", 0), 0),
                "we": wage,
                "cs": str(c_start) if c_start else None,
                "ce": str(c_end) if c_end else None,
                "st": squad_status,
                "loan": on_loan,
                # 所属梯队（仅本队球员有值）：first / u21 / u18 / other
                "sq": team_kind.get(_as_int(getattr(p, "team_id", 0), 0), ""),
                # 15 个位置熟练度，顺序同 POSITION_KEYS
                "posq": posq,
            }
            out_players.append(rec)

            # 仅本队球员附带赛季统计与最近一场（控制数据体积）
            if p.uid in squad_uids:
                srow = season_by_uid.get(p.uid)
                if srow is not None:
                    ar = getattr(srow, "average_rating", None)
                    rec["ss"] = {
                        "st": _as_int(getattr(srow, "starts", 0), 0),
                        "sb": _as_int(getattr(srow, "substitute_appearances", 0), 0),
                        "min": _as_int(getattr(srow, "minutes", 0), 0),
                        "ar": round(float(ar), 2) if ar is not None else None,
                        "pm": _as_int(getattr(srow, "player_of_the_match", 0), 0),
                        "g": _as_int(getattr(srow, "goals", 0), 0),
                        "a": _as_int(getattr(srow, "assists", 0), 0),
                        "nc": 1 if p.uid in nc_by_uid else 0,
                    }
                mrow = match_by_uid.get(p.uid)
                if mrow is not None:
                    opp_uid = _as_int(getattr(mrow, "opponent_club_uid", 0), 0)
                    dstr = str(mrow.date)
                    key1 = (dstr, managed_uid, opp_uid)
                    key2 = (dstr, opp_uid, managed_uid)
                    res = None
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
                    cid = _as_int(getattr(mrow, "competition_id", 0), 0)
                    rt = getattr(mrow, "rating", None)
                    rec["lm"] = {
                        "d": dstr,
                        "opp": getattr(mrow, "opponent_club_name", None) or "",
                        "min": _as_int(getattr(mrow, "minutes", 0), 0),
                        "rt": round(float(rt), 2) if rt is not None else None,
                        "res": res,
                        "orep": club_rep.get(opp_uid, 0),
                        "lvl": comp_level.get(cid, 0),
                    }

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
            "game_date": str(info.game_date),
            "generated_at": generated_at,
            "players": {str(r["u"]): [r["t"], r["ca"]] for r in out_players},
        })

        tier_counts: dict[str, int] = {}
        for r in out_players:
            k = str(r["t"])
            tier_counts[k] = tier_counts.get(k, 0) + 1

        data = {
            "schema": DATA_SCHEMA,
            "save": name,
            "save_dir": str(save_dir()),
            "save_mtime": src.stat().st_mtime,
            "game_date": str(info.game_date),
            "build": str(info.build),
            "generated_at": generated_at,
            "parse_seconds": round(time.time() - t0, 1),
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
                "enabled": bool(cn_names_map),
                "entries": len(cn_names_map),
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
