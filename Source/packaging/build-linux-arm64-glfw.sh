#!/usr/bin/env bash
set -euo pipefail

publish_dir=$1
if [[ $(uname -m) != aarch64 || ! -d "$publish_dir" ]]; then
  printf '%s\n' 'GLFW packaging requires a Linux ARM64 runner and a publish directory.' >&2
  exit 1
fi

revision=7b6aead9fb88b3623e3b3725ebb42670cbe4c579
checksum=169d49096e339caabbc12e1762273c5cb9130a535a282ba46cf5c14ab6e55694
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
curl --fail --location --retry 2 --max-time 60 \
  "https://codeload.github.com/glfw/glfw/tar.gz/$revision" -o "$work/glfw.tar.gz"
printf '%s  %s\n' "$checksum" "$work/glfw.tar.gz" | sha256sum -c
mkdir "$work/src"
tar -xzf "$work/glfw.tar.gz" --strip-components=1 -C "$work/src"

cmake -S "$work/src" -B "$work/build" -DCMAKE_BUILD_TYPE=Release \
  -DBUILD_SHARED_LIBS=ON -DGLFW_BUILD_EXAMPLES=OFF -DGLFW_BUILD_TESTS=OFF -DGLFW_BUILD_DOCS=OFF
cmake --build "$work/build" --parallel
install -m 0755 "$work/build/src/libglfw.so.3.4" "$publish_dir/libglfw.so.3"
ln -sfn libglfw.so.3 "$publish_dir/libglfw.so"
install -m 0644 "$work/src/LICENSE.md" "$publish_dir/GLFW-LICENSE.md"
