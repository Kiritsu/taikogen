#!/bin/bash
# Sets up GPU training on an AMD Radeon from WSL2 (Ubuntu 24.04), for TorchSharp. Run as root inside WSL:
#   sudo bash scripts/wsl-rocm/setup.sh            (or: wsl -d Ubuntu-24.04 -u root -- bash scripts/wsl-rocm/setup.sh)
# then `source scripts/wsl-rocm/env.sh` before training. See docs/06-cli.md ("Devices").
#
# What it installs, under $PREFIX (default /opt/taikomapper-rocm):
#   - AMD's ROCm build of PyTorch, only for its libtorch: the version TorchSharp is built against (TORCH below;
#     TorchSharp 0.107 = libtorch 2.10). Its ROCm libraries come with it as pip packages.
#   - The HSA runtime and the WSL bridge (librocdxg) from a newer ROCm (BRIDGE_ROCM below), swapped in: the Windows
#     driver talks to the bridge, and the older ones hang at the first kernel on a newer driver. Match BRIDGE_ROCM to
#     the ROCm release your AMD Software (Adrenalin) version is listed with.
#   - Unversioned links the WSL bridge and TorchSharp look for (librocdxg.so, libhsa-runtime64.so, libtorch_cuda.so).
#   - The .NET 10 SDK, in /opt/dotnet (linked as /usr/local/bin/dotnet), unless dotnet is already installed.
set -euo pipefail

PREFIX=${PREFIX:-/opt/taikomapper-rocm}
GFX=${GFX:-gfx1100}                          # the GPU's architecture: gfx1100 = RX 7900 XT/XTX/GRE
TORCH=${TORCH:-2.10.0+rocm7.14.1}            # must be the libtorch version TorchSharp is built against
TORCH_INDEX=${TORCH_INDEX:-https://repo.amd.com/rocm/whl-multi-arch/}
BRIDGE_ROCM=${BRIDGE_ROCM:-10.2.0}           # Adrenalin 26.11.2 is listed with ROCm 10.2
BRIDGE_INDEX=${BRIDGE_INDEX:-https://stable.repo.amd.com/rocm/whl-next/}

[ "$(id -u)" = 0 ] || { echo "run as root (sudo)"; exit 1; }
[ -e /dev/dxg ] || { echo "no /dev/dxg: this isn't WSL2 with GPU access"; exit 1; }

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq python3-venv python3-pip curl unzip git >/dev/null

echo "== PyTorch $TORCH for $GFX → $PREFIX"
[ -x "$PREFIX/bin/python" ] || python3 -m venv "$PREFIX"
"$PREFIX/bin/pip" install -q --upgrade pip
"$PREFIX/bin/pip" install -q --index-url "$TORCH_INDEX" --extra-index-url https://pypi.org/simple "torch[device-$GFX]==$TORCH"

SP=$("$PREFIX/bin/python" -c 'import sysconfig; print(sysconfig.get_paths()["purelib"])')
CORE=$SP/_rocm_sdk_core/lib

echo "== HSA runtime + WSL bridge from ROCm $BRIDGE_ROCM"
TMP=$(mktemp -d)
"$PREFIX/bin/pip" download -q --no-deps -d "$TMP" --index-url "$BRIDGE_INDEX" "rocm-sdk-core==$BRIDGE_ROCM"
unzip -q -o -j "$TMP"/rocm_sdk_core-*.whl '_rocm_sdk_core/lib/libhsa-runtime64.so.1' '_rocm_sdk_core/lib/librocdxg.so.1' -d "$TMP/lib"
mkdir -p "$CORE/original"
for f in libhsa-runtime64.so.1 librocdxg.so.1; do
    [ -f "$CORE/original/$f" ] || cp -a "$CORE/$f" "$CORE/original/"
    cp "$TMP/lib/$f" "$CORE/$f"
done
rm -rf "$TMP"
ln -sf librocdxg.so.1 "$CORE/librocdxg.so"
ln -sf libhsa-runtime64.so.1 "$CORE/libhsa-runtime64.so"

# TorchSharp looks for libtorch_cuda.so; a ROCm libtorch calls it libtorch_hip.so (ROCm presents as CUDA).
mkdir -p "$PREFIX/torchsharp"
ln -sf "$SP/torch/lib/libtorch_hip.so" "$PREFIX/torchsharp/libtorch_cuda.so"

if ! command -v dotnet >/dev/null || ! dotnet --list-sdks | grep -q '^10\.'; then
    echo "== .NET 10 SDK → /opt/dotnet"
    curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
    bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /opt/dotnet >/dev/null
    ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
fi

echo "== check"
source "$(dirname "$0")/env.sh"
"$PREFIX/bin/python" - <<'PY' 2>&1 | grep -v -E "NumPy|rocprofiler"
import torch
assert torch.cuda.is_available(), "no GPU"
x = torch.ones(1024, device="cuda")
print("GPU ok:", torch.cuda.get_device_name(0), "· sum", (x * 2).sum().item())
PY
echo "done: source $(dirname "$0")/env.sh, build with -p:TorchBackend=none, train with --device cuda"
