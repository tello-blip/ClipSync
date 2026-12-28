#!/bin/bash
# Installa ClipSync per l'utente corrente (~/.local, senza root). Copia solo file: non usa .NET.
# Per rimuoverlo: ./install.sh --uninstall   (la chiave in ~/.config/ClipSync resta)
set -euo pipefail

bin="$HOME/.local/bin/clipsync"
app="${XDG_DATA_HOME:-$HOME/.local/share}/applications/clipsync.desktop"

if [[ "${1:-}" == --uninstall ]]; then
    pkill -u "$UID" -x clipsync || true
    rm -f "$bin" "$app" "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/clipsync.desktop"
    echo "ClipSync rimosso."
    exit
fi

built="$(dirname "$(readlink -f "$0")")/../../dist/linux/clipsync"
[[ -x "$built" ]] || { echo "Manca dist/linux/clipsync: crealo con pc/ClipSync.Linux/build.sh" >&2; exit 1; }

for cmd in wl-paste kdialog; do
    command -v "$cmd" >/dev/null || {
        echo "Manca $cmd. Installa i requisiti con: sudo dnf install wl-clipboard kdialog" >&2
        exit 1
    }
done

pkill -u "$UID" -x clipsync || true # la versione precedente, se è in esecuzione
install -Dm755 "$built" "$bin"
mkdir -p "$(dirname "$app")"
cat > "$app" <<EOF
[Desktop Entry]
Type=Application
Name=ClipSync
Comment=Appunti dal PC al telefono
Exec="$bin"
Icon=klipper
Terminal=false
Categories=Utility;
EOF
echo "Installato in $bin. Avvialo dal menu delle applicazioni (ClipSync)."
