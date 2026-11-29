#!/bin/sh
# Start the SpireAdvisor local TCP inference server on macOS (Apple Silicon / Intel) or Linux.
# Creates ~/.spireadvisor/venv (Python >= 3.10) and installs torch + numpy on first run.
set -eu

SERVER_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_DIR=$(CDPATH= cd -- "$SERVER_DIR/.." && pwd)
SERVER_PY="$SERVER_DIR/advisor_server.py"
REQ_TXT="$SERVER_DIR/requirements.txt"
BASE_DIR="${SPIREADVISOR_HOME:-$HOME/.spireadvisor}"
VENV_DIR="${SPIREADVISOR_VENV:-$BASE_DIR/venv}"

CKPT="${SPIREADVISOR_CKPT:-}"
MODEL="${SPIREADVISOR_MODEL:-auto}"
MODELS_DIR="${SPIREADVISOR_MODELS_DIR:-$REPO_DIR/models}"
VOCAB_DIR="${SPIREADVISOR_VOCAB_DIR:-$REPO_DIR/vocab}"
PORT="${SPIREADVISOR_PORT:-47800}"
DEVICE="${SPIREADVISOR_DEVICE:-cpu}"
WEIGHTS="${SPIREADVISOR_WEIGHTS:-ema}"
BIND="${SPIREADVISOR_BIND:-127.0.0.1}"
RULES_MODE="${SPIREADVISOR_RULES_MODE:-free}"
NO_UX_GUARD="${SPIREADVISOR_NO_UX_GUARD:-0}"
NO_AUTO_SWITCH="${SPIREADVISOR_NO_AUTO_SWITCH:-0}"
PARENT_PID="${SPIREADVISOR_PARENT_PID:-0}"
LOG_FILE="${SPIREADVISOR_LOG:-}"

while [ $# -gt 0 ]; do
    case "$1" in
        --ckpt)           CKPT="$2"; shift 2 ;;
        --model)          MODEL="$2"; shift 2 ;;
        --models-dir)     MODELS_DIR="$2"; shift 2 ;;
        --vocab-dir)      VOCAB_DIR="$2"; shift 2 ;;
        --port)           PORT="$2"; shift 2 ;;
        --device)         DEVICE="$2"; shift 2 ;;
        --weights)        WEIGHTS="$2"; shift 2 ;;
        --bind|--host)    BIND="$2"; shift 2 ;;
        --rules-mode)     RULES_MODE="$2"; shift 2 ;;
        --no-ux-guard)    NO_UX_GUARD=1; shift 1 ;;
        --no-auto-switch) NO_AUTO_SWITCH=1; shift 1 ;;
        --parent-pid)     PARENT_PID="$2"; shift 2 ;;
        --log)            LOG_FILE="$2"; shift 2 ;;
        -h|--help)
            echo "Usage: $0 [--ckpt PATH] [--model auto|silent|defect|ironclad|fool] [--models-dir DIR] [--vocab-dir DIR] [--port 47800] [--device cpu|mps|cuda|auto] [--weights ema|online] [--bind 127.0.0.1] [--rules-mode free|mask|teach] [--no-ux-guard] [--no-auto-switch] [--parent-pid PID] [--log FILE]"
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

if [ -n "$CKPT" ] && [ ! -f "$CKPT" ]; then
    echo "[SA_STAGE] NO_MODELS"
    echo "Error: checkpoint not found: $CKPT" >&2
    exit 2
fi
if [ -z "$CKPT" ]; then
    HAS_PT=0
    for cand in "$MODELS_DIR"/*.pt; do
        if [ -f "$cand" ]; then
            HAS_PT=1
            break
        fi
    done
    if [ "$HAS_PT" = "0" ]; then
        echo "[SA_STAGE] NO_MODELS"
        echo "[提示] 未在 $MODELS_DIR 目录中找到 .pt 模型权重文件。" >&2
        echo "请从 https://github.com/YuuLuo/spirenet/releases/tag/v2.0 下载 .pt 权重并放入 models/ 目录（支持多角色自动切换，同一角色只放一个文件）。" >&2
        echo "Error: no .pt checkpoint found in $MODELS_DIR. Place .pt file(s) in models/ or pass --ckpt <path>." >&2
        exit 2
    fi
fi

find_python3() {
    if [ "${SPIREADVISOR_FORCE_PORTABLE_PYTHON:-0}" = "1" ]; then
        return 1
    fi
    for cand in "${PYTHON3:-}" "$BASE_DIR/python/bin/python3" python3 /opt/homebrew/bin/python3 /usr/local/bin/python3; do
        [ -n "$cand" ] || continue
        if command -v "$cand" >/dev/null 2>&1; then
            if "$cand" -c 'import sys, venv; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
                command -v "$cand"
                return 0
            fi
        fi
    done
    return 1
}

install_portable_python() {
    PORTABLE_PY="$BASE_DIR/python/bin/python3"
    if [ -x "$PORTABLE_PY" ] && "$PORTABLE_PY" -c 'import sys, venv; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
        echo "$PORTABLE_PY"
        return 0
    fi
    OS_NAME=$(uname -s)
    ARCH_NAME=$(uname -m)
    TRIPLE=""
    case "${OS_NAME}:${ARCH_NAME}" in
        Darwin:arm64|Darwin:aarch64) TRIPLE="aarch64-apple-darwin" ;;
        Darwin:x86_64)               TRIPLE="x86_64-apple-darwin" ;;
        Linux:x86_64)                TRIPLE="x86_64-unknown-linux-gnu" ;;
        Linux:aarch64|Linux:arm64)   TRIPLE="aarch64-unknown-linux-gnu" ;;
        *) return 1 ;;
    esac

    echo "[SA_STAGE] INSTALLING_PYTHON" >&2
    echo "No Python >= 3.10 found; downloading portable Python 3.11 ($TRIPLE)..." >&2
    mkdir -p "$BASE_DIR"
    TAG="20261124"
    FNAME_RAW="cpython-3.11.18+${TAG}-${TRIPLE}-install_only_stripped.tar.gz"
    FNAME_ESC="cpython-3.11.18%2B${TAG}-${TRIPLE}-install_only_stripped.tar.gz"
    TMP_ARC="$BASE_DIR/_portable_python.tar.gz"
    TMP_EXT="$BASE_DIR/_portable_extract"
    rm -rf -- "$TMP_ARC" "$TMP_EXT"

    DL_OK=0
    for URL in \
        "https://registry.npmmirror.com/-/binary/python-build-standalone/${TAG}/${FNAME_RAW}" \
        "https://github.com/astral-sh/python-build-standalone/releases/download/${TAG}/${FNAME_ESC}"
    do
        if command -v curl >/dev/null 2>&1; then
            if curl -fsSL --connect-timeout 10 --speed-limit 65536 --speed-time 10 --max-time 180 -o "$TMP_ARC" "$URL" >&2; then
                DL_OK=1
                break
            fi
        elif command -v wget >/dev/null 2>&1; then
            if wget -q -O "$TMP_ARC" "$URL" >&2; then
                DL_OK=1
                break
            fi
        fi
        rm -f -- "$TMP_ARC"
    done
    [ "$DL_OK" = "1" ] || return 1

    mkdir -p "$TMP_EXT"
    tar -xzf "$TMP_ARC" -C "$TMP_EXT" >&2 || { rm -rf -- "$TMP_ARC" "$TMP_EXT"; return 1; }
    rm -f -- "$TMP_ARC"
    if [ ! -x "$TMP_EXT/python/bin/python3" ]; then
        rm -rf -- "$TMP_EXT"
        return 1
    fi
    rm -rf -- "$BASE_DIR/python"
    mv "$TMP_EXT/python" "$BASE_DIR/python"
    rm -rf -- "$TMP_EXT"
    echo "$PORTABLE_PY"
    return 0
}

install_reqs() {
    echo "[SA_STAGE] INSTALLING_DEPS"
    "$VENV_DIR/bin/python" -m pip install --upgrade pip || true
    # On Linux without NVIDIA GPU, prefer lightweight CPU-only torch wheel (~180 MB vs ~2.5 GB CUDA wheel).
    EXTRA_IDX=""
    if [ "$(uname -s)" = "Linux" ] && ! command -v nvidia-smi >/dev/null 2>&1; then
        EXTRA_IDX="--extra-index-url https://download.pytorch.org/whl/cpu"
    fi
    # shellcheck disable=SC2086
    if ! "$VENV_DIR/bin/python" -m pip install -r "$REQ_TXT" $EXTRA_IDX; then
        echo "Default PyPI install failed; retrying with Aliyun / Tencent / Tsinghua mirrors..." >&2
        if ! "$VENV_DIR/bin/python" -m pip install -r "$REQ_TXT" -i https://mirrors.aliyun.com/pypi/simple/ --trusted-host mirrors.aliyun.com \
            && ! "$VENV_DIR/bin/python" -m pip install -r "$REQ_TXT" -i https://mirrors.cloud.tencent.com/pypi/simple/ --trusted-host mirrors.cloud.tencent.com \
            && ! "$VENV_DIR/bin/python" -m pip install -r "$REQ_TXT" -i https://pypi.tuna.tsinghua.edu.cn/simple --trusted-host pypi.tuna.tsinghua.edu.cn; then
            echo "[SA_STAGE] INSTALL_FAILED"
            return 1
        fi
    fi
}

if [ -x "$VENV_DIR/bin/python" ]; then
    if ! "$VENV_DIR/bin/python" -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
        echo "Existing venv at $VENV_DIR is broken; recreating..." >&2
        rm -rf -- "$VENV_DIR"
    fi
fi

if [ ! -x "$VENV_DIR/bin/python" ]; then
    PY3=$(find_python3) || PY3=$(install_portable_python) || {
        echo "[SA_STAGE] NO_PYTHON"
        echo "Error: Python >= 3.10 is required and portable Python download failed." >&2
        exit 1
    }
    echo "[SA_STAGE] CREATING_VENV"
    echo "Creating venv at $VENV_DIR using $PY3 ..." >&2
    mkdir -p "$(dirname -- "$VENV_DIR")"
    "$PY3" -m venv "$VENV_DIR"
    install_reqs
elif ! "$VENV_DIR/bin/python" -c 'import torch, numpy' >/dev/null 2>&1; then
    echo "Existing venv at $VENV_DIR is missing torch/numpy; installing requirements..." >&2
    install_reqs
fi

echo "[SA_STAGE] STARTING_SERVER"
set -- "$VENV_DIR/bin/python" -B "$SERVER_PY" \
    --models-dir "$MODELS_DIR" \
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
if [ "$PARENT_PID" != "0" ] && [ -n "$PARENT_PID" ]; then
    set -- "$@" --parent-pid "$PARENT_PID"
fi
if [ -n "$LOG_FILE" ]; then
    set -- "$@" --log "$LOG_FILE"
fi

exec "$@"
