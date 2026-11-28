#!/bin/sh
# Start the SpireAdvisor local TCP inference server on macOS (Apple Silicon / Intel) or Linux.
# Creates ~/.spireadvisor/venv (Python >= 3.10) and installs torch + numpy on first run.
set -eu

SERVER_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_DIR=$(CDPATH= cd -- "$SERVER_DIR/.." && pwd)
SERVER_PY="$SERVER_DIR/advisor_server.py"
REQ_TXT="$SERVER_DIR/requirements.txt"
VENV_DIR="${SPIREADVISOR_VENV:-$HOME/.spireadvisor/venv}"

CKPT="${SPIREADVISOR_CKPT:-}"
MODEL="${SPIREADVISOR_MODEL:-auto}"
VOCAB_DIR="${SPIREADVISOR_VOCAB_DIR:-$REPO_DIR/vocab}"
PORT="${SPIREADVISOR_PORT:-47800}"
DEVICE="${SPIREADVISOR_DEVICE:-cpu}"
WEIGHTS="${SPIREADVISOR_WEIGHTS:-ema}"
BIND="${SPIREADVISOR_BIND:-127.0.0.1}"
RULES_MODE="${SPIREADVISOR_RULES_MODE:-free}"
NO_UX_GUARD="${SPIREADVISOR_NO_UX_GUARD:-0}"
NO_AUTO_SWITCH="${SPIREADVISOR_NO_AUTO_SWITCH:-0}"
LOG_FILE="${SPIREADVISOR_LOG:-}"

while [ $# -gt 0 ]; do
    case "$1" in
        --ckpt)           CKPT="$2"; shift 2 ;;
        --model)          MODEL="$2"; shift 2 ;;
        --vocab-dir)      VOCAB_DIR="$2"; shift 2 ;;
        --port)           PORT="$2"; shift 2 ;;
        --device)         DEVICE="$2"; shift 2 ;;
        --weights)        WEIGHTS="$2"; shift 2 ;;
        --bind|--host)    BIND="$2"; shift 2 ;;
        --rules-mode)     RULES_MODE="$2"; shift 2 ;;
        --no-ux-guard)    NO_UX_GUARD=1; shift 1 ;;
        --no-auto-switch) NO_AUTO_SWITCH=1; shift 1 ;;
        --log)            LOG_FILE="$2"; shift 2 ;;
        -h|--help)
            echo "Usage: $0 [--ckpt PATH] [--model auto|silent|defect|ironclad|fool] [--vocab-dir DIR] [--port 47800] [--device cpu|mps|cuda|auto] [--weights ema|online] [--bind 127.0.0.1] [--rules-mode free|mask|teach] [--no-ux-guard] [--no-auto-switch] [--log FILE]"
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

if [ -n "$CKPT" ] && [ ! -f "$CKPT" ]; then
    echo "Error: checkpoint not found: $CKPT" >&2
    exit 2
fi
if [ -z "$CKPT" ]; then
    HAS_PT=0
    for cand in "$REPO_DIR"/models/*.pt; do
        if [ -f "$cand" ]; then
            HAS_PT=1
            break
        fi
    done
    if [ "$HAS_PT" = "0" ]; then
        echo "[提示] 未在 $REPO_DIR/models/ 目录中找到 .pt 模型权重文件。" >&2
        echo "请从 https://github.com/YuuLuo/spirenet/releases/tag/v2.0 下载 .pt 权重并放入 models/ 目录（支持多角色自动切换，同一角色只放一个文件）。" >&2
        echo "Error: no .pt checkpoint found in $REPO_DIR/models/. Place .pt file(s) in models/ or pass --ckpt <path>." >&2
        exit 2
    fi
fi

find_python3() {
    for cand in "${PYTHON3:-}" python3 /opt/homebrew/bin/python3 /usr/local/bin/python3; do
        [ -n "$cand" ] || continue
        if command -v "$cand" >/dev/null 2>&1; then
            if "$cand" -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
                command -v "$cand"
                return 0
            fi
        fi
    done
    return 1
}

install_reqs() {
    "$VENV_DIR/bin/python" -m pip install --upgrade pip || true
    if ! "$VENV_DIR/bin/python" -m pip install -r "$REQ_TXT"; then
        echo "Default PyPI install failed; retrying with Tsinghua mirror..." >&2
        "$VENV_DIR/bin/python" -m pip install -r "$REQ_TXT" \
            -i https://pypi.tuna.tsinghua.edu.cn/simple \
            --trusted-host pypi.tuna.tsinghua.edu.cn
    fi
}

if [ -x "$VENV_DIR/bin/python" ]; then
    if ! "$VENV_DIR/bin/python" -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
        echo "Existing venv at $VENV_DIR is broken; recreating..." >&2
        rm -rf -- "$VENV_DIR"
    fi
fi

if [ ! -x "$VENV_DIR/bin/python" ]; then
    PY3=$(find_python3) || {
        echo "Error: Python >= 3.10 is required to create $VENV_DIR" >&2
        exit 1
    }
    echo "Creating venv at $VENV_DIR using $PY3 ..." >&2
    mkdir -p "$(dirname -- "$VENV_DIR")"
    "$PY3" -m venv "$VENV_DIR"
    install_reqs
elif ! "$VENV_DIR/bin/python" -c 'import torch, numpy' >/dev/null 2>&1; then
    echo "Existing venv at $VENV_DIR is missing torch/numpy; installing requirements..." >&2
    install_reqs
fi

set -- "$VENV_DIR/bin/python" -B "$SERVER_PY" \
    --vocab-dir "$VOCAB_DIR" \
    --weights "$WEIGHTS" \
    --host "$BIND" \
    --port "$PORT" \
    --device "$DEVICE" \
    --rules-mode "$RULES_MODE"

if [ -n "$CKPT" ]; then
    set -- "$@" --ckpt "$CKPT"
elif [ -n "$MODEL" ] && [ "$MODEL" != "auto" ]; then
    set -- "$@" --model "$MODEL"
fi
if [ "$NO_UX_GUARD" = "1" ]; then
    set -- "$@" --no-ux-guard
fi
if [ "$NO_AUTO_SWITCH" = "1" ]; then
    set -- "$@" --no-auto-switch
fi
if [ -n "$LOG_FILE" ]; then
    set -- "$@" --log "$LOG_FILE"
fi

exec "$@"
