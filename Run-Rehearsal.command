#!/bin/zsh
set -eu
cd "$(dirname "$0")"
export PATH="$HOME/.dotnet:/opt/homebrew/opt/node@22/bin:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1
export npm_config_offline=true
export npm_config_update_notifier=false
print "Arkiver · локальный прогон на синтетических письмах"
npm --prefix addin run build
dotnet build Arkiver.slnx -c Release --no-restore
node addin/tests/rehearse.mjs
