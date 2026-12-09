# Source this inside WSL before running the trainer: points TorchSharp at the ROCm libtorch set up by setup.sh.
#   source scripts/wsl-rocm/env.sh
_TM_PREFIX=${PREFIX:-/opt/taikomapper-rocm}
_TM_SP=$("$_TM_PREFIX/bin/python" -c 'import sysconfig; print(sysconfig.get_paths()["purelib"])')
_TM_CORE=$_TM_SP/_rocm_sdk_core/lib
export LD_LIBRARY_PATH=$_TM_PREFIX/torchsharp:$_TM_SP/torch/lib:$_TM_CORE:$_TM_CORE/host-math/lib:$_TM_CORE/llvm/lib:$_TM_CORE/rocm_sysdeps/lib:$_TM_SP/_rocm_sdk_libraries/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}
unset _TM_PREFIX _TM_SP _TM_CORE
