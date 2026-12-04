#!/bin/sh
# Builds stride-app-stub, the executable of the macOS bundles of the launcher and Game Studio (see stride-app-stub.c), on a
# Mac. The result is committed and packed into the osx-arm64 package of the launcher tool and into the package of Game Studio:
# every release then writes the same bytes.
#
# Another Xcode gives other bytes, and so a new identity for the bundles. Rebuild only when stride-app-stub.c changes, not for
# a new Xcode. With the toolchain below, this script gives the committed binary again, which is how to check it.
# Committed binary: Xcode 26.5 (MacOSX26.5.sdk, Apple clang 21.0.0 clang-2100.1.1.101)
#   sha256 dc76a07b32f33ad2deacf5c85d01a917d86ba7b8272239e66d8abb5cc0589b37
set -eu
cd "$(dirname "$0")"
xcrun --sdk macosx clang -arch arm64 -mmacosx-version-min=12.0 -Os -Wall -Wextra -Werror \
    -framework CoreFoundation -o stride-app-stub stride-app-stub.c
# Built under the name it has in the bundles, which the linker's signature holds; committed as .bin, a known binary type
mv stride-app-stub stride-app-stub.bin
shasum -a 256 stride-app-stub.bin
