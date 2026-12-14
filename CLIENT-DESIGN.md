# Soukoku.Webdav Windows client-side design

Status: proposed design, incorporating the decisions confirmed on 2026-12-14.
No client, driver integration, or deployment package is implemented here.
The [server-side design](DESIGN.md) remains a separate deliverable.

## 1. Goal and confirmed decisions

Provide a Windows cloud drive backed by WebDAV over HTTPS, without depending
on the deprecated Windows WebClient service or Mini-Redirector. Applications
access remote files through a mounted filesystem and ordinary Windows file APIs.
This is a product alternative, not a binary-compatible reimplementation of the
Windows redirector or a promise to preserve every legacy UNC path.

Confirmed requirements:

- Windows 11 first, a .NET client core, and a thin Windows filesystem adapter.
- Generic standards-compliant WebDAV servers, with optional negotiated Soukoku
  server enhancements.
- Strict online filesystem editing with remote WebDAV locks required.
- A per-user background agent and minimal tray/status/settings UI.
- Protected credentials and server-appropriate authentication, including an
  extensible OAuth integration.
- Remote-change polling as the baseline, with optional WebDAV
  `sync-collection` acceleration where supported.

The initial preference for CfAPI placeholders and offline pinned files was
superseded by the subsequent requirement for strict online filesystem semantics.
The selected design is a mounted drive, not an offline-capable sync folder.
It does not include offline editing, pinning, or automatic conflict merging.
The full persistent sync journal/recovery subsystem and installer/uninstaller
design were explicitly deferred. Basic error reporting, bounded operations,
and preservation of unconfirmed user data are still correctness obligations.

## 2. Windows integration decision

| Approach | Benefits | Fit for this design |
| --- | --- | --- |
| Cloud Files API (CfAPI) | Explorer sync roots, on-demand placeholders, pinning, and hydration UI without a new custom driver | Not suitable for the confirmed strict editing guarantee |
| WinFsp user-mode filesystem | Can service open/create/read/write/flush/rename operations and reject operations with filesystem errors | Recommended feasibility target, subject to the gates below |
| Dokany or another filesystem framework | Similar mounted-filesystem approach | Alternative if WinFsp cannot satisfy the gates; not a second concurrent implementation |
| A new kernel redirector/minifilter | Maximum control over Windows integration | Not planned; much greater driver, signing, security, and maintenance scope |

CfAPI's file-open completion notification happens after a successful open,
does not block the application, and expects no response. Hydration callbacks
do not provide general interception of writes to already hydrated files.
CfAPI therefore cannot by itself enforce acquiring a remote lock before every
writable open or prevent writes through an already-open handle after lock loss.
Read-only attributes, filesystem watchers, and acquiring locks on first download
are not substitutes for that guarantee.

Use WinFsp's existing supported .NET bindings where practical rather than
inventing a second native interop layer. Validate modern .NET compatibility
before committing to a binding version. WinFsp supplies a signed driver but
still introduces an installed native dependency; this is not a driverless app.
Review its GPLv3/FLOSS exception or commercial licensing against the intended
client distribution before adoption. Do not assume a server-library license
automatically covers this dependency.

Expose a per-user drive letter first. Directory mount points and a custom UNC
network provider are separate potential enhancements, not implied first-release
features. Use Explorer's ordinary drive presentation and tray status; do not
promise CfAPI-specific hydration icons or context menus.

## 3. Exact filesystem guarantee and feasibility gates

The guarantee is about operations acknowledged by the filesystem, not bytes an
application has merely changed in its own memory:

1. A writable open succeeds only after the required remote lock is granted.
2. No remote mutation is issued without the applicable lock tokens and
   preconditions, and no new mutation is accepted after lock ownership becomes
   invalid or uncertain.
3. A successful write-through mutation means the server acknowledged that
   mutation, not that it was queued for future upload.
4. Network/authentication/lock failures produce filesystem failures and visible
   mount status, never a successful offline queue.

These are release gates, not guarantees already demonstrated by choosing
WinFsp. Prove that the selected adapter and Windows cache configuration preserve
them for buffered writes, truncation, append, paging I/O, and flush.
Prevent kernel/local write-back from acknowledging uncommitted writes in strict
mode. Do not assume that setting an application write-through flag disables
every cache path.

Writable memory mapping, deferred delete-on-close, and rename with open handles
require explicit feasibility tests. Unsupported patterns must fail at an
operation that can return an error, or writable support for that workflow cannot
ship. In particular, WinFsp `Cleanup`/`Close` cannot report a failed remote
commit: uploading only on close is not an acceptable strict implementation.
Do not silently substitute eventual synchronization if a gate fails.

If strict behavior cannot be delivered through WinFsp for the intended
applications, stop at a read-only prototype and revisit the requirement or
filesystem layer. Do not claim a transparent WebClient replacement.

## 4. Client architecture

Keep client code independent of the ASP.NET Core server assembly:

| Component | Responsibility |
| --- | --- |
| Windows host | Per-user lifetime, tray/settings UI, mount/unmount, interactive sign-in |
| Filesystem adapter | WinFsp callbacks, handle/share semantics, NTSTATUS translation, cancellation |
| WebDAV transport | Asynchronous HTTP, XML, discovery, methods, preconditions, and DAV errors |
| Lock/session manager | Resource lock ownership, reference counts, renewal, and invalidation |
| Resource/cache manager | Remote identities, validators, bounded read cache, and write staging |
| Change tracker | Polling, optional synchronization tokens, cache invalidation, notifications |
| Credential provider | Protected account secrets, challenge handling, token acquisition/refresh |

Use a portable .NET transport/core where possible and a Windows-specific host
and adapter. Reuse shared protocol primitives only where useful; do not couple
client code to server request handlers or prematurely split every component
into a separate package.

Each account/mount owns its HTTP session, identity namespace, lock sessions,
and cache isolation. Mount identity includes the configured remote root and
authenticated account, not just the hostname. Tokens, credentials, and staging
paths must not cross account boundaries.

The per-user host runs without elevation during normal operation. Installing
the filesystem dependency may require elevation; detecting and reporting that
prerequisite is needed even though installer design is deferred.
Do not load network logic or interactive sign-in UI into Explorer.

## 5. WebDAV capability contract

On connection, use `OPTIONS` and targeted `PROPFIND` to discover the root,
resource types, lock support, and validators. Verify behavior rather than
trusting a `DAV` header alone.

Require usable exclusive write locks for writable mode. The server may also
support shared locks, but ordinary document editing uses exclusive remote
ownership. Local Windows share modes do not map one-to-one to WebDAV shared
locks. A server lacking the required capabilities must be reported as
unsupported for writable mode; offer read-only mounting explicitly.

Require strong validators for the strict writable profile. If a server does
not expose an ETag suitable for conditional mutation, do not pretend that size
and modification time provide equivalent lost-update protection.
This limits writable compatibility to a documented subset of WebDAV servers,
not every server that implements class 1.

| Filesystem operation | WebDAV mapping |
| --- | --- |
| List/stat | `PROPFIND`, normally depth `1` / `0` |
| Read | Conditional `GET`, using byte ranges when supported |
| Writable open | `LOCK`, followed by validation/read under the granted ownership |
| Create file | RFC 4918 `LOCK` on an unmapped URL, with namespace conditions |
| Write/truncate | Reconstruct the intended resource, then conditional `PUT` with the lock token |
| Create directory | `MKCOL` under the required collection/namespace lock coverage |
| Rename/move | `MOVE` with source/destination conditions and applicable lock tokens |
| Delete | `DELETE` under the appropriate resource and namespace lock coverage |
| Mutable DAV properties | `PROPPATCH` only for properties the server supports |
| Release editing session | `UNLOCK` once all protected operations and relevant handles are finished |

Do not assume generic WebDAV provides ranged upload, append, resumable upload,
remote byte-range locks, or atomic multi-request transactions. Full-resource PUT
is the baseline. Optional extensions must be separately negotiated and tested.

## 6. Handles, remote locks, and namespaces

Maintain a mount-level resource table with separate per-open handle state.
The filesystem framework and adapter must preserve Windows share/delete/access
rules locally; remote WebDAV locking provides cross-client protection.
Do not use one remote token for unrelated resources or silently treat an
Office lock file as a WebDAV lock.

For an existing file:

1. Resolve its canonical URI and authorize the requested access.
2. Acquire an exclusive remote write lock before granting a writable handle.
3. Read/revalidate content and the baseline ETag after acquisition; discovery
   results obtained before acquisition are not a safe edit baseline.
4. Associate compatible local handles with the same owned resource session,
   serialize their mutations, and renew its server-granted timeout.
5. Release only after the framework's actual handle/I/O lifetime permits it,
   not merely on the first close notification.

Reserve new files with `LOCK` on the unmapped URL. That creates a real empty
remote resource, so aborted creation can leave a visible resource; cleanup
must obey current ownership/validators rather than deleting by name blindly.

Membership-changing operations need an operation-specific lock plan covering
affected parents, source, destination, and descendants as required.
Use deterministic acquisition order, bounded acquisition attempts, and release
partial lock sets on failure. Do not lock an entire remote tree indefinitely
just to implement a drive.

WebDAV MOVE does not transfer a source write lock to its new URL. Design
destination coverage and handle invalidation explicitly; reacquiring afterward
is not an atomic transfer. If a generic server cannot support the lock coverage
needed for a particular rename/replace/open-handle pattern, reject that pattern
and record the application limitation. This is a key Office-save feasibility
test, not a detail to postpone until after implementation.

Represent lock sessions as active, renewing, uncertain/lost, or releasing.
Schedule refresh with a margin before the actual granted expiry, using monotonic
elapsed time and bounded network timeouts. Do not assume a requested infinite
timeout was granted.

On expiry, failed renewal, credential loss, suspend/resume uncertainty, or server
restart, invalidate affected writable sessions and fail new mutations.
Do not silently reacquire a lock and replay old writes: ownership may have
passed to another client. Resume requires fresh validation and an explicit
new editing session. Server token/precondition validation is authoritative for
requests already in flight; the client cannot guarantee a server-side rollback
merely by cancelling an HTTP request.

## 7. Data path, caching, and failures

Use a bounded read cache keyed by resource identity and strong validator.
Range requests for one local file view must refer to the same remote version;
never assemble bytes from different ETags. If the server ignores ranges,
use a bounded full-file download or fail a documented size limit explicitly.

Read-only opens do not acquire a write lock. Remote changes invalidate cached
metadata/content according to the supported consistency profile. In strict
online mode, cached bytes are a performance optimization, not an offline
availability promise.

For each mutation, serialize operations on the resource, apply the change to
private staging, and send the conditional remote mutation while ownership is
valid. Return success only after confirmation and advance the baseline ETag.
If the server omits a usable post-write validator, revalidate safely or fail
further writable operations; never invent an ETag.

This may require a full-resource transfer for every acknowledged random write.
It is intentionally expensive. Measure latency and transferred bytes for real
application workloads before calling the design usable. A future batched-write
mode would weaken the acknowledgement contract and requires separate approval;
it must not be introduced as an invisible performance optimization.

There is an unavoidable ambiguous-outcome case when a connection fails after
the server may have committed. Mark the resource/session uncertain, preserve
the attempted bytes as a protected diagnostic/recovery artifact, and reconcile
remote state before any further mutation. Do not blindly replay a PUT, MOVE,
or DELETE because an HTTP response was lost.

Retain unconfirmed staging data outside the mounted namespace with an explicit
visible error; do not delete the only copy of user changes on disconnect.
A full persistent journal, exactly-once replay, and automated crash recovery are
deferred. Consequently, do not claim crash-safe recovery of all in-flight
unacknowledged writes. Confirmed writes must already be on the server.

`Flush` verifies that all earlier acknowledged operations are remote-confirmed;
there is no hidden upload queue to drain on a later close. Handle partial-write
and cancellation results accurately. Delete-on-close and callbacks without
return status must satisfy section 3 before they are enabled.

## 8. Windows and remote namespace differences

Preserve URI escaping and remote case sensitivity without conflating different
resources on a Windows mount. Detect collisions and unsupported Windows names
explicitly; do not silently rename, normalize, or overwrite them.
Keep the configured remote root as the mount boundary.

Generic WebDAV does not supply NTFS semantics for security descriptors,
alternate data streams, reparse points, hard links, executable image sections,
or remote byte-range locks. Advertise only tested capabilities and return
explicit unsupported statuses where needed. Present a local per-user access
boundary without pretending that arbitrary NTFS ACL changes modify remote ACLs.

Temporary files, same-directory replacement saves, rename while open,
delete-on-close, and applications requesting writable mappings must be part of
the Windows compatibility gate. Office's direct-URL DAV behavior is different
from Office opening a file on this drive; neither test substitutes for the other.

## 9. Remote change discovery

Use bounded, cancellable `PROPFIND` polling of active directories as the generic
baseline. Compare resource identities and validators, not only collection
modification times; generic servers need not update a directory timestamp when
a child's content changes. Avoid unbounded depth-infinity scans.

Directory listings are not generally snapshots. Treat uncertain/missing entries
conservatively and revalidate before destructive actions. Send filesystem
notifications only for reconciled changes and do not replace active local
handle state underneath an application.

When a server advertises and implements RFC 6578, use `REPORT sync-collection`
and its synchronization tokens to reduce polling work. Discover it explicitly,
handle expired/invalid tokens with a fresh listing, and retain the polling
fallback. The Soukoku server is not required to implement it in its first release.
No proprietary push channel is required.

## 10. Authentication and user experience

Reuse .NET HTTP authentication mechanisms where appropriate and isolate
server-specific sign-in behavior behind credential providers. Support only
documented/tested authentication combinations. OAuth requires a server identity
provider and registration/flow configuration; it is not a WebDAV standard.
Prefer external-browser sign-in with an appropriate native-app flow when
supported; do not demand an interactive login from a blocked filesystem callback.

Store secrets in Windows-protected credential storage, scoped to the user and
account. Do not log authorization headers, full tokens, passwords, lock tokens,
or document content. Validate TLS normally; do not offer automatic certificate
validation bypass as a connectivity fix.

The minimal UI supports account/root configuration, mount/unmount, sign-in,
connection/lock status, and actionable operation errors. Differentiate lock
contention, access denied, server unavailable, and uncertain commit outcomes.
Authentication expiry pauses/fails relevant operations and prompts through the
agent rather than returning success.

Select exact NTSTATUS/Win32 mappings during adapter implementation; do not map
all DAV failures to access denied. Include operation/resource context in
redacted diagnostics and show retained unconfirmed data to the user.

## 11. Implementation sequence and acceptance gates

1. **Strict-semantics spike:** validate WinFsp binding/runtime/license suitability
   and native prerequisites. Prove error-capable writable-open, mutation, cache,
   flush, and handle-lifetime paths. Stop or revise the architecture if
   cache/paging/delete/rename semantics defeat section 3.
2. **Read-only mount:** implement account discovery, enumeration, conditional
   reads, bounded caching, and filesystem error translation.
3. **Locked online writes:** implement ownership sessions, create/write/truncate,
   full-file PUT, lease renewal, and status-returning commit paths.
4. **Namespaces and applications:** prove safe create/delete/rename/replace,
   local sharing, and remote contention. Certify individual Office/Explorer
   workflows only after their actual operation traces pass.
5. **Agent and interoperability:** add minimal UI, protected authentication,
   polling and optional RFC 6578, and a versioned compatibility matrix.

Before writable release, verify:

- The Windows WebClient service can remain stopped/disabled throughout tests.
- Conflicting writable opens from this client and direct DAV clients cannot
  both acquire exclusive ownership.
- Delayed/lost refresh responses, server restart, sleep/resume, and network loss
  never turn into acknowledged offline writes.
- A successful mutation has been observed as committed on the server when its
  filesystem operation returns; injected server failures reach the application.
- Random writes, truncation, large files, simultaneous handles, flush, and
  cancellation preserve contents and report accurate outcomes.
- Lost responses after server commit enter an uncertain state without duplicate
  destructive replay; unconfirmed staging remains available.
- Rename/replace and delete-on-close tests prove the selected guarantees or
  expose an explicit unsupported workflow before data is modified incorrectly.
- Windows cache/paging/memory-map tests demonstrate no supported path bypasses
  ownership or the remote-acknowledgement contract.
- File Explorer and selected Word/Excel workflows pass with realistic network
  latency and file sizes; record measurements, not assumed performance.
- At least the Soukoku server and an independent conforming WebDAV server pass
  the writable profile; capability-limited servers fail clearly or mount
  read-only with explicit user selection.

Record Windows build, filesystem framework/binding version, .NET runtime,
server/version, authentication, operation profile, latency, results, and
limitations. Deployment testing on real Windows machines is necessary even
though a production installer design is deferred.

## 12. Sources

- [Deprecated Windows features](https://learn.microsoft.com/en-us/windows/whats-new/deprecated-features):
  WebClient deprecation was announced in November 2023; no removal date is
  inferred here.
- [Build a cloud sync engine](https://learn.microsoft.com/en-us/windows/win32/cfapi/build-a-cloud-file-sync-engine):
  CfAPI's desktop sync-provider model, placeholders, and hydration.
- [CfAPI callback types](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/ne-cfapi-cf_callback_type):
  file-open/close notifications do not block applications or accept responses.
- [WinFsp API](https://winfsp.dev/doc/WinFsp-API-winfsp.h/):
  filesystem callbacks, handle lifetimes, and inability to report Cleanup failure.
- [WinFsp .NET filesystem base](https://github.com/winfsp/winfsp/blob/master/src/dotnet/FileSystemBase.cs):
  existing managed integration surface to evaluate before adding interop.
- [WinFsp distribution](https://winfsp.dev/rel/) and
  [licensing](https://winfsp.dev/):
  signed native dependency and licensing choices.
- [RFC 4918](https://www.rfc-editor.org/rfc/rfc4918.html):
  locking, conditions, namespace operations, and capability discovery.
- [RFC 6578](https://www.rfc-editor.org/rfc/rfc6578.html):
  optional WebDAV collection synchronization.
