# Soukoku.Webdav server-side design

Status: proposed implementation plan, incorporating the requirements confirmed
on 2026-12-14. No protocol implementation is introduced by this document.

This document covers the ASP.NET Core WebDAV server library. The separate
[Windows client-side design](CLIENT-DESIGN.md) covers a WebDAV-backed mounted
cloud drive intended as an alternative to the deprecated Windows WebClient
service. The server remains independently usable by other WebDAV clients.

## 1. Decision

Use ASP.NET Core endpoint routing, exposed through `MapWebdav`, for the HTTP
integration. Define a separate writable WebDAV storage contract rather than
extending `Microsoft.Extensions.FileProviders.IFileProvider` as the primary
storage API.

These are different layers, not mutually exclusive alternatives:

| Option | Suitable role | Limitation |
| --- | --- | --- |
| `IFileProvider` / `IFileInfo` | Optional integration with existing read-only file sources | Describes lookup, enumeration, change notification, and synchronous read streams; has no writes, namespace operations, custom properties, or lock coordination |
| A writable interface derived from `IFileProvider` | Technically possible storage API | Couples the public contract to read-oriented, synchronous concepts without eliminating the need to design the WebDAV operations |
| Minimal APIs / endpoint routing | Recommended HTTP integration | Does not itself implement WebDAV, storage, XML, or locking |
| Dedicated middleware | Possible alternative HTTP adapter | Requires more custom work to compose routing metadata and endpoint authorization; not needed initially |
| Static-file middleware / static-asset endpoints | Not the WebDAV engine | Static-file serving does not provide the authoring methods or shared protocol state |

Use low-level asynchronous `RequestDelegate` handlers behind endpoint routing,
not JSON-bound CRUD handlers. Share a protocol engine across the handlers.
This keeps exact control over XML, headers, status codes, streaming, and unusual
HTTP methods while retaining ASP.NET Core dependency injection and authorization.
No MVC dependency is required.

An optional read-only `IFileProvider` adapter can be added when needed. It must
advertise only its actual capabilities; it is not the first-release writable
reference provider and must not pretend to support class 2 locking.

## 2. Confirmed scope

### Required outcomes

- An embeddable ASP.NET Core WebDAV library.
- Standard WebDAV clients and explicitly tested non-standard client behavior.
- Office desktop document open/edit/save.
- Windows WebClient service (WebDAV Mini-Redirector), including mapped-drive
  and File Explorer access.
- The planned [Soukoku Windows drive client](CLIENT-DESIGN.md), independently
  tested alongside the legacy Mini-Redirector.
- Acrobat/Reader WebDAV-based shared-review comment synchronization where the
  selected versions support it.
- Full WebDAV write locking, including exclusive and shared locks.
- One server instance initially; extension points for durable and distributed
  locking later.

Office support does not mean SharePoint-style coauthoring, FSSHTTP, or WOPI.
Adobe support does not mean Adobe cloud collaboration, arbitrary PDF editing
features, or enabling Reader features that the product does not support.
Exact client versions, operating systems, and authentication combinations must
be established by interoperability testing before compatibility is claimed.

### Approved additional requirements

- Host-integrated authentication, per-resource authorization, and HTTPS guidance.
- Pluggable writable storage and a physical-filesystem reference provider.
- Persistent custom XML properties and atomic property updates.
- Streaming upload/download, HTTP ranges, cancellation, and configurable limits.
- Reverse-proxy and `PathBase` support, including IIS WebDAV conflict guidance.
- Automated conformance, concurrency/recovery testing, and a versioned real-client
  compatibility matrix.
- Structured diagnostics and operational guidance for locks and failed requests.

### Boundaries

Durable locks, multi-node coordination, version history, synchronization
extensions, and additional collaboration protocols are not first-release goals.
No generalized crash-atomic transaction across file content, properties, and
locks is promised. Additional hardening feature scope beyond safe implementation
basics remains unconfirmed.

Lock validation must nevertheless be coordinated with mutation, and HTTP/WebDAV
preconditions must be honored. These are necessary for the requested protocol
and locking behavior, not an added general-purpose transaction feature.

### Relationship to the Windows client

The new client uses ordinary WebDAV over HTTPS and does not depend on the
Windows WebClient service. Its strict online editing model requires server-side
lock enforcement and usable validators; the client's local filesystem adapter
does not replace those server responsibilities.

The client's Windows/.NET/runtime dependencies belong to separate client
projects, not this ASP.NET Core library. Do not add a required proprietary
endpoint, push service, or client-specific lock bypass to the server.
Optional synchronization extensions may be negotiated later; RFC 6578 support
is not added to the server's first-release requirements by the client design.

Retain Mini-Redirector compatibility for migration while it remains available.
Deprecation does not establish a removal date or mean that WebDAV itself is
deprecated.

## 3. Repository starting point

- [RegisterExtensions.cs](src/Soukoku.Webdav/RegisterExtensions.cs) contains only
  registration/middleware placeholders.
- [Soukoku.Webdav.csproj](src/Soukoku.Webdav/Soukoku.Webdav.csproj) already
  references `Microsoft.AspNetCore.App` and targets .NET 10 and .NET 11.
- The [sample](samples/Webapp/Program.cs) calls `MapWebdav`, while the library
  currently declares only `UseWebdav`. Implementation must reconcile this.
- No WebDAV protocol implementation or test project was found.

Retain the existing target frameworks during implementation unless separately
changed. This design does not require a framework upgrade.

## 4. Public integration

Proposed API shape, not existing working API:

```csharp
builder.Services
    .AddWebdav()
    .AddPhysicalFileSystem(options =>
    {
        options.RootPath = documentRoot;
        options.MetadataPath = metadataRoot;
    });

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapWebdav("/dav")
    .RequireAuthorization("Documents");
```

- `AddWebdav` extends `IServiceCollection`; an `IHostApplicationBuilder`
  convenience overload can preserve the sample's registration style.
- `MapWebdav` extends `IEndpointRouteBuilder`, not just `WebApplication`.
- Return a builder supporting endpoint conventions, including authorization.
- Map the mount root and all descendant resource URLs. Include explicit
  `OPTIONS` and `HEAD` handling; do not rely on implicit GET behavior.
- Register standard and WebDAV methods with `MapMethods`. Handle unsupported
  methods consistently with correct `405`/`501` distinctions and `Allow`.
- Keep XML processing and request validation in the protocol engine rather
  than implicit body binding or automatic JSON error responses.
- Scope the catch-all to the mount, so controllers and unrelated minimal APIs
  continue to work. A separate `/dav` mount is the initial recommendation.
- Support named mounts without sharing locks or resources accidentally.
- Do not let static-file middleware expose the same storage through an
  unauthenticated alternate URL.

Application-wide discovery requests, such as Office probes outside `/dav`,
need an explicit host integration option if client testing demonstrates they
are necessary. Do not silently take over the application's root `OPTIONS`.

## 5. Internal responsibilities

Keep the initial implementation in the main library, organized by
responsibility. Do not create a separate package for every interface.

| Component | Responsibility |
| --- | --- |
| Endpoint adapter | Resolve mount, invoke protocol engine, attach endpoint metadata |
| Protocol engine | Parse methods/headers/XML; evaluate conditions; produce DAV responses |
| Writable store | Resource lookup, enumeration, asynchronous content access, collection creation, delete/copy/move |
| Property store | Live-property integration and persistent dead-property XML |
| Lock manager | Lock compatibility, acquisition, refresh, expiry, release, and discovery |
| Operation coordinator | Serialize conflicting namespace/lock/mutation operations |
| Resource authorizer | Apply host policies to affected resources and operations |
| Compatibility handlers | Small, evidence-based deviations/extensions for tested clients |

Use asynchronous, cancellation-aware contracts. Avoid exposing physical paths
as resource identities. Keys must include mount identity and canonical resource
identity, with parent/descendant relationships and provider-specific case rules.
Do not use the literal request URL or decoded route value as a lock key without
canonicalization.

The physical provider implements ordinary filesystem content operations.
Keep internal metadata outside the served tree. A transactional embedded
metadata store, such as SQLite, is the recommended implementation for persistent
dead properties; choose its dependency during provider implementation, not in
this documentation change. Do not put custom property data into public
downloadable sidecar files.

Store contracts must describe their capabilities and failures explicitly.
Do not implement unsupported writes as no-ops or silently weaken locking.
WebDAV locks coordinate participating requests; they are not operating-system
file locks and cannot stop unrelated applications editing the filesystem.
Document the single-writer assumption for the initial physical provider.

## 6. Protocol baseline

Target RFC 4918 class 1 and class 2 behavior on the writable reference mount.
Advertise conformance only once it is implemented and tested. Class 3
conformance is a separate checklist, not an automatic consequence of locking.

Implement:

- `OPTIONS`, `GET`, `HEAD`, `PUT`, `DELETE`, `MKCOL`, `COPY`, `MOVE`,
  `PROPFIND`, `PROPPATCH`, `LOCK`, and `UNLOCK`.
- Namespace-aware XML, DAV error bodies, and `207 Multi-Status` with correct
  per-resource and per-property status reporting.
- Live properties, persistent dead properties, `prop`, `propname`, `allprop`,
  and `include`; do not assume `allprop` requests every possible live property.
- Atomic `PROPPATCH`: apply all requested changes in order or roll them back,
  returning appropriate property statuses and failed dependencies.
- Method-specific `Depth`, `Destination`, `Overwrite`, and `Timeout` semantics.
  Recursive operation failures must follow the RFC rather than a blanket
  all-or-nothing transaction policy.
- HTTP validators and preconditions plus the WebDAV `If` grammar. Include
  tagged/untagged lists, alternative lists, `Not`, lock tokens, and entity tags.
- Correct distinctions between authorization failure, lock conflict, failed
  precondition, missing parent, storage failure, and unsupported behavior.
- Collection URLs, escaping, non-ASCII names, and stable external resource URLs.
- Range and conditional GET/HEAD support, without buffering entire files.

Do not require a lock for every write: a permitted write to an unlocked
resource is valid. When a lock does apply, every relevant mutation path must
enforce it, including compatibility handlers.

Use safe XML parser defaults and normal storage-root containment as
implementation basics. Protocol bodies must never be treated as trusted input.

## 7. Full locking contract

The supported lock type is the WebDAV write lock, not a read lock.

| Area | Required behavior |
| --- | --- |
| Scope | Exclusive and shared locks, with the RFC compatibility rules |
| Depth | Depth `0` and `infinity`; inherited collection coverage includes later descendants |
| Acquisition | Atomic conflict check and creation; recursive acquisition cannot partially succeed |
| Unmapped URL | Create and lock an ordinary empty resource under RFC 4918, not an RFC 2518 lock-null placeholder |
| Tokens | Unique opaque URI tokens; never recycle tokens across process restarts |
| Refresh | Empty-body `LOCK` refreshes an existing submitted lock; it must not create one |
| Timeout | Negotiate requested timeout alternatives; report the actual grant; expire correctly without relying on a cleanup timer |
| Unlock | Validate the `Lock-Token`, lock root, and caller privileges; remove the corresponding lock scope |
| Discovery | Accurate `DAV:supportedlock` and `DAV:lockdiscovery`, including depth, scope, timeout, token, and lock root |
| Ownership | Bind lock ownership to host identity; client-supplied `owner` XML is descriptive, not authentication |
| Enforcement | Check affected resources, parents, descendants, and destination as required by each method |

Preserve `owner` XML without interpreting it as an authorization claim.
A token is not permission to bypass resource authorization. A shared lock
permits an authorized holder to write with a qualifying token; it does not
merge concurrent document edits.

Important namespace cases:

- `COPY` does not require a source write token merely to read the source;
  destination locks still apply. Locks are not copied.
- `MOVE` must enforce source/destination and collection-membership constraints.
  Source locks must not simply move with the resource; destination inherited
  lock coverage follows RFC 4918 section 7.6.
- Delete/overwrite must reconcile affected locks and properties; no stale lock
  records should survive deletion of their lock roots.
- Unlock/expiry of an empty resource created by `LOCK` does not automatically
  delete that resource.

### Single-instance implementation

Use a process-wide in-memory lock manager and operation coordinator, not
request-scoped dictionaries. A simple mount-level asynchronous mutation gate
is acceptable initially: correctness is preferable to a complicated per-path
locking algorithm.

Stage large uploads before taking the mutation gate where possible. Under the
gate, recheck authorization-sensitive state, validators, and applicable locks,
then perform the protected mutation. Lock acquisition, refresh, expiry decisions,
and release use the same coordination boundary. Reads need not take a global
mutation gate, but must have defined consistency with concurrent replacement.

This prevents a LOCK request slipping between a write's lock check and commit.
Use injectable `TimeProvider` for expiry tests. A background scavenger may
reclaim memory but is not the authority for deciding whether a lock is active.

Locks are volatile in this first release: restart loses active locks, and
clients may need to reacquire and retry. Document this prominently. Persistent
content/properties do not imply persistent locks. Multiple worker processes,
overlapping deployments, or nodes sharing storage are unsupported with this
provider; sticky sessions do not make that safe.

### Future durable/distributed providers

Expose lock-manager and coordinator replacement points together. Replacing only
the dictionary with `IDistributedCache` is not sufficient.

A future provider must supply atomic hierarchical conflict detection,
coordination with writes, consistent expiry, and restart/recovery behavior.
Lease-based coordination must prevent stale writers from committing after
ownership loss, for example through storage-enforced fencing. Define a provider
conformance suite now; do not ship a distributed backend in the first release.

## 8. Client interoperability

Keep standards behavior as the default. Add compatibility behavior only from
documented specifications or reproducible client traces, with regression tests.
Prefer explicit profiles/capabilities over broad user-agent sniffing.

### Office desktop

Test Word and Excel open/edit/save, close/reopen, read-only fallback, save-as,
temporary resource creation, rename/replace saves, timeout refresh, and two
editors contending for the same document. Test authentication challenges and
server discovery separately from document transfer.

Support `MS-Author-Via: DAV` where appropriate for tested Office discovery.
Evaluate additional Microsoft properties and headers against actual traffic.
Never advertise SharePoint/FSSHTTP capabilities that the server does not have.
In particular, `X-MSDAVEXT: 1` advertises additional multipart protocol behavior;
it must not be added as a cosmetic compatibility header.

Some desktop clients cannot use browser-based OAuth login or existing browser
cookies. Reuse host authentication handlers, but certify concrete client/auth
combinations rather than promising every ASP.NET Core scheme works in Office.
Authentication failures should produce the appropriate challenge, not an HTML
login page masquerading as a successful DAV response.

### Windows WebClient service (WebDAV Mini-Redirector)

Treat the Windows WebClient service as a distinct interoperability target, not
as implicitly covered by Office testing. Test mapped-drive connection and
reconnection, File Explorer enumeration, file upload/download, collection
creation, rename/move/delete, and application open/edit/save through the mount.
Include lock contention with a direct WebDAV client and recovery after service
or server restart.

Record the Windows build, WebClient service availability/configuration,
authentication scheme, and relevant client-side transfer/cache limits in the
compatibility matrix. Verify HTTPS, non-root mount paths, and authentication
challenges. Document client prerequisites and limitations rather than silently
weakening server authentication or locking to accommodate them.

### Acrobat and Reader

Test the actual shared-review workflow: Acrobat initializes a server-based
review, an eligible Reader/Acrobat client publishes comments, and a second
client retrieves them. Include multiple reviewers and reopen/retry behavior.
Treat the review's auxiliary files as ordinary DAV resources, not just PDFs.

Adobe's published WebDAV review guidance establishes the historical workflow,
not support in every current release. Record exact product version, platform,
review settings, and relevant product/trust permissions. If a target release
no longer exposes this workflow, report that limitation rather than inventing
a server workaround.

### Soukoku Windows drive client

Test the mounted client against the server using its ordinary WebDAV surface.
Include contention with direct Office/WebDAV requests and the legacy
Mini-Redirector, remote lock expiry, and server restart during an open writable
handle. Because server locks are initially volatile, the client must invalidate
lost editing sessions rather than assume that a pre-restart token remains valid.
See the [client-side design](CLIENT-DESIGN.md) for filesystem guarantees and
the feasibility gates required before claiming Windows application compatibility.

## 9. Hosting, limits, and diagnostics

- Endpoint authorization provides the outer boundary; resource authorization
  also checks source, destination, membership changes, and recursive resources.
  Do not leak inaccessible resources through enumeration or lock discovery.
- The host owns authentication configuration and trusted proxy configuration.
  Serve authoring over HTTPS; document usable desktop-client challenge schemes.
- Preserve `PathBase` and externally visible scheme/host when processing
  destinations and emitting hrefs. Use configured trusted forwarded headers,
  not arbitrary client-supplied host/proxy headers.
- Document that IIS's native WebDAV module/handler can intercept DAV requests;
  disable/remove conflicting mappings for the application and verify custom
  verbs reach ASP.NET Core. Also check proxy/WAF verb and body-size restrictions.
- Stream request/response bodies and propagate cancellation. Configure upload,
  XML/property, traversal, and request-duration limits, with explicit protocol
  failures rather than silently truncated results.
- Log method, mount, correlation ID, resource identity where appropriate,
  outcome, duration, and lock lifecycle events. Do not log credentials, complete
  lock tokens, document contents, or arbitrary owner XML.
- Document restart behavior, stale-lock diagnosis, metadata backup, and the
  unsupported external-writer/multi-process configurations.

## 10. Implementation sequence and release gates

1. **Contracts and hosting:** finalize mount/store/lock/coordinator contracts,
   replace scaffold registration, reconcile the sample, and establish tests.
   Gate: mounted and unrelated routes coexist; authorization conventions apply.
2. **Resources and properties:** physical provider, persistent metadata,
   basic methods, validators, XML responses, ranges, and atomic `PROPPATCH`.
   Gate: focused integration tests verify persistence and protocol responses.
3. **Locking:** implement parser/evaluator, full lock lifecycle, and enforcement
   on every mutation using the shared coordinator.
   Gate: deterministic concurrency tests and the lock checklist below pass.
4. **Real clients:** capture Office, Windows WebClient Mini-Redirector, the new
   Soukoku Windows drive client, and Adobe workflows, implement only demonstrated
   compatibility gaps, and document supported versions/auth modes.
   Gate: end-to-end workflows succeed, not merely individual HTTP requests.
5. **Release hardening:** proxy/IIS scenarios, cancellation/failure recovery,
   diagnostics, deployment documentation, and public API review.
   Gate: published limitations match tested behavior; no unimplemented
   capability is advertised.

Use unit tests for grammar, preconditions, lock compatibility, and time.
Use ASP.NET Core integration tests for wire responses and provider behavior.
Use a WebDAV conformance runner such as `litmus` for an independent signal,
not as a substitute for shared-lock and real-client coverage.

Minimum locking acceptance scenarios:

- Two simultaneous exclusive LOCK requests produce exactly one granted lock.
- Shared locks coexist; exclusive acquisition conflicts with shared coverage.
- Depth-infinity acquisition and descendant writes cannot bypass each other.
- Tokenless or invalid-token writes fail, including requests by the same user.
- Tagged source/destination tokens and HTTP validators are evaluated correctly.
- Refresh/expiry races, unlock/write races, and LOCK/write races preserve the
  coordination invariant, using barriers rather than timing-based sleeps.
- COPY/MOVE/DELETE/overwrite cover parents, descendants, and inherited locks.
- Locking an unmapped URL creates a discoverable empty resource.
- Atomic property rollback survives an injected mid-update failure.
- Restart preserves content/properties and exhibits the documented loss of
  volatile locks; old tokens do not become valid for newly issued locks.

Maintain a compatibility matrix containing client build, OS, authentication,
hosting topology, tested workflow, result, and known limitations. Office,
Windows WebClient Mini-Redirector, Soukoku Windows drive client, and Adobe release
support remains unverified until this matrix has real results.

## 11. Sources

- [RFC 4918](https://www.rfc-editor.org/rfc/rfc4918.html):
  properties and collections; sections 6-7 and 9.10-9.11 for locks;
  section 10.4 for `If`; section 18 for conformance classes.
- [ASP.NET Core File Providers](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/file-providers?view=aspnetcore-10.0):
  the read-oriented `IFileProvider` contract.
- [ASP.NET Core route handlers](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/route-handlers?view=aspnetcore-10.0):
  `MapMethods`, catch-all routes, and endpoint composition.
- [StaticFileMiddleware implementation](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/StaticFiles/src/StaticFileMiddleware.cs):
  GET/HEAD validation and static-file responsibilities.
- [Microsoft WebDAV extension header](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-wdv/901f02ff-ad84-4512-a1f6-58ae5e5d11db):
  the obligations attached to `X-MSDAVEXT`.
- [Microsoft OPTIONS example](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-wdv/47573dae-9027-467f-97a4-a19f86703ad2):
  discovery headers; an example is not a requirement to advertise every extension.
- [FSSHTTP overview](https://learn.microsoft.com/en-us/openspecs/sharepoint_protocols/ms-fsshttp/6d078cbe-2651-43a0-b460-685ac3f14c45):
  why SharePoint-style coauthoring is outside ordinary WebDAV scope.
- [Adobe WebDAV shared-review guidance](https://blog.adobe.com/en/publish/2014/05/08/hosting-a-shared-review-an-alternative-to-acrobat-com):
  historical vendor documentation; not a current-version compatibility claim.
- [IIS modules with ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/modules?view=aspnetcore-10.0):
  hosting/module considerations.
- [Deprecated Windows features](https://learn.microsoft.com/en-us/windows/whats-new/deprecated-features):
  WebClient service deprecation, announced November 2023; not deprecation of the
  WebDAV protocol.
