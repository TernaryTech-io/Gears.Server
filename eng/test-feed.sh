#!/usr/bin/env bash
# Fills artifacts/feed with the Gears packages a generated project uses, so the tests that build whole projects
# can run (they're skipped without it). They are the packages the templates name, with the Gears.Core this server
# uses, from nuget.config's feeds.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
work=$root/artifacts/feed-restore
rm -rf "$work" "$root/artifacts/feed"
mkdir -p "$work" "$root/artifacts/feed"
cd "$root"

dotnet restore Gears.Server.csproj
templates=$(dotnet msbuild Gears.Server.csproj -getProperty:GearsTemplatesPath | tr -d '\r')
core=$(dotnet msbuild Gears.Server.csproj -getProperty:GearsCoreVersion | tr -d '\r')
{
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
  echo '<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup>'
  grep -oE 'Include="Gears\.[^"]+" Version="[^"]+"' "$templates/gears-solution/Directory.Packages.props" | sed "s/^/<PackageReference /; s/\$/ \/>/; s/GEARS_DATA_VERSION/$core/"
  echo '</ItemGroup></Project>'
} > "$work/feed.csproj"
dotnet restore "$work/feed.csproj"
cache=$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //' | tr -d '\r' | tr '\\' '/')
grep -oE '"path": "gears\.[^"]+"' "$work/obj/project.assets.json" | cut -d'"' -f4 | sort -u | while read -r package; do
  cp "${cache%/}/$package"/*.nupkg "$root/artifacts/feed/"
done
rm -rf "$work"
echo "artifacts/feed has $(ls "$root/artifacts/feed" | wc -l) packages."
