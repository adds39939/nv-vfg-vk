#!/usr/bin/env bash
# Makes the release archive from what was published:
#
#   dotnet publish src/NvVfgVk.Layer -c Release -r linux-x64
#   dotnet publish src/NvVfgVk.Cli   -c Release -r linux-x64
#   scripts/make-release.sh [version]          -> artifacts/release/nv-vfg-vk-<version>-linux-x64.tar.gz
#
# The archive holds the layer, the library that draws its menu, nvvfg, the install guide (INSTALL.md, with the
# version filled in), the README and the licences: unpack it anywhere and run ./nvvfg install. Under sdk/ are NVIDIA's
# Video Frame Generation libraries with NVIDIA's licence terms, from NVIDIA's own package (scripts/bundle-vfg.py), and
# nothing of NVIDIA's is anywhere else. Without a version the archive is named after the one nvvfg was built with.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
layer="$root/artifacts/publish/NvVfgVk.Layer/release_linux-x64"
cli="$root/artifacts/publish/NvVfgVk.Cli/release_linux-x64"

for f in "$cli/nvvfg" "$layer/libVkLayer_nvvfgvk.so" "$layer/cimgui.so"; do
    [[ -f "$f" ]] || {
        echo "missing $f: publish the layer and nvvfg first (see the head of this script)" >&2
        exit 2
    }
done

version="${1:-$("$cli/nvvfg" --version | awk '{print $2}' | cut -d+ -f1)}"
[[ "$version" =~ ^[0-9A-Za-z][0-9A-Za-z.-]*$ ]] || {
    echo "'$version' is not a version" >&2
    exit 2
}

name="nv-vfg-vk-$version-linux-x64"
out="$root/artifacts/release"
stage="$out/$name"
mkdir -p "$out"
rm -rf "${stage:?}"
mkdir "$stage"

install -m 755 "$cli/nvvfg" "$stage/nvvfg"
install -m 755 "$layer/libVkLayer_nvvfgvk.so" "$layer/cimgui.so" "$stage/"
install -m 644 "$root/README.md" "$root/LICENSE" "$root/LICENSE-EXCEPTION" "$root/THIRD-PARTY-NOTICES.md" "$stage/"
install -m 644 "$root/src/NvVfgVk.Overlay/Fonts/DejaVu-LICENSE.txt" "$stage/DejaVu-LICENSE.txt"
sed "s/<version>/$version/g" "$root/INSTALL.md" > "$stage/INSTALL.md"
chmod 644 "$stage/INSTALL.md"
"$root/scripts/bundle-vfg.py" "$stage/sdk"

# NVIDIA's files under sdk/ and nowhere else.
if find "$stage" -type f -not -path "$stage/sdk/*" | grep -Ei 'VideoFX|nvVFX|NVCVImage|nvngx|nvidia-ngx|libcud|libnpp|cudnn|\.pdf$'; then
    echo "the archive would hold NVIDIA's files outside sdk/ (above): not made" >&2
    exit 3
fi

# The same bytes for the same sources: sorted, without the builder's name or clock.
epoch="${SOURCE_DATE_EPOCH:-$(git -C "$root" log -1 --format=%ct 2> /dev/null || date +%s)}"
tar --sort=name --owner=0 --group=0 --numeric-owner --mtime="@$epoch" -C "$out" -cf - "$name" | gzip -n -9 > "$out/$name.tar.gz"
rm -rf "${stage:?}"

(cd "$out" && sha256sum "$name.tar.gz" > "$name.tar.gz.sha256")
echo "$out/$name.tar.gz"
