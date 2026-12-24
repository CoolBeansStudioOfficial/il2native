#!/usr/bin/env bash
# The Linux form of get-dawn.ps1: fetches the pinned release of Dawn, checks it, and links the WebGPU library that Canopy's
# tests load. The release holds only static libraries, so this needs a C++ compiler. A copy of the archive may be given.
set -euo pipefail

release=v20261218.113410
asset=Dawn-3ccc7b5f11c6c27abf73da9740ee0e2210f41c84-ubuntu-latest-Release.tar.gz
hash=977e51bfdd7f49a0cf79c942ea475f4a756084b87584571c0edb7cf86b2cf9fd
here=$(cd "$(dirname "$0")" && pwd)
target=$here/../../../.local/dawn
work=$target/work
mkdir -p "$work"

archive=${1:-}
if [ -z "$archive" ]; then
    archive=$work/dawn.tar.gz
    curl --fail --location --output "$archive" "https://github.com/google/dawn/releases/download/$release/$asset"
fi

echo "$hash  $archive" | sha256sum --check --quiet || { echo "$archive is not the pinned release." >&2; exit 1; }
tar -xzf "$archive" -C "$work" --strip-components=1
library=$(find "$work" -name libwebgpu_dawn.a | head -1)
[ -n "$library" ] || { echo 'The archive has no libwebgpu_dawn.a.' >&2; exit 1; }
"${CXX:-c++}" -shared -o "$target/libwebgpu_dawn.so" -Wl,--whole-archive "$library" -Wl,--no-whole-archive -lpthread -ldl -lm
nm -D --defined-only "$target/libwebgpu_dawn.so" | grep -q ' wgpuCreateInstance$' || { echo 'The library does not export webgpu.h.' >&2; exit 1; }
rm -rf "$work"
echo "$target/libwebgpu_dawn.so"
