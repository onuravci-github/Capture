#!/bin/bash
# Compiles the recording engine (needs Xcode's command line tools):  build.sh <arm64|x64> <output file> [Info.plist to put inside]
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
case $1 in arm64) cpu=arm64;; x64) cpu=x86_64;; *) echo "arm64 or x64" >&2; exit 1;; esac
extra=(); [ -n "${3:-}" ] && extra=(-Xlinker -sectcreate -Xlinker __TEXT -Xlinker __info_plist -Xlinker "$3")
xcrun swiftc -O -swift-version 5 -parse-as-library -target $cpu-apple-macos14.0 "$here/CaptureHelper.swift" -o "$2" ${extra[@]+"${extra[@]}"}
