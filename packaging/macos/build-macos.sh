#!/usr/bin/env bash
# Builds "DUSMP Launcher.app" for macOS from Linux, and zips it.
#
#   packaging/macos/build-macos.sh [x64|arm64] [--macos12]
#
# --macos12 swaps the WebView layer (Photino 3.2.3) for the older one that still
# supports macOS 12 and 13. The default (Photino 4.0.16) needs macOS 14.
#
# x64 is the Intel build. It also runs on Apple Silicon through Rosetta 2, so it is
# the one build that covers every Mac. arm64 is the native Apple Silicon build.
#
# Nothing here can run the app: that needs a Mac. What is checked is the bundle's
# structure, the executable's architecture and the files the app needs to start.
set -euo pipefail
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd -- "$SCRIPT_DIR/../.." && pwd)"
ARCH="${1:-x64}"
case "$ARCH" in x64|arm64) ;; *) echo "usage: $0 [x64|arm64] [--macos12]" >&2; exit 2 ;; esac
PHOTINO=(); SUFFIX=""; LABEL="macos"
case "${2:-}" in
  "") ;;
  --macos12) PHOTINO=(-p:PhotinoVersion=3.2.3); SUFFIX="-macos12"; LABEL="macos12" ;;
  *) echo "usage: $0 [x64|arm64] [--macos12]" >&2; exit 2 ;;
esac
RID="osx-$ARCH"
DOTNET="${DOTNET:-$HOME/.dotnet/dotnet}"
VERSION="$(grep -m1 -o '<Version>[^<]*' "$ROOT/src/DusmpLauncher/DusmpLauncher.csproj" | sed 's/<Version>//')"
OUT="$ROOT/dist/macos-$ARCH$SUFFIX"
APP="$OUT/DUSMP Launcher.app"
ZIP="$OUT/DUSMP-Launcher-$VERSION-$LABEL-$ARCH.zip"

rm -rf "$OUT"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

# Not a single file: the native WebView library has to sit next to the program as a
# real file, and a bundle is where macOS expects that. It also means the launcher
# does not try to replace itself, which an installed app should not do on its own.
"$DOTNET" publish "$ROOT/src/DusmpLauncher" -c Release -r "$RID" --self-contained true \
  -p:DebugType=None -p:DebugSymbols=false "${PHOTINO[@]}" -o "$APP/Contents/MacOS" -v q --nologo

python3 -I - "$ROOT" "$APP" "$VERSION" "$ARCH" "$ZIP" <<'PY'
import os, plistlib, struct, sys, zipfile, subprocess, tempfile
root, app, version, arch, zip_path = sys.argv[1:]
macos = os.path.join(app, 'Contents', 'MacOS')
resources = os.path.join(app, 'Contents', 'Resources')

def slices(path):
    b = open(path, 'rb').read()
    def thin(off):
        cpu = struct.unpack_from('<i', b, off + 4)[0]; n = struct.unpack_from('<I', b, off + 16)[0]; q = off + 32; mv = 0
        for _ in range(n):
            cmd, size = struct.unpack_from('<II', b, q)
            if cmd == 0x32: mv = struct.unpack_from('<I', b, q + 12)[0]
            elif cmd == 0x24 and not mv: mv = struct.unpack_from('<I', b, q + 8)[0]
            q += size
        return cpu & 0xffffffff, mv
    if struct.unpack('<I', b[:4])[0] == 0xfeedfacf: return [thin(0)]
    if struct.unpack('>I', b[:4])[0] == 0xcafebabe:
        return [thin(struct.unpack('>5I', b[8 + i * 20:28 + i * 20])[2]) for i in range(struct.unpack('>I', b[4:8])[0])]
    return []

# The floor is whatever the most demanding library in the bundle was built for.
want_cpu = 0x01000007 if arch == 'x64' else 0x0100000c
floor = 0
for name in os.listdir(macos):
    path = os.path.join(macos, name)
    if os.path.isfile(path) and not os.path.islink(path):
        for cpu, mv in slices(path):
            if cpu == want_cpu: floor = max(floor, mv)
MIN_MACOS = '%d.%d' % (floor >> 16, (floor >> 8) & 255)

# --- icon: ICNS is a list of PNG chunks, which macOS has read since 10.7.
source = os.path.join(root, 'src', 'DusmpLauncher', 'UI', 'assets', 'icon.png')
chunks = []
with tempfile.TemporaryDirectory() as tmp:
    for code, size in (('ic07', 128), ('ic08', 256), ('ic09', 512)):
        png = os.path.join(tmp, f'{size}.png')
        subprocess.run(['convert', source, '-resize', f'{size}x{size}', '-strip', png], check=True)
        data = open(png, 'rb').read()
        chunks.append(code.encode() + struct.pack('>I', len(data) + 8) + data)
body = b''.join(chunks)
open(os.path.join(resources, 'DusmpLauncher.icns'), 'wb').write(b'icns' + struct.pack('>I', len(body) + 8) + body)

# --- Info.plist
plist = {
    'CFBundleName': 'DUSMP Launcher',
    'CFBundleDisplayName': 'DUSMP Launcher',
    'CFBundleIdentifier': 'online.dusmp.launcher',
    'CFBundleExecutable': 'DusmpLauncher',
    'CFBundleIconFile': 'DusmpLauncher',
    'CFBundlePackageType': 'APPL',
    'CFBundleInfoDictionaryVersion': '6.0',
    'CFBundleShortVersionString': version,
    'CFBundleVersion': version,
    'LSMinimumSystemVersion': MIN_MACOS,
    'LSApplicationCategoryType': 'public.app-category.games',
    'NSHighResolutionCapable': True,
    'NSPrincipalClass': 'NSApplication',
}
with open(os.path.join(app, 'Contents', 'Info.plist'), 'wb') as f: plistlib.dump(plist, f)

# --- checks
exe = os.path.join(macos, 'DusmpLauncher')
os.chmod(exe, 0o755)
head = open(exe, 'rb').read(8)
magic, cpu = struct.unpack('<II', head)
expected = 0x01000007 if arch == 'x64' else 0x0100000c
assert magic == 0xfeedfacf and cpu == expected, f'DusmpLauncher is not a {arch} Mach-O executable ({magic:#x}, {cpu:#x})'
for need in ('Photino.Native.dylib', 'libcoreclr.dylib', 'libhostfxr.dylib', 'libclrjit.dylib', 'DusmpLauncher.dll'):
    assert os.path.exists(os.path.join(macos, need)), f'missing {need} in the bundle'
assert plistlib.load(open(os.path.join(app, 'Contents', 'Info.plist'), 'rb'))['CFBundleExecutable'] == 'DusmpLauncher'
assert not any(os.path.islink(os.path.join(d, n)) for d, _, ns in os.walk(app) for n in ns), 'links inside the bundle'

# --- README next to the app: unsigned apps need one step the first time.
readme = f'''DUSMP Launcher {version} for macOS ({"Intel" if arch == "x64" else "Apple Silicon"})

1. Drag "DUSMP Launcher" into the Applications folder. Keep it there: an app opened straight
   from Downloads is run by macOS from a read-only copy, and cannot update itself.
2. The first time, macOS says it cannot check the app, because it is not signed by Apple.
   - macOS 14 and older: right-click the app, choose Open, then Open again.
   - macOS 15 and newer (including 26): open it once, then System Settings > Privacy & Security >
     scroll down > "Open Anyway".
   If macOS says the app is "damaged", run this in Terminal and open it again:
     xattr -dr com.apple.quarantine "/Applications/DUSMP Launcher.app"
3. Your accounts, settings and Minecraft data live in:
     ~/Library/Application Support/DusmpLauncher

The launcher updates itself when a new version is published. It also starts with your Mac and keeps
an icon in the menu bar so updates keep arriving; both can be turned off in Settings > Updates.
macOS may ask you to allow it under System Settings > General > Login Items.

Needs macOS {MIN_MACOS} or newer.{" This Intel build also runs on Apple Silicon Macs through Rosetta 2." if arch == "x64" else ""}
If it does not open, run this in Terminal and send what it prints:
  "/Applications/DUSMP Launcher.app/Contents/MacOS/DusmpLauncher"
'''
readme_path = os.path.join(os.path.dirname(app), 'LEIA-ME.txt')
open(readme_path, 'w', encoding='utf-8').write(readme)

# --- zip with the permission bits macOS needs to run the program
count = 0
with zipfile.ZipFile(zip_path, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    def add(path, arcname):
        global count
        info = zipfile.ZipInfo(arcname, date_time=(2026, 1, 1, 0, 0, 0))
        info.create_system = 3
        info.compress_type = zipfile.ZIP_DEFLATED
        mode = 0o755 if os.access(path, os.X_OK) and os.path.basename(path) in ('DusmpLauncher',) else 0o644
        info.external_attr = (0o100000 | mode) << 16
        with open(path, 'rb') as f: z.writestr(info, f.read())
        count += 1
    for d, dirs, files in os.walk(app):
        dirs.sort()
        for n in sorted(files):
            p = os.path.join(d, n)
            add(p, os.path.relpath(p, os.path.dirname(app)))
    add(readme_path, 'LEIA-ME.txt')
with zipfile.ZipFile(zip_path) as z:
    assert z.testzip() is None
    exe_info = z.getinfo('DUSMP Launcher.app/Contents/MacOS/DusmpLauncher')
    assert (exe_info.external_attr >> 16) & 0o111, 'the program lost its executable bit'
print(f'{count} files, {os.path.getsize(zip_path)/1048576:.1f} MB -> {zip_path}')
PY
