# Soukoku.Webdav usage guide

This guide covers setup, configuration, deployment, and extensibility for
Soukoku.Webdav. For a concise package overview, see the [README](README.md).

Embed a writable WebDAV server in an ASP.NET Core application.
Register a store, map an endpoint, and use your host's authentication and
authorization rather than running a separate document server.

**Status: experimental, single-instance implementation.** Independent WebDAV
conformance and real-client interoperability have not been certified.
Microsoft Office, Windows WebClient/Mini-Redirector, and Adobe Acrobat/Reader
are planned interoperability targets, not verified compatibility claims.

## Features

- `OPTIONS`, `GET`, `HEAD`, `PUT`, `DELETE`, `MKCOL`, `COPY`, `MOVE`,
  `PROPFIND`, `PROPPATCH`, `LOCK`, and `UNLOCK`.
- Physical filesystem storage with streaming downloads, byte ranges,
  conditional requests, and strong file ETags.
- Persistent custom XML properties and content metadata.
- Exclusive and shared write locks, depth zero/infinity, inherited coverage,
  refresh, expiration, and owner checks.
- Named stores, endpoint authorization policies, resource authorization hooks,
  and replaceable storage, locking, and coordination implementations.

This is a server library, not a WebDAV client or Windows drive-mounting tool.

## Requirements and installation

The library targets **.NET 10 and .NET 11**. Build this checkout with the
.NET 11 SDK, since the solution also targets .NET 11.

It references the ASP.NET Core shared framework, `Microsoft.AspNetCore.App`.
An ASP.NET Core host using `Microsoft.NET.Sdk.Web` already references that
framework; MVC and controllers are not required.

Install the NuGet package from your ASP.NET Core host project's directory:

```powershell
dotnet add package Soukoku.Webdav
```

For a prerelease version, add the `--prerelease` option.

## Quick start: local server

The following is a complete minimal host. **It allows anonymous reads and
writes. Use it only locally with disposable data.** See the authorization
section before exposing a mount to other users.

```csharp
using Soukoku.Webdav;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddWebdav().AddPhysicalFileSystem(options =>
{
    options.RootPath = Path.Combine(
        builder.Environment.ContentRootPath, "App_Data", "Documents");
    options.MetadataPath = Path.Combine(
        builder.Environment.ContentRootPath, "App_Data", "WebdavMetadata");
});

var app = builder.Build();

app.MapWebdav("/dav").AllowAnonymous();

app.Run();
```

Both storage paths must be absolute and must not overlap. The provider creates
missing directories. Keep metadata private and outside the served content
directory; it stores persistent properties, not lock state.

Run your host on a local HTTP endpoint:

```powershell
dotnet run --urls http://localhost:5000
```

Using `curl.exe` in PowerShell, inspect capabilities and list the collection:

```powershell
curl.exe -i -X OPTIONS http://localhost:5000/dav/
curl.exe -i -X PROPFIND -H "Depth: 1" http://localhost:5000/dav/
```

Create and download a file:

```powershell
curl.exe -i -X PUT -H "Content-Type: text/plain" --data-binary "Hello from WebDAV." http://localhost:5000/dav/hello.txt
curl.exe -i http://localhost:5000/dav/hello.txt
```

The new collection starts empty. A collection URL is not an HTML file browser:
use `PROPFIND` to list it, or `GET` a file URL to download content.

## Authentication and authorization

The library does not register authentication handlers or choose a credential
scheme. Configure authentication supported by your intended clients in the
host, and use HTTPS outside local development.

In a host **already configured with an authentication scheme**, add a policy
before `builder.Build()`:

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Documents", policy =>
        policy.RequireAuthenticatedUser());
});
```

Then replace the anonymous mapping with the following pipeline and endpoint:

```csharp
app.UseAuthentication();
app.UseAuthorization();

app.MapWebdav("/dav").RequireAuthorization("Documents");
```

This example admits every authenticated user. Add application-specific policy
requirements as appropriate. Desktop clients generally need authentication
challenges rather than HTML login redirects; verify the host's challenge
behavior with each intended client.

The default resource authorizer permits all operations inside the endpoint
boundary. For per-resource permissions, implement
[`IWebdavAuthorizer`](src/Soukoku.Webdav/IWebdavAuthorizer.cs) and register your
implementation with dependency injection. Checks can concern parents,
descendants, and COPY/MOVE destinations, including paths that do not exist yet;
do not authorize solely by the incoming request URL.

Authenticated lock owners need a stable name-identifier claim or identity name.
Anonymous clients share an ownership identity, but must still submit the
required lock tokens.

## Configuration and additional mounts

Pass `configureWebdav` when registering a physical store to change its limits.
For example, this registers a second, independent store:

```csharp
builder.Services.AddWebdav().AddPhysicalFileSystem(
    storage =>
    {
        storage.RootPath = Path.Combine(
            builder.Environment.ContentRootPath, "App_Data", "Archive");
        storage.MetadataPath = Path.Combine(
            builder.Environment.ContentRootPath, "App_Data", "ArchiveMetadata");
    },
    name: "archive",
    configureWebdav: limits =>
    {
        limits.MaxUploadBytes = 100L * 1024 * 1024;
        limits.RequestTimeout = TimeSpan.FromMinutes(2);
    });
```

Register it before building the host, then map it using its store name:

```csharp
app.MapWebdav("/archive", storeName: "archive")
    .RequireAuthorization("Documents");
```

Physical content and metadata directories must not overlap any other
registered physical store's directories. Mapping the same store name at
multiple URLs shares its content, coordination, and lock state; it does not
create isolated copies. COPY and MOVE cannot cross mounts.

Defaults in [`WebdavOptions`](src/Soukoku.Webdav/WebdavOptions.cs):

| Option | Default | Purpose |
| --- | --- | --- |
| `MaxUploadBytes` | 1 GiB | Maximum PUT body size |
| `MaxXmlBytes` | 1 MiB | XML request bodies and PROPPATCH dead-property values |
| `MaxEntries` | 10,000 | Maximum resources in a traversal, including its root |
| `DefaultLockTimeout` | 30 minutes | Lock lifetime when the client omits Timeout |
| `MaxLockTimeout` | 7 days | Maximum granted lifetime, including requests for Infinite |
| `RequestTimeout` | 5 minutes | Request deadline, including upload staging and response streaming |

Configure options during registration. Align Kestrel, IIS, and reverse-proxy
body limits and timeouts separately; library settings do not override them.

## Locking and custom implementations

Clients acquire locks with `LOCK`, refresh them before expiration, submit the
applicable tokens through the WebDAV `If` header on protected mutations, and
release them with `UNLOCK` and its `Lock-Token` header. Shared locks still
require an appropriate owned token. A depth-zero collection lock protects
membership, not the content of existing children; parent tokens may require
tagged `If` conditions. Use HTTP validators such as `If-Match` to guard
against stale content as well.

The default lock manager is in memory. Restarting the process loses locks,
but retains content and persistent properties. Do not treat an old token as
valid after restart or expiration.

For custom integrations, use `AddStore(factory, name, configure, locks,
coordinator)` on the builder:

| Contract | Responsibility |
| --- | --- |
| [`IWebdavStore`](src/Soukoku.Webdav/IWebdavStore.cs) | Writable resources, metadata, read streams, and atomic dead-property batches |
| [`IWebdavAuthorizer`](src/Soukoku.Webdav/IWebdavAuthorizer.cs) | Per-resource permission checks in addition to endpoint policies |
| [`IWebdavLockManager`](src/Soukoku.Webdav/IWebdavLockManager.cs) | Lock conflicts, tokens, refresh, expiration, and active-lock snapshots |
| [`IWebdavCoordinator`](src/Soukoku.Webdav/IWebdavCoordinator.cs) | Exclusive coordination of resource checks, mutations, and lock operations |

Store paths are decoded, normalized, mount-relative paths beginning with `/`;
the root is `/`. Providers must supply accurate metadata, strong file ETags,
their path comparison rules, and read streams that remain usable after the
coordination lease is released. See the contracts' XML documentation for the
full requirements.

Store, lock-manager, and coordinator factories create singleton instances per
store name from the root service provider. Do not depend on scoped services.
The mount owns returned instances and disposes those implementing `IDisposable`;
do not share owned disposable instances between mounts.

Replacing the lock manager alone does not enable scale-out. Storage, locking,
and coordination must protect the same shared boundary across all writers.
Do not independently register the same underlying storage as separate stores.

## Try the included demo

From the repository root:

```powershell
dotnet run --project samples\Webapp\Webapp.csproj --launch-profile http
```

Open `http://localhost:5258/` to explore the sample files. The Word, Excel,
and PowerPoint links ask a registered desktop application to open the file's
WebDAV URL for editing; your browser may ask for permission. PDF opens in the
browser or configured PDF handler. App availability, security settings, and
client interoperability vary; a download link is also provided for each file.
Downloads are separate copies and may not save changes back to WebDAV.

Alternatively, connect a WebDAV client to `http://localhost:5258/dav/`, or
download `http://localhost:5258/dav/Welcome.txt` in a browser.

The [sample application](samples/Webapp/Program.cs) seeds a welcome guide,
RTF and Word documents, a PDF, CSV and Excel spreadsheets, and a PowerPoint
presentation without overwriting existing files. Existing demos receive the
new document formats once on the next start.
Runtime content and metadata live under its ignored `App_Data` directory.
Edits and deletions survive restarts; locks do not. The original
[demo files](samples/Webapp/DemoFiles) remain unchanged.

[Webapp.http](samples/Webapp/Webapp.http) includes discovery and download
requests. The demo is deliberately anonymous and is not a production
authentication configuration.

## Deployment considerations and current limits

- The default provider supports one process with no unrelated external
  content writers. Use persistent, application-controlled storage with the
  necessary read/write permissions.
- Back up content and metadata together. Content changes and metadata updates
  are not one crash-atomic transaction; a reported storage failure can leave
  a partially completed operation that needs inspection.
- Keep both storage directories out of static-file middleware. Do not expose
  metadata through another endpoint. Symbolic links and reparse points are
  rejected.
- Configure IIS so its native WebDAV module and handler mappings do not
  intercept the mount. Configure trusted forwarded headers and `PathBase`
  before routing when hosting behind a proxy or path prefix.
- File metadata reads currently hash the full content for ETags, and each
  mount serializes metadata/mutation processing. Measure large-file and
  large-tree workloads before deployment.
- Partial or content-encoded PUT, collection downloads/HTML listings,
  cross-origin destinations, SharePoint-style coauthoring, and durable or
  distributed default locks are not implemented.
- Test your actual client versions and deployment environment. Neither the
  advertised DAV class 1/2 surface nor the automated integration tests
  constitute independent RFC conformance or Office/Adobe/Windows client
  certification.

## Further reading

- [Server design and implementation status](DESIGN.md)
- [Windows client design](CLIENT-DESIGN.md) - a separate planned client, not part of this server implementation
- [Integration tests](tests/Soukoku.Webdav.Tests/ServerTests.cs)
- [MIT license](LICENSE)
