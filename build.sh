#!/usr/bin/env bash
# Build AwLite.exe + awctl.exe with the .NET Framework compiler that ships with Windows
# (no SDK needed), then copy them to dist/ and to %LOCALAPPDATA%\AwLite.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
csc=/mnt/c/Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe
ps=/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe

localappdata="$("$ps" -NoProfile -NonInteractive -Command '[Environment]::GetFolderPath("LocalApplicationData")' </dev/null | tr -d '\r')"
install_dir="$(wslpath "$localappdata")/AwLite"
build_dir="$install_dir/build"

rm -rf "$build_dir"
mkdir -p "$build_dir" "$here/dist"
cp "$here"/src/* "$build_dir"/

common=(/nologo /optimize+ /warn:4 /r:System.Management.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll)
(
  cd "$build_dir"
  "$csc" "${common[@]}" /target:winexe /out:AwLite.exe /win32manifest:AwLite.manifest \
    /r:System.Windows.Forms.dll Awcc.cs AwccServices.cs DellSmbios.cs SmbiosTokens.cs Display.cs Power.cs Modes.cs Config.cs Tray.cs
  "$csc" "${common[@]}" /target:exe /out:awctl.exe /win32manifest:awctl.manifest \
    Awcc.cs AwccServices.cs DellSmbios.cs SmbiosTokens.cs Power.cs Modes.cs Config.cs Cli.cs
)

cp "$build_dir"/AwLite.exe "$build_dir"/awctl.exe "$here/dist/"
if ! cp "$build_dir"/AwLite.exe "$build_dir"/awctl.exe "$install_dir/" 2>/dev/null; then
  echo "Built, but couldn't update $install_dir (is AwLite running? Exit it from the tray and re-run)." >&2
  exit 1
fi
rm -rf "$build_dir"
echo "Built dist/AwLite.exe and dist/awctl.exe"
echo "Installed to $localappdata\\AwLite"
