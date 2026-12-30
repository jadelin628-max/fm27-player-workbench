"""FM27 档位查看器 · 本地服务（仅监听 127.0.0.1）。

启动后打开 http://127.0.0.1:8765 ，网页端可一键重新读取最新存档。
"""

from __future__ import annotations

import json
import multiprocessing
import os
import socket
import sys
import threading
import time
import traceback
import urllib.parse
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import tier_core

FROZEN = bool(getattr(sys, "frozen", False))
if FROZEN:
    # PyInstaller 单文件：资源解压在 sys._MEIPASS，缓存/快照写在 exe 同目录
    APP_DIR = Path(sys.executable).resolve().parent
    WEB_DIR = Path(getattr(sys, "_MEIPASS", APP_DIR)) / "web"
else:
    APP_DIR = Path(__file__).resolve().parent
    WEB_DIR = APP_DIR / "web"
HOST = "127.0.0.1"
PORT = 8765

_parse_lock = threading.Lock()
STATE = {
    "data": None,
    "parsing": False,
    "progress": "",
    "error": None,
    "started": None,
    "save": None,
}


def get_saves() -> dict:
    saves = tier_core.list_saves()
    return {"save_dir": str(tier_core.save_dir()), "saves": saves}


def get_data(save_name: str | None, force: bool, use_cn: bool = True) -> dict:
    """按需返回数据：内存缓存 → 磁盘缓存（存档未更新时）→ 重新解析。

    use_cn=False 时不翻译中文名；已缓存数据若缺少中文名且请求 use_cn=True，
    只基于缓存里的英文显示名/国籍 ID 补译（约 2 秒），无需重开存档。
    """
    with _parse_lock:
        cur = STATE["data"]
        if not force and cur is not None and (save_name is None or cur.get("save") == save_name):
            cur["app_version"] = tier_core.APP_VERSION
            return _maybe_fill_cn(cur, use_cn)

        target_name = save_name
        if target_name is None:
            saves = [s for s in tier_core.list_saves() if not s["backup"]]
            if not saves:
                raise FileNotFoundError("存档目录中没有可用的 .fm 存档")
            target_name = saves[0]["name"]

        # 存档没有更新、且磁盘缓存匹配时，直接复用缓存，秒开
        if not force and cur is None:
            cached = tier_core.load_cache()
            if (
                cached
                and cached.get("save") == target_name
                and cached.get("schema") == getattr(tier_core, "DATA_SCHEMA", 1)
            ):
                src = tier_core.save_dir() / target_name
                try:
                    src_mtime = src.stat().st_mtime
                except OSError:
                    src_mtime = None
                if src_mtime is not None and cached.get("save_mtime", 0) >= src_mtime:
                    STATE["data"] = cached
                    STATE["save"] = target_name
                    cached["app_version"] = tier_core.APP_VERSION
                    return _maybe_fill_cn(cached, use_cn)

        STATE["parsing"] = True
        STATE["error"] = None
        STATE["progress"] = "准备读取存档…"
        STATE["started"] = time.time()
        STATE["save"] = target_name
        try:
            data = tier_core.parse_save(
                target_name, progress=lambda m: STATE.__setitem__("progress", m), use_cn=use_cn
            )
            STATE["data"] = data
            try:
                tier_core.save_cache(data)
            except OSError:
                pass
            return data
        except Exception as e:  # noqa: BLE001
            STATE["error"] = f"{type(e).__name__}: {e}"
            traceback.print_exc()
            raise
        finally:
            STATE["parsing"] = False
            STATE["progress"] = ""


def _maybe_fill_cn(data: dict, use_cn: bool) -> dict:
    """use_cn=True 且数据还没有中文名时，快速补译并更新磁盘缓存。"""
    if use_cn and not (data.get("cn_names") or {}).get("enabled"):
        STATE["parsing"] = True
        STATE["progress"] = "正在补译中文名…"
        try:
            tier_core.apply_chinese_names(data, progress=lambda m: STATE.__setitem__("progress", m))
            # 后台异步落盘缓存（约 45MB JSON），避免拖慢前端秒切响应
            def _bg_save(payload=data):
                try:
                    tier_core.save_cache(payload)
                except Exception:  # noqa: BLE001
                    pass
            threading.Thread(target=_bg_save, daemon=True).start()
        finally:
            STATE["parsing"] = False
            STATE["progress"] = ""
    return data


class Handler(BaseHTTPRequestHandler):
    server_version = "FM27PlayerWorkbench/1.0.0"

    def log_message(self, fmt, *args):  # 安静一点，只打印错误
        if len(args) >= 2 and str(args[1]).startswith(("4", "5")):
            sys.stderr.write("[http] " + fmt % args + "\n")

    # ------------------------------------------------------------------ 响应工具
    def _send(self, code: int, body: bytes, ctype: str) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionAbortedError):
            pass

    def _json(self, code: int, obj) -> None:
        body = json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        self._send(code, body, "application/json; charset=utf-8")

    def _file(self, path: Path) -> None:
        if not path.is_file():
            self._json(404, {"error": "not found"})
            return
        ctype = {
            ".html": "text/html; charset=utf-8",
            ".js": "application/javascript; charset=utf-8",
            ".css": "text/css; charset=utf-8",
            ".png": "image/png",
            ".svg": "image/svg+xml",
        }.get(path.suffix.lower(), "application/octet-stream")
        self._send(200, path.read_bytes(), ctype)

    def do_GET(self):  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        path = parsed.path
        qs = urllib.parse.parse_qs(parsed.query)
        q = lambda k, d=None: (qs.get(k) or [d])[0]

        try:
            if path in ("/", "/index.html"):
                return self._file(WEB_DIR / "index.html")
            if path.startswith("/static/"):
                rel = path[len("/static/"):]
                target = (WEB_DIR / rel).resolve()
                if WEB_DIR.resolve() not in target.parents and target != WEB_DIR.resolve():
                    return self._json(403, {"error": "forbidden"})
                return self._file(target)
            if path == "/api/saves":
                return self._json(200, get_saves())
            if path == "/api/status":
                now = time.time()
                return self._json(200, {
                    "parsing": STATE["parsing"],
                    "progress": STATE["progress"],
                    "error": STATE["error"],
                    "elapsed": round(now - STATE["started"], 1) if STATE["started"] and STATE["parsing"] else None,
                    "loaded_save": STATE["data"].get("save") if STATE["data"] else None,
                    "app_version": tier_core.APP_VERSION,
                    "frozen": FROZEN,
                })
            if path == "/api/data":
                save = q("save") or None
                force = q("refresh") in ("1", "true", "yes")
                use_cn = q("cn", "1") not in ("0", "false", "no")
                data = get_data(save, force, use_cn)
                return self._json(200, data)
            if path == "/api/refresh":
                save = q("save") or None
                use_cn = q("cn", "1") not in ("0", "false", "no")
                data = get_data(save, True, use_cn)
                return self._json(200, data)
            return self._json(404, {"error": "not found"})
        except FileNotFoundError as e:
            return self._json(404, {"error": str(e)})
        except Exception as e:  # noqa: BLE001
            return self._json(500, {"error": f"{type(e).__name__}: {e}"})

    def do_POST(self):  # noqa: N802
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path == "/api/refresh":
            try:
                qs = urllib.parse.parse_qs(parsed.query)
                save = (qs.get("save") or [None])[0]
                use_cn = (qs.get("cn") or ["1"])[0] not in ("0", "false", "no")
                return self._json(200, get_data(save, True, use_cn))
            except Exception as e:  # noqa: BLE001
                return self._json(500, {"error": f"{type(e).__name__}: {e}"})
        if parsed.path == "/api/shutdown":
            # 打包成 exe 后没有控制台窗口，网页端提供“退出程序”
            if not (FROZEN or os.environ.get("FM27TV_ALLOW_SHUTDOWN")):
                return self._json(403, {"error": "shutdown disabled"})
            self._json(200, {"ok": True})
            threading.Thread(target=self.server.shutdown, daemon=True).start()
            return
        return self._json(404, {"error": "not found"})


class Server(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = False


def _port_in_use(host: str, port: int) -> bool:
    """Windows 上 SO_REUSEADDR 允许重复绑定同一端口，所以先主动探测一次。"""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.settimeout(0.5)
        return sock.connect_ex((host, port)) == 0


def _msgbox(title: str, text: str, error: bool = True) -> None:
    """无控制台模式下用系统弹窗告知致命错误（仅在 Windows 生效）。"""
    try:
        import ctypes

        ctypes.windll.user32.MessageBoxW(0, text, title, 0x10 if error else 0x40)
    except Exception:  # noqa: BLE001
        pass


def _setup_streams():
    """打包为无控制台 exe 时 stdout/stderr 为 None：重定向到 work/viewer.log，避免 print / traceback 崩溃。"""
    log_file = None
    if FROZEN and (sys.stdout is None or sys.stderr is None):
        try:
            (APP_DIR / "work").mkdir(parents=True, exist_ok=True)
            log_file = open(APP_DIR / "work" / "viewer.log", "a", encoding="utf-8", buffering=1)
            sys.stdout = log_file
            sys.stderr = log_file
        except OSError:
            pass
    for stream in (sys.stdout, sys.stderr):
        if stream is not None:
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:  # noqa: BLE001
                pass
    return log_file


def _run() -> None:
    port = int(sys.argv[1]) if len(sys.argv) > 1 else PORT
    url = f"http://{HOST}:{port}/"
    if _port_in_use(HOST, port):
        # 查看器已经在运行：直接打开页面即可
        if not os.environ.get("FM27TV_NO_OPEN"):
            webbrowser.open(url)
        print(f"服务已在运行：{url}")
        return
    try:
        httpd = Server((HOST, port), Handler)
    except OSError as e:
        if not os.environ.get("FM27TV_NO_OPEN"):
            webbrowser.open(url)
        print(f"端口 {port} 无法监听（{e}），若页面已能打开则无需重复启动。")
        return
    print("=" * 58)
    print("  FM27 球员工作台 已启动")
    print(f"  页面地址：{url}")
    print(f"  存档目录：{tier_core.save_dir()}")
    print("  关闭此窗口即退出。")
    print("=" * 58)
    if not os.environ.get("FM27TV_NO_OPEN"):
        threading.Timer(0.7, lambda: webbrowser.open(url)).start()
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        print("\n已退出。")
    finally:
        httpd.server_close()


def main() -> None:
    multiprocessing.freeze_support()
    log_file = _setup_streams()
    try:
        _run()
    except Exception:  # noqa: BLE001
        traceback.print_exc()
        if FROZEN:
            _msgbox(
                "FM27 球员工作台启动失败",
                "程序启动时出错，详情已写入 exe 同目录的 work\\viewer.log。\n\n" + traceback.format_exc(limit=3),
            )
    finally:
        if log_file is not None:
            try:
                log_file.close()
            except OSError:
                pass


if __name__ == "__main__":
    multiprocessing.freeze_support()
    main()
