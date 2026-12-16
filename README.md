# Soukoku.Webdav

A writable WebDAV server library for ASP.NET Core. Map an endpoint, provide a
store, and integrate with your application's authentication and authorization.

> **Experimental:** The default provider is single-instance. Independent WebDAV
> conformance and Office, Windows WebClient, and Adobe client interoperability
> have not been certified.

## Features

- WebDAV file and collection operations, XML properties, and write locking.
- Physical filesystem storage, streaming, byte ranges, and strong file ETags.
- Named stores and pluggable storage, resource authorization, locking, and
  coordination.

## Installation

Requires .NET 10 or .NET 11 and the ASP.NET Core shared framework
(`Microsoft.AspNetCore.App`). An ASP.NET Core web application already
references that framework.

```shell
dotnet add package Soukoku.Webdav
```

For a prerelease package, add `--prerelease`.

## Quick start

This minimal host **allows anonymous reads and writes**. Run it locally with
disposable data only; configure authentication and authorization before
exposing a mount to other users.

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

The two directories must be absolute, separate, and outside static-file
hosting. The provider creates them if needed. A WebDAV client can connect to
`/dav/`; a browser will not display an HTML directory listing there.

The library does not configure authentication, and its default resource
authorizer permits access. See the [usage guide](https://github.com/soukoku/Soukoku.Webdav/blob/main/USAGE.md)
for endpoint policies, per-resource authorization, configuration, and a
runnable sample.

## Important limitations

- The default filesystem provider supports one process without unrelated
  external writers. Locks are in memory and disappear on restart.
- Content and metadata updates are not one crash-atomic transaction. Keep
  metadata private and back it up together with content.
- A distributed deployment requires coordinated shared storage, locking, and
  synchronization; replacing only the lock manager is insufficient.

See the [usage guide](https://github.com/soukoku/Soukoku.Webdav/blob/main/USAGE.md)
for limits, deployment guidance, custom providers, and client considerations.

## Links

- [Sample application](https://github.com/soukoku/Soukoku.Webdav/tree/main/samples/Webapp)
- [Server design and implementation status](https://github.com/soukoku/Soukoku.Webdav/blob/main/DESIGN.md)
- [MIT license](https://github.com/soukoku/Soukoku.Webdav/blob/main/LICENSE)
