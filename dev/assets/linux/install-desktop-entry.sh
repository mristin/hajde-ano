#!/bin/sh
# Add Hajde Ano to the application menu of the current user, with its icon.
#
# Usage:
#   ./install-desktop-entry.sh              install (or update) the menu entry
#   ./install-desktop-entry.sh --uninstall  remove it again
#
# Only files in your home directory are written:
#   ~/.local/share/applications/hajde-ano.desktop
#   ~/.local/share/icons/hicolor/256x256/apps/hajde-ano.png
# Nothing is downloaded and no administrator rights are needed. Run the script again
# after moving the HajdeAno folder.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
data=${XDG_DATA_HOME:-"$HOME/.local/share"}
entry="$data/applications/hajde-ano.desktop"
icon="$data/icons/hicolor/256x256/apps/hajde-ano.png"

if [ "${1:-}" = "--uninstall" ]; then
    rm -f "$entry" "$icon"
    echo "Removed the menu entry of Hajde Ano."
    exit 0
fi

if [ ! -x "$here/HajdeAno" ]; then
    echo "HajdeAno was not found next to this script ($here)." >&2
    exit 1
fi

mkdir -p "$(dirname "$entry")" "$(dirname "$icon")"
cp "$here/hajde-ano.png" "$icon"

# The window class must match StartupWMClass, so that the desktop shows this icon for
# the running window (see X11PlatformOptions.WmClass in Program.cs).
cat > "$entry" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Hajde Ano
Comment=Anonymize case descriptions locally before sending them to an AI service
Exec="$here/HajdeAno"
Path=$here
Icon=hajde-ano
Terminal=false
Categories=Office;
StartupWMClass=HajdeAno
DESKTOP

# Refresh the caches where the tools exist; the entry works without them, too.
command -v update-desktop-database >/dev/null 2>&1 &&
    update-desktop-database "$data/applications" >/dev/null 2>&1 || true
command -v gtk-update-icon-cache >/dev/null 2>&1 &&
    gtk-update-icon-cache -q -t "$data/icons/hicolor" >/dev/null 2>&1 || true

echo "Added Hajde Ano to the application menu."
