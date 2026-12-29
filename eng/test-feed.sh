#!/usr/bin/env bash
# Fills artifacts/feed with the Gears packages a generated project uses, so the tests that build whole projects
# can run (they're skipped without it). They are the packages the templates name, with the Gears.Core this server
# uses, from nuget.config's feeds. A package that Gears.Core needs a later version of gets that one, as in the
# projects the server makes (GearsPackages in Gears.Core).
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
work=$root/artifacts/feed-restore
rm -rf "$work" "$root/artifacts/feed"
mkdir -p "$work" "$root/artifacts/feed"
cd "$root"

dotnet restore Gears.Server.csproj
templates=$(dotnet msbuild Gears.Server.csproj -getProperty:GearsTemplatesPath | tr -d '\r')
core=$(dotnet msbuild Gears.Server.csproj -getProperty:GearsCoreVersion | tr -d '\r')
cache=$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //' | tr -d '\r' | tr '\\' '/')
nuspec=${cache%/}/gears.core/$core/gears.core.nuspec
[ -f "$nuspec" ] || { echo "There's no $nuspec, which the restore should have made." >&2; exit 1; }
{
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
  echo '<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup>'
  tr -d '\r' < "$templates/gears-solution/Directory.Packages.props" \
    | sed -nE 's/.*Include="(Gears\.[^"]+)" Version="([^"]+)".*/\1 \2/p' | while read -r id version; do
    if [ "$version" = GEARS_DATA_VERSION ]; then version=$core; fi
    needed=$(sed -nE "s/.*<dependency id=\"${id//./\\.}\" version=\"([^\"]+)\".*/\1/p" "$nuspec" | head -n 1)
    version=$(printf '%s\n' "$version" "${needed:-$version}" | sort -V | tail -n 1)
    echo "<PackageReference Include=\"$id\" Version=\"$version\" />"
  done
  echo '</ItemGroup></Project>'
} > "$work/feed.csproj"
dotnet restore "$work/feed.csproj"
grep -oE '"path": "gears\.[^"]+"' "$work/obj/project.assets.json" | cut -d'"' -f4 | sort -u | while read -r package; do
  cp "${cache%/}/$package"/*.nupkg "$root/artifacts/feed/"
done
rm -rf "$work"
echo "artifacts/feed has $(ls "$root/artifacts/feed" | wc -l) packages."
