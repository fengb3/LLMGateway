#!/usr/bin/env bash
# Probe Docker's actual ignore semantics using only synthetic input.
set -euo pipefail
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
context="$scratch/context"
project="$context/src/LLMGateway"
mkdir -p "$project"/{secrets,obj,Properties}
cp .dockerignore "$context/"
touch "$context"/{global.json,Directory.Build.props,.env}
touch "$project"/{Program.cs,LLMGateway.csproj,appsettings.json,appsettings.Development.json}
touch "$project"/{gateway.db,gateway.db-wal,gateway.db-shm,old.sqlite,admin.key}
touch "$project"/{secrets/Private.cs,obj/Generated.cs,Properties/launchSettings.json}
printf 'FROM scratch\nCOPY . /\n' | docker build -f - \
  --output "type=local,dest=$scratch/export" "$context"
cd "$scratch/export"
diff -u <(printf '%s\n' Directory.Build.props global.json src/LLMGateway/{LLMGateway.csproj,Program.cs}) \
  <(find . -type f -printf '%P\n' | LC_ALL=C sort)
