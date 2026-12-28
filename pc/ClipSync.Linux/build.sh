#!/bin/bash
# Compila ClipSync in un eseguibile nativo: dist/linux/clipsync. Serve solo a chi modifica il codice.
# Il compilatore .NET viene scaricato in .toolchain/ e non lascia nulla fuori da questa cartella.
# Dopo la compilazione .toolchain/ si può cancellare: ClipSync non ne ha bisogno per funzionare.
set -euo pipefail

root="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
tools="$root/.toolchain"

for cmd in gcc curl; do
    command -v "$cmd" >/dev/null || { echo "Manca $cmd. Installa: sudo dnf install gcc zlib-ng-compat-devel curl" >&2; exit 1; }
done
case "$(uname -m)" in
    x86_64) rid=linux-x64 ;;
    aarch64) rid=linux-arm64 ;;
    *) echo "Architettura non supportata: $(uname -m)" >&2; exit 1 ;;
esac

# Everything .NET and NuGet would write to the home or to /tmp goes to .toolchain instead.
mkdir -p "$tools/home" "$tools/tmp"
unset XDG_DATA_HOME XDG_CONFIG_HOME XDG_CACHE_HOME
export HOME="$tools/home" TMPDIR="$tools/tmp" NUGET_PACKAGES="$tools/nuget" DOTNET_ROOT="$tools/dotnet" DOTNET_CLI_HOME="$tools/home"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_EnableDiagnostics=0 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export MSBUILDDISABLENODEREUSE=1 # no compiler process stays running afterwards

if [[ ! -x "$tools/dotnet/dotnet" ]]; then
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$tools/dotnet-install.sh"
    bash "$tools/dotnet-install.sh" --channel 10.0 --install-dir "$tools/dotnet" --no-path
fi

"$tools/dotnet/dotnet" publish "$root/pc/ClipSync.Linux/ClipSync.Linux.csproj" -c Release -r "$rid" \
    -p:UseSharedCompilation=false -o "$tools/out"
install -Dm755 "$tools/out/clipsync" "$root/dist/linux/clipsync"
echo "Creato dist/linux/clipsync. Per installarlo: pc/ClipSync.Linux/install.sh"
