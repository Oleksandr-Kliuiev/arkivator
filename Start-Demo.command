#!/bin/zsh
set -eu
cd "$(dirname "$0")"
export PATH="$HOME/.dotnet:/opt/homebrew/opt/node@22/bin:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1
if curl -q -fsS --max-time 1 http://127.0.0.1:5176/health >/dev/null 2>&1; then
  print "Demo: http://127.0.0.1:5176/"
  exit 0
fi
npm --prefix addin run build
cd demo
exec dotnet run --no-restore
