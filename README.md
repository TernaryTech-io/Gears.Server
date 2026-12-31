# Gears.Server

The server of [Gears](https://github.com/TernaryTech-io/Gears), a self-hosted low-code builder for
data-driven applications.

It's the ASP.NET Core host: the Studio's API, sign-in, setup, licensing check-ins, and the way to the
apps Gears runs. What Gears does (projects, models, pipelines, its database) is in
[Gears.Core](https://github.com/TernaryTech-io/Gears.Core), which this uses as a package. The web UI is
[Gears.Studio](https://github.com/TernaryTech-io/Gears.Studio).

> To run Gears, start from the [Gears](https://github.com/TernaryTech-io/Gears) repository: its Docker
> Compose files run the server, the Studio and a database together. This one is for working on the
> server.

## Run it

Needs the .NET 10 SDK and git, which Gears also uses to build and keep the projects it generates.

```
dotnet run        # http://localhost:5180, in the Development environment
```

- **The first start** logs a setup link (`/setup?code=…`), which makes the first admin.
- **The Studio** isn't in this repository. With Gears.Studio cloned beside this one, or in the Gears
  repository's `src/`, run `npm install`, then either:
  - `npm run dev` there, for the Studio at http://localhost:5173, which passes the API's addresses on
    to this server;
  - `npm run build` there, which builds it into this server's `wwwroot`. The server then serves it.
    The folder this repository is in must be named `Server`.
- **Data** is in `data/`: the SQLite database, keys, project repositories and running apps. Delete it
  to start over.
- **Licensing** in Development is the local stub, which approves setup by itself and licenses the
  Enterprise edition.

An admin who can't sign in gets a temporary password with:

```
dotnet run -- reset-admin you@example.com
```

## What's inside

| Path | What |
|---|---|
| `Program.cs`, `GearsServer.cs` | Startup: the services, the middleware and every group of endpoints. |
| `Endpoints/` | The API, a file per area, and the background services that go with them. |
| `Auth/` | Sign-in: sessions, OpenID Connect, SAML 2.0 and GitHub providers, second factors, rate limits and the CLI's sign-in. |
| `docker/`, `Dockerfile` | The image. |
| `eng/` | `test-feed.sh`, the packages the tests need, and `release.sh`, which tags releases. |
| `tests/` | The tests. |

What the server answers:

| Address | What |
|---|---|
| `/api/…` | The Studio's and the CLI's API. |
| `/apps/{environment}/{stub}/…` | A project's running app, through a proxy that checks the user's role. |
| `/{environment}/api/{interface}/{model}` | The same apps' APIs, for Api Keys. |
| `/docs/{environment}/{stub}/openapi.json` | API documentation a project has published (`.yaml` too). |
| `/hooks/{environment}/{stub}/…` | Webhooks that start workflows. |
| `/hooks-test/{token}/…` | One test call to a webhook that a Builder is listening on in the Studio. |
| `/scim/v2` | Provisioning by identity providers. |
| anything else | The Studio, when it's in `wwwroot`. |

**A new address** outside these also needs a line in the Studio's `docker/nginx.conf.template`, and in the
proxy in its `vite.config.ts` if it's used in development. Otherwise the Studio answers it with its own
page.

## Settings

Settings are ASP.NET Core's: `appsettings.json`, or environment variables with `__` for `:`
(`Gears__PublicUrl`). The `GEARS_*` variables in the Gears repository's `.env` are turned into these by its
Compose files and `start-gears.ps1`; the server itself doesn't read them.

| Setting | Default | What |
|---|---|---|
| `Gears:DataPath` | `data` | Where Gears keeps its files. The default SQLite database has a path of its own, in its connection string. |
| `Gears:PublicUrl` | each request's address | The address people use, when a proxy hides it. Identity providers' redirect addresses are made from it. |
| `Gears:TrustedProxies` | none | Reverse proxies whose forwarded headers are believed: addresses or networks. |
| `Gears:StudioUrl` | the public address | Where the Studio is, when this server doesn't serve it. `http://localhost:5173` in Development. |
| `Gears:Licensing:Mode` | `Platform` | `Platform`, or `Dev` for the local stub. `Dev` in Development. |
| `Gears:Licensing:DevEdition` | `Community` | The edition the stub licenses. `Enterprise` in Development. |
| `Gears:SignIn:…` | | Session lengths, lockouts and rate limits: `Auth/SignInOptions.cs`. |
| `Gears:Workspaces:PackageFeed` | nuget.org | The feed generated projects take `Gears.*` packages from. Ternary's own in Development, `/app/packages` in the image. |
| `Gears:Workspaces:GearsDataVersion` | none | One version for every Gears package in generated projects, for a feed packed from source. |
| `TernaryData:DataSources:Gears` | SQLite, `data/gears.db` | The Gears database: its `Provider` (`Sqlite`, `PgSql`, `MsSql`, `MySql`, `MongoDb` or `LiteDb`) and `ConnectionString`. |

## Tests

```
bash eng/test-feed.sh      # once, and after a package version changes
cd tests                   # its global.json picks the test runner
dotnet test --project Gears.Server.Tests
```

- **Whole projects:** many tests make, build and run real projects, about a minute each and four at a
  time. They use the packages `eng/test-feed.sh` puts in `artifacts/feed`, and are skipped without them.
- **Leave those out** with `--filter-not-trait "Category=Integration"`.
- **Containers:** the S3, SFTP, SMB and WebDAV tests start servers in Docker.
- **PostgreSQL:** some query tests also run against it when `GEARS_TEST_PGSQL` has a connection string
  with a `{db}` placeholder: `Host=localhost;Username=postgres;Password=…;Database={db}`.

## Gears packages

Their versions are at the top of `Directory.Packages.props`: Gears.Core, the connectors shipped with the
server (S3, SFTP, SMB, WebDAV, OpenSearch and Elasticsearch), the templates new projects are made from,
and the CLI the tests run.

To try changes to the templates, build with a working copy of
[Gears.Templates](https://github.com/TernaryTech-io/Gears.Templates):

```
dotnet run -p:GearsTemplatesPath=<Gears.Templates>/content
```

## The Docker image

```
docker build -t gears-server .
```

- It listens on port 8080 and keeps everything in `/app/data`: mount a volume or a folder there. Gears
  runs as the folder's owner, never as root.
- It's made on the .NET SDK, not just ASP.NET, since Gears builds and runs the projects it generates.
  The Gears packages they need are in the image.
- It has no Studio in it. That's an image of its own, whose nginx sends the API's addresses here.

## Releases

Every merge to main is a release. Gitea builds it and tags the commit with the next patch version
(`eng/release.sh`). The tag is mirrored to GitHub, whose workflow publishes
`ghcr.io/ternarytech-io/gears.server` at that version and as `latest`.

For a new minor or major, raise `VersionPrefix` in `Directory.Build.props`: `0.5.0` there makes the next
release `0.5.1`. When a change needs the Studio too, merge the server's first.

## Third-party licenses

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
