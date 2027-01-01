#!/bin/bash
# PonExplorer.app を、このフォルダの直下に作る
set -euo pipefail
cd "$(dirname "$0")"

swift build -c release
version=$(sed -n 's/.*static let text = "\(.*\)"/\1/p' Sources/PonExplorer/Tab.swift)
new=.build/PonExplorer.app
mkdir -p "$new/Contents/MacOS"
cp "$(swift build -c release --show-bin-path)/PonExplorer" "$new/Contents/MacOS/PonExplorer"

cat > "$new/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key><string>PonExplorer</string>
  <key>CFBundleIdentifier</key><string>local.ponexplorer</string>
  <key>CFBundleName</key><string>PonExplorer</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleDevelopmentRegion</key><string>ja</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>CFBundleDocumentTypes</key>
  <array>
    <dict>
      <key>CFBundleTypeName</key><string>フォルダ</string>
      <key>CFBundleTypeRole</key><string>Viewer</string>
      <key>LSHandlerRank</key><string>Alternate</string>
      <key>LSItemContentTypes</key><array><string>public.folder</string></array>
    </dict>
  </array>
</dict>
</plist>
EOF

codesign --force --sign - "$new"
# 前のアプリはごみ箱へ移す
if [ -e PonExplorer.app ]; then mv PonExplorer.app "$HOME/.Trash/PonExplorer-$(date +%Y%m%d-%H%M%S).app"; fi
mv "$new" PonExplorer.app
echo "できた: $PWD/PonExplorer.app"
