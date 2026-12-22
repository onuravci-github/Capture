#!/bin/bash
# Builds Capture.app for Apple Silicon and Intel and packs it (run on a Mac with Xcode's command line tools and .NET 10):
#   Mac/package.sh [output folder]          both kinds
#   Mac/package.sh [output folder] arm64    only one (arm64 or x64)
#
# SIGN_ID         name of a code-signing certificate. Without one the app is signed "ad hoc": every version is then a new app to macOS, and
#                 the user has to allow screen recording and the microphone again after each update. Always use the same certificate.
# NOTARY_PROFILE  with an Apple "Developer ID Application" certificate: the name saved by "xcrun notarytool store-credentials".
#                 Turns on what Apple asks for and has the app checked by Apple, so it opens without a warning.
# Result: Capture-<version>-Mac-<arm64|x64>.dmg (for people) and .zip + .sha256 (for the in-app update).
set -euo pipefail
cd "$(dirname "$0")"
out="${1:-../Dist/Mac}"; mkdir -p "$out"; out="$(cd "$out" && pwd)"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' ../Capture.csproj | head -1)
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT

# ffmpeg 9.1, static builds by Martin Riedl (https://ffmpeg.martin-riedl.de), GNU GPL v3; Capture runs it as a separate program.
# Pinned versions with the SHA-256 published next to them. The same builds are used by the other Creaps apps.
ffbase=https://ffmpeg.martin-riedl.de/download/macos
ffmpeg_url() { case $1 in arm64) echo "$ffbase/arm64/1795207104_9.1/$2.zip";; x64) echo "$ffbase/amd64/1795212433_9.1/$2.zip";; esac; }
ffmpeg_sha() { case $1-$2 in
  arm64-ffmpeg)  echo 1f66e9a690a7f1c9e60b012379f8869c11818d1797f45b21dbb2f2564ba61ae1;;
  arm64-ffprobe) echo 6ef2df5f575042923a28537ab37adf936f28bf3e7b85de23a1447ed447ec1dbd;;
  x64-ffmpeg)    echo 35b3d82cccc2c1d644d49d15f5e57eb913a08ef68f798042c90eecec62c51f1e;;
  x64-ffprobe)   echo 41ca7b7cba7992e33f1da3f1bf54db8ec103a4d387b1bfac3162062e8b1074ad;;
esac; }
gpl_url=https://www.gnu.org/licenses/gpl-3.0.txt
gpl_sha=3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986

fetch() { # url sha file
  curl -fsSL --retry 3 --proto '=https' -o "$3" "$1"
  echo "$2  $3" | shasum -a 256 -c - >/dev/null || { echo "SHA-256 mismatch: $1" >&2; exit 1; }
}
fetch "$gpl_url" "$gpl_sha" "$work/GPL-3.0.txt"

# icon in all sizes from the 512 px picture
mkdir "$work/Capture.iconset"
for s in 16 32 128 256; do
  sips -z $s $s ../Assets/Capture-512.png --out "$work/Capture.iconset/icon_${s}x${s}.png" >/dev/null
  sips -z $((s*2)) $((s*2)) ../Assets/Capture-512.png --out "$work/Capture.iconset/icon_${s}x${s}@2x.png" >/dev/null
done
cp ../Assets/Capture-512.png "$work/Capture.iconset/icon_512x512.png"
iconutil -c icns "$work/Capture.iconset" -o "$work/Capture.icns"

# only for notarization: Apple's hardened runtime, and what is needed under it: .NET compiles while running, the engine opens the microphone
cat > "$work/entitlements.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>com.apple.security.cs.allow-jit</key><true/>
  <key>com.apple.security.device.audio-input</key><true/>
</dict></plist>
PLIST
if [ -n "${NOTARY_PROFILE:-}" ] && [ -z "${SIGN_ID:-}" ]; then echo "NOTARY_PROFILE needs SIGN_ID" >&2; exit 1; fi
sign() {  # sign <file or app> [identifier]
  local what="$1" id=(); [ -n "${2:-}" ] && id=(-i "$2")
  if [ -n "${NOTARY_PROFILE:-}" ]; then codesign --force --options runtime --timestamp --entitlements "$work/entitlements.plist" -s "$SIGN_ID" ${id[@]+"${id[@]}"} "$what"
  else codesign --force -s "${SIGN_ID:--}" ${id[@]+"${id[@]}"} "$what"; fi
}

for arch in ${2:-arm64 x64}; do
  dotnet publish Capture.Mac.csproj -c Release -r osx-$arch --self-contained true -p:PublishSingleFile=true -p:DebugType=none -o "$work/$arch" -nologo -v quiet
  app="$work/pack-$arch/Capture.app"; c="$app/Contents"; mkdir -p "$c/MacOS" "$c/Resources" "$c/Helpers"
  cp -R "$work/$arch/" "$c/MacOS/"
  cp "$work/Capture.icns" "$c/Resources/"; cp -R tr.lproj "$c/Resources/"
  sed "s/@VERSION@/$version/g" Info.plist > "$c/Info.plist"
  # the recording engine; the Info.plist inside the program carries the permission texts too
  bash Engine/build.sh $arch "$c/Helpers/capture-helper" "$c/Info.plist"
  for tool in ffmpeg ffprobe; do
    fetch "$(ffmpeg_url $arch $tool)" "$(ffmpeg_sha $arch $tool)" "$work/$arch-$tool.zip"
    mkdir "$work/$arch-$tool" && ditto -x -k "$work/$arch-$tool.zip" "$work/$arch-$tool"
    cp "$(find "$work/$arch-$tool" -type f -name $tool | head -1)" "$c/Helpers/$tool"
  done
  { echo "Capture runs ffmpeg and ffprobe (version 9.1, https://ffmpeg.org) as separate programs. They are licensed under the GNU GPL v3."
    echo "Build: https://ffmpeg.martin-riedl.de  ·  build script: https://git.martin-riedl.de/ffmpeg/build-script  ·  source: https://ffmpeg.org/releases/ffmpeg-9.1.tar.xz"
    echo; cat "$work/GPL-3.0.txt"; } > "$c/Resources/ffmpeg-LICENSE.txt"
  chmod +x "$c/MacOS/Capture" "$c/Helpers/"*
  # inside first, then the app around it (Apple Silicon needs at least an ad-hoc signature)
  find "$c/MacOS" -name '*.dylib' -print0 | while IFS= read -r -d '' lib; do sign "$lib"; done
  for tool in ffmpeg ffprobe; do sign "$c/Helpers/$tool" "Creaps.Capture.$tool"; done
  sign "$c/Helpers/capture-helper" Creaps.Capture.helper
  sign "$app"
  codesign --verify --strict --deep "$app"
  if [ -n "${NOTARY_PROFILE:-}" ]; then
    ditto -c -k --keepParent "$app" "$work/notary-$arch.zip"
    xcrun notarytool submit "$work/notary-$arch.zip" --keychain-profile "$NOTARY_PROFILE" --wait
    xcrun stapler staple "$app"   # fails if Apple refused the app, and with it this script
  fi
  name="Capture-$version-Mac-$arch"
  ditto -c -k --keepParent "$app" "$out/$name.zip"
  (cd "$out" && shasum -a 256 "$name.zip" > "$name.zip.sha256")
  ln -s /Applications "$work/pack-$arch/Applications"
  # hdiutil sometimes answers "Resource busy" on build machines while the system looks into the new image: try again (-ov replaces a half-made one)
  for try in 1 2 3 4 5 6 7 8; do
    if hdiutil create -ov -volname "Capture $version" -size "$(( $(du -sm "$work/pack-$arch" | cut -f1) * 5 / 4 + 60 ))m" -srcfolder "$work/pack-$arch" -format UDZO "$out/$name.dmg"; then break; fi
    if [ "$try" = 8 ]; then echo "The disk image could not be made" >&2; exit 1; fi
    sleep $((try * 3))
  done
done
ls -lh "$out"
