#!/bin/sh
set -eu

root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
revision=507bb6e52d209f2e923ac27493478d4661b2fb1b

dotnet build "$root/src/NoJsonSchema.Cli" -f net10.0
for version in v1 v2; do
    curl -fsSL "https://raw.githubusercontent.com/agentclientprotocol/agent-client-protocol/$revision/schema/$version/schema.json" -o "$tmp/$version.json"
done

cp "$root/tests/Acp/Program.cs" "$tmp/"
cat > "$tmp/Acp.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
PROJECT
for style in Class Record; do
    for version in v1 v2; do
        dotnet "$root/src/NoJsonSchema.Cli/bin/Debug/net10.0/NoJsonSchema.Cli.dll" generate \
            -i "$tmp/$version.json" -o "$tmp/$version" -n "Acp$version" \
            --type-style "$style" --use-required > "$tmp/$version.log"
        tail -1 "$tmp/$version.log"
    done
    dotnet run --project "$tmp/Acp.csproj"
done
