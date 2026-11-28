"""SpireAdvisor lightweight local TCP inference sidecar server.

CLI:
    python -B advisor_server.py [--ckpt PATH] [--weights ema|online] [--host 127.0.0.1]
                                [--port 47800] [--device auto|cuda|mps|cpu]
                                [--rules-mode free|mask|teach] [--vocab-dir DIR]
                                [--no-ux-guard] [--log FILE]
"""
from __future__ import annotations

import argparse
import logging
import signal
import socket
import socketserver
import sys
import threading
import time
from pathlib import Path
from typing import Any

_SERVER_DIR = Path(__file__).resolve().parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

from infer import (
    WEIGHTS_DOWNLOAD_URL,
    AdvisorEngine,
    discover_character_ckpts,
    find_ckpt_for_selector,
    find_default_ckpt,
    hex32,
)
from protocol import (
    WireError,
    decode_request,
    encode_response,
    read_message,
    write_message,
)

log = logging.getLogger("advisor_server")


class AdvisorTCPServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True

    def __init__(self, server_address: tuple[str, int], engine: AdvisorEngine) -> None:
        self.engine = engine
        host, port = server_address
        infos = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM)
        if not infos:
            raise OSError(f"cannot resolve bind address {host!r}:{port}")
        self.address_family = infos[0][0]
        super().__init__(server_address, AdvisorRequestHandler)


class AdvisorRequestHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        sock: socket.socket = self.request
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        addr = self.client_address
        peer = f"[{addr[0]}]:{addr[1]}" if ":" in str(addr[0]) else f"{addr[0]}:{addr[1]}"
        srv: AdvisorTCPServer = self.server  # type: ignore[assignment]
        engine: AdvisorEngine = srv.engine
        log.info("client connected: %s", peer)
        try:
            while True:
                try:
                    raw = read_message(sock)
                except WireError as e:
                    log.warning("%s: wire error: %s", peer, e)
                    try:
                        write_message(sock, encode_response({"ok": False, "error": str(e)}))
                    except OSError:
                        pass
                    return
                if raw is None:
                    return

                req_id: Any = None
                try:
                    header, frame_bytes = decode_request(raw)
                    req_id = header.get("id")
                    resp = engine.handle_request(header, frame_bytes)
                except Exception as e:
                    log.warning("%s: request error: %s: %s", peer, type(e).__name__, e)
                    resp = {"ok": False, "error": f"{type(e).__name__}: {e}"}
                    if isinstance(req_id, int) and not isinstance(req_id, bool):
                        resp["id"] = req_id

                write_message(sock, encode_response(resp))
        except OSError as e:
            log.info("client disconnected (%s): %s", peer, e)
        else:
            log.info("client disconnected: %s", peer)


def _configure_logging(log_file: str | None) -> None:
    handlers: list[logging.Handler] = [logging.StreamHandler(sys.stderr)]
    if log_file:
        p = Path(log_file)
        p.parent.mkdir(parents=True, exist_ok=True)
        handlers.append(logging.FileHandler(p, encoding="utf-8"))
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        handlers=handlers,
    )


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="SpireAdvisor local TCP inference server")
    ap.add_argument("--ckpt", type=Path, default=None, help="path to SpireNet checkpoint (.pt); pins a single model")
    ap.add_argument("--model", default="auto", help="auto|silent|defect (or filename substring in models/) when --ckpt is omitted")
    ap.add_argument("--no-auto-switch", action="store_true", help="disable automatic per-character model switching in models/")
    ap.add_argument("--weights", choices=("ema", "online"), default="ema", help="checkpoint weight branch")
    ap.add_argument("--host", default="127.0.0.1", help="TCP bind host (default: 127.0.0.1)")
    ap.add_argument("--port", type=int, default=47800, help="TCP bind port (default: 47800)")
    ap.add_argument("--device", default="auto", help="auto|cuda|mps|cpu (or cuda:N)")
    ap.add_argument("--rules-mode", choices=("free", "mask", "teach"), default="free")
    ap.add_argument("--vocab-dir", type=Path, default=None, help="directory containing vocab.json / catalog.json")
    ap.add_argument("--no-ux-guard", action="store_true", help="disable UXGuard v5 zero-loss inference polish")
    ap.add_argument("--log", default=None, help="optional log file path")
    args = ap.parse_args(argv)

    _configure_logging(args.log)

    explicit_pin = args.ckpt is not None or (args.model and args.model.strip().lower() != "auto")
    char_ckpts = {} if explicit_pin else discover_character_ckpts()
    auto_switch = (not explicit_pin) and (not args.no_auto_switch) and len(char_ckpts) > 1

    if args.ckpt is not None:
        ckpt_path: Path | None = args.ckpt
    elif args.model and args.model.strip().lower() != "auto":
        ckpt_path = find_ckpt_for_selector(args.model)
    else:
        ckpt_path = find_default_ckpt()

    if ckpt_path is None or not ckpt_path.is_file():
        log.error(
            "No model checkpoint (.pt) found%s.\n"
            "Please download pre-trained SpireNet weights from %s\n"
            "and place the .pt file inside models/ (or pass --ckpt <path>).",
            f" for {ckpt_path or args.model!r}" if (ckpt_path is not None or explicit_pin) else " in models/",
            WEIGHTS_DOWNLOAD_URL,
        )
        return 2

    t0 = time.perf_counter()
    engine = AdvisorEngine(
        ckpt_path,
        device=args.device,
        weights=args.weights,
        rules_mode=args.rules_mode,
        vocab_dir=args.vocab_dir,
        ux_guard=not args.no_ux_guard,
        char_ckpts=char_ckpts,
        auto_switch_models=auto_switch,
    )
    m = engine.model
    log.info(
        "loaded %s (v%d, %s, rules_mode=%s, ux_guard=%s, device=%s, vocab=%s, catalog=%s) in %.2fs",
        m.ckpt_path.name,
        m.version,
        m.weights,
        m.tok.config.rules_mode,
        "on" if engine.ux_guard_enabled else "off",
        m.device,
        hex32(m.vocab.hash),
        hex32(0 if m.catalog is None else m.catalog.hash),
        time.perf_counter() - t0,
    )
    if engine.auto_switch_models:
        listing = ", ".join(f"{k}={p.name}" for k, p in sorted(engine.char_ckpts.items()))
        log.info("auto-switch character models enabled: %s", listing)

    try:
        server = AdvisorTCPServer((args.host, args.port), engine)
    except OSError as e:
        log.error(
            "Failed to bind %s:%d (%s). Port %d may already be in use by another running SpireAdvisor window / "
            "端口 %d 已被占用，推理服务可能已在另一个窗口运行中！",
            args.host,
            args.port,
            e,
            args.port,
            args.port,
        )
        return 3
    actual_host, actual_port = server.server_address[0], server.server_address[1]
    fmt_host = f"[{actual_host}]" if ":" in str(actual_host) else str(actual_host)
    log.info("listening on tcp://%s:%d", fmt_host, actual_port)

    def _on_signal(signum: int, _frame: Any) -> None:
        log.info("signal %d received, shutting down", signum)
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGINT, _on_signal)
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, _on_signal)

    try:
        server.serve_forever(poll_interval=0.2)
    finally:
        server.server_close()
        log.info("server stopped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
