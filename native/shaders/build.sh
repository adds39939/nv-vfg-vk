#!/usr/bin/env bash
# Regenerates the checked-in SPIR-V for the Vulkan presenter (present.*, copy.comp) and the layer's menu (menu.*).
#
#   native/shaders/build.sh            write native/shaders/spirv/*.spv and spirv/COMPILER
#   native/shaders/build.sh <outdir>   write into <outdir> instead (the up-to-date tests use this)
#
# Needs glslangValidator (Arch: glslang) and, to check the menu's, spirv-val (Arch: spirv-tools) where it is there.
# The build never runs this; the .spv files are embedded as they are: the presenter's by NvVfgVk.Vulkan, the menu's by
# NvVfgVk.Overlay, each under names of its own.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${1:-$here/spirv}"
mkdir -p "$out"

compiler="$(command -v glslangValidator || true)"
if [[ -z "$compiler" ]]; then
    echo "glslangValidator not found (install glslang)" >&2
    exit 2
fi

validator="$(command -v spirv-val || true)"

for shader in present.vert present.frag copy.comp; do
    "$compiler" --quiet -V --target-env vulkan1.3 -o "$out/$shader.spv" "$here/$shader"
done

# The menu runs on the game's device, which may be Vulkan 1.0 and no more: SPIR-V 1.0.
for shader in menu.vert menu.frag; do
    "$compiler" --quiet -V --target-env vulkan1.0 -o "$out/$shader.spv" "$here/$shader"
    if [[ -n "$validator" ]]; then
        "$validator" --target-env vulkan1.0 "$out/$shader.spv"
    fi
done

# The up-to-date tests only compare bytes when the installed compiler is the one recorded here.
"$compiler" --version | head -n 1 > "$out/COMPILER"
