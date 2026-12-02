#!/bin/sh
# Builds the floating pet into an app: build.sh <path of the .app to make>
#
# Prints "built" when it compiled, "current" when the app was already built
# from this source. Needs macOS and Xcode's command line tools (swiftc).
set -eu

app=$1
here=$(cd "$(dirname "$0")" && pwd)
source="$here/DeskPets.swift"
binary="$app/Contents/MacOS/desk-pets-overlay"
stamp="$app/Contents/Resources/source.sha256"

if [ "$(uname)" != "Darwin" ]; then
  echo "The floating pet runs on macOS only." >&2
  exit 2
fi
if ! xcrun --find swiftc >/dev/null 2>&1; then
  echo "Building the floating pet needs Xcode's command line tools. Install them with: xcode-select --install" >&2
  exit 3
fi

hash=$(shasum -a 256 "$source" | cut -d' ' -f1)
if [ -x "$binary" ] && [ -f "$stamp" ] && [ "$(cat "$stamp")" = "$hash" ]; then
  echo current
  exit 0
fi

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/Desk Pets.app/Contents/MacOS" "$work/Desk Pets.app/Contents/Resources"
xcrun swiftc -O -swift-version 5 -target "$(uname -m)-apple-macos13.0" \
  -module-cache-path "$work/cache" \
  -o "$work/Desk Pets.app/Contents/MacOS/desk-pets-overlay" "$source"
cat >"$work/Desk Pets.app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key><string>desk-pets-overlay</string>
  <key>CFBundleIdentifier</key><string>com.vanishsvault.desk-pets.overlay</string>
  <key>CFBundleName</key><string>Desk Pets</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST
printf '%s' "$hash" >"$work/Desk Pets.app/Contents/Resources/source.sha256"
codesign --force --sign - "$work/Desk Pets.app" >/dev/null 2>&1

mkdir -p "$(dirname "$app")"
rm -rf "$app"
mv "$work/Desk Pets.app" "$app"
echo built
