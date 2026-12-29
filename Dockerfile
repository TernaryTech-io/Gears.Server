# The Gears server: the API, with every database provider in it (its settings pick one). The Studio
# is an image of its own (Gears.Studio), whose nginx sends the API's addresses here.
#
#   docker build -t gears-server .
#
# The runtime image is the .NET SDK, not just ASP.NET: Gears builds, packs and runs the projects it
# generates (dotnet, git). It carries a feed (/app/packages) with the Gears.* packages those projects
# restore. nuget.org can't be that feed, though it has them: a project's nuget.config maps Gears.* to
# the feed and everything else to nuget.org, and NuGet drops the mapping of one of two equal addresses.

ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src
# The packages in a layer of their own, restored again only when these files change.
COPY Directory.Build.props Directory.Packages.props nuget.config Gears.Server.csproj ./
RUN dotnet restore Gears.Server.csproj
# The feed: the released packages the templates name, and what they need.
COPY eng/test-feed.sh eng/
RUN bash eng/test-feed.sh
COPY . ./
ARG VERSION=0.0.0-local
RUN dotnet publish Gears.Server.csproj -c Release -o /app --no-restore --nologo -p:Version=${VERSION}

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION}
RUN apt-get update \
    && apt-get install -y --no-install-recommends git \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app ./
COPY --from=build /src/artifacts/feed ./packages
COPY --chmod=755 docker/entrypoint.sh /usr/local/bin/gears-entrypoint

# Everything Gears keeps (Data Protection keys, project repositories, environments, hosts) is
# under /app/data: mount a volume or a host folder there. The entrypoint runs Gears as the
# folder's owner (the image's app user for a volume), never as root.
RUN mkdir -p /app/data && chown -R app:app /app/data

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    Gears__DataPath=/app/data \
    Gears__Workspaces__PackageFeed=/app/packages

EXPOSE 8080
VOLUME ["/app/data"]
ENTRYPOINT ["gears-entrypoint", "dotnet", "Gears.Server.dll"]
