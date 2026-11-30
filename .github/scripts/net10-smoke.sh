#!/usr/bin/env bash
# Proves the packed tool still runs on a .NET 10-only machine: the net10.0 asset is picked by a
# .NET 10 SDK, starts on the .NET 10 runtime, and answers a real Roslyn call through the .NET 10
# SDK's MSBuild. Usage: net10-smoke.sh <dir-with-RoselineMCP.*.nupkg>
set -euo pipefail

pkg_dir="$(cd "$1" && pwd)"
pkg="$(ls "$pkg_dir"/RoselineMCP.*.nupkg | head -1)"

for tfm in net10.0 net11.0; do
  unzip -l "$pkg" "tools/$tfm/any/DotnetToolSettings.xml" > /dev/null \
    || { echo "::error::$pkg has no tools/$tfm/any/DotnetToolSettings.xml"; exit 1; }
done

sdk10="$(dotnet --list-sdks | awk '/^10\./ {v=$1} END {print v}')"
[ -n "$sdk10" ] || { echo "::error::no .NET 10 SDK installed"; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"
printf '{"sdk":{"version":"%s","rollForward":"disable"}}' "$sdk10" > global.json
echo "SDK in use: $(dotnet --version)"

# Pin the exact local version: in CI's shallow clone MinVer stamps something like 1.1.0-alpha.0,
# and an unpinned install would happily take the higher (net11.0-only) release from nuget.org.
ver="$(unzip -p "$pkg" RoselineMCP.nuspec | sed -n 's:.*<version>\(.*\)</version>.*:\1:p')"
dotnet tool install RoselineMCP --tool-path ./tools --add-source "$pkg_dir" --version "$ver"
dll="$work/tools/.store/roselinemcp/$ver/roselinemcp/$ver/tools/net10.0/any/RoselineMCP.dll"

mkdir sample && cp global.json sample/ && cd sample
dotnet new console -n Sample -o . >/dev/null
printf 'namespace Sample;\npublic class Greeter { public string Hello(string n) => "hi " + n; }\n' > Greeter.cs

out="$work/out.jsonl"
{
  printf '%s\n' \
    '{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"net10-smoke","version":"1"}}}' \
    '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
    '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"search_symbols","arguments":{"query":"Greeter"}}}'
  # Keep stdin open until the answer arrives (stdin EOF shuts the server down).
  for _ in $(seq 180); do grep -q '"id":1' "$out" 2>/dev/null && break; sleep 1; done
} | dotnet "$dll" > "$out" 2> "$work/err.log" || true

grep -m1 'Runtime:' -A0 "$work/err.log" || true
if grep '"id":1' "$out" | grep -q 'Sample.Greeter'; then
  echo "✅ net10.0 asset answered search_symbols on .NET 10"
else
  echo "::error::net10.0 asset did not answer search_symbols on .NET 10"
  cat "$out"; tail -50 "$work/err.log"
  exit 1
fi
