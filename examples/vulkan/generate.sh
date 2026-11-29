#!/bin/sh
# Regenerates src/vulkan.sb, the binding of vulkan_core.h, with `sable bindgen`.
# The headers are the Vulkan SDK's or the system's: VULKAN_INCLUDE names their
# directory (the one holding vulkan/), else Homebrew's and /usr/include are tried.
set -eu
cd "$(dirname "$0")"
sable=${SABLE:-../../src/Sable.Driver/bin/Debug/net11.0/sable}
for include in "${VULKAN_INCLUDE:-}" "${VULKAN_SDK:+$VULKAN_SDK/include}" /opt/homebrew/include /usr/local/include /usr/include; do
    if [ -n "$include" ] && [ -f "$include/vulkan/vulkan_core.h" ]; then
        "$sable" bindgen "$include/vulkan/vulkan_core.h" --module Vulkan -o src/vulkan.sb -- -I "$include"
        exec "$sable" fmt src/vulkan.sb
    fi
done
echo "no vulkan/vulkan_core.h found: set VULKAN_INCLUDE" >&2
exit 1
