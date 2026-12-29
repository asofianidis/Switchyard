#!/usr/bin/env bash
# Builds what people download, into artifacts/. Run it on the system it is for:
#   packaging/package.sh osx-arm64 | osx-x64 | win-x64 | linux-x64 | linux-arm64  [version]
set -euo pipefail
cd "$(dirname "$0")/.."
rid=$1
version=${2:-$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)}
name="Switchyard-$version-$rid"
work=artifacts/work/$rid
rm -rf "$work"
mkdir -p "$work"
# ReadyToRun compiles ahead of time, so that the app starts faster. The files get larger.
dotnet publish src/Switchyard.App -c Release -r "$rid" --self-contained -p:PublishReadyToRun=true -p:Version="$version" -p:DebugType=none -o "$work/app"

case $rid in
osx-*)
  bundle="$work/dmg/Switchyard.app"
  mkdir -p "$bundle/Contents/Resources"
  mv "$work/app" "$bundle/Contents/MacOS"
  sed "s/VERSION/$version/" packaging/Info.plist > "$bundle/Contents/Info.plist"
  cp packaging/icon.icns "$bundle/Contents/Resources/"
  # "-" makes a signature without an identity: enough to run, but macOS still warns about downloads.
  if [ "${SIGN_IDENTITY:--}" = "-" ]; then codesign --force --deep --sign - "$bundle"
  else codesign --force --deep --options runtime --timestamp --entitlements packaging/entitlements.plist --sign "$SIGN_IDENTITY" "$bundle"; fi
  codesign --verify --deep --strict "$bundle"
  ln -s /Applications "$work/dmg/Applications"
  rm -f "artifacts/$name.dmg"
  hdiutil create -quiet -volname Switchyard -srcfolder "$work/dmg" -format UDZO "artifacts/$name.dmg"
  if [ "${SIGN_IDENTITY:--}" != "-" ]; then codesign --timestamp --sign "$SIGN_IDENTITY" "artifacts/$name.dmg"; fi
  if [ -n "${NOTARY_PROFILE:-}" ]; then
    notary() { xcrun notarytool "$@" --keychain-profile "$NOTARY_PROFILE" ${NOTARY_KEYCHAIN:+--keychain "$NOTARY_KEYCHAIN"}; }
    # notarytool can succeed although Apple refused the file, so read the answer, and show why.
    notary submit "artifacts/$name.dmg" --wait --timeout 45m | tee "$work/notary.txt"
    if ! grep -q 'status: Accepted' "$work/notary.txt"; then
      notary log "$(sed -n 's/^ *id: //p' "$work/notary.txt" | head -1)" || true
      exit 1
    fi
    xcrun stapler staple "artifacts/$name.dmg"
    spctl --assess --type open --context context:primary-signature --verbose "artifacts/$name.dmg"
  fi
  ;;
win-*)
  # SIGN_COMMAND is a program that signs the file it is given. Inno Setup calls it again for the installer and the uninstaller.
  signing=()
  if [ -n "${SIGN_COMMAND:-}" ]; then
    "$SIGN_COMMAND" "$(cygpath -w "$PWD/$work/app/Switchyard.exe")"
    signing=("/Ssign=\$q$(cygpath -w "$SIGN_COMMAND")\$q \$f" /DSigned)
  fi
  iscc=$(command -v iscc || echo "/c/Program Files (x86)/Inno Setup 6/ISCC.exe")
  MSYS2_ARG_CONV_EXCL='*' "$iscc" /Q ${signing[@]+"${signing[@]}"} "/DVersion=$version" "/DName=$name-setup" "/DSource=$(cygpath -w "$PWD/$work/app")" "/DOutput=$(cygpath -w "$PWD/artifacts")" packaging/windows.iss
  rm -f "artifacts/$name.zip"
  (cd "$work" && mv app Switchyard && 7z a -bso0 "../../$name.zip" Switchyard)
  ;;
linux-*)
  arch=$([ "$rid" = linux-arm64 ] && echo arm64 || echo amd64)
  root="$work/deb"
  mkdir -p "$root/opt" "$root/DEBIAN" "$root/usr/bin" "$root/usr/share/applications" "$root/usr/share/icons/hicolor/512x512/apps"
  mv "$work/app" "$root/opt/switchyard"
  ln -s /opt/switchyard/Switchyard "$root/usr/bin/switchyard"
  cp packaging/switchyard.desktop "$root/usr/share/applications/"
  cp packaging/icon.png "$root/usr/share/icons/hicolor/512x512/apps/switchyard.png"
  cat > "$root/DEBIAN/control" <<CONTROL
Package: switchyard
Version: $version
Architecture: $arch
Maintainer: Switchyard <https://github.com/asofianidis/Switchyard>
Homepage: https://github.com/asofianidis/Switchyard
Section: devel
Depends: libc6, libgcc-s1, libstdc++6, libx11-6, libice6, libsm6, libfontconfig1, ca-certificates
Recommends: git, gh, libnotify-bin, libwebkit2gtk-4.1-0
Description: Run coding agents side by side
CONTROL
  dpkg-deb --root-owner-group --build "$root" "artifacts/$name.deb" > /dev/null
  tar -czf "artifacts/$name.tar.gz" -C "$root/opt" switchyard
  ;;
*) echo "Unknown system: $rid" >&2; exit 1 ;;
esac
rm -rf "$work"
ls -lh artifacts/"$name"*
