using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Soukoku.Webdav.Tests;

public sealed class ServerTests
{
    private static readonly XNamespace Dav = "DAV:";

    [Fact]
    public async Task Mount_root_and_descendants_support_discovery_without_hijacking_other_routes()
    {
        await using var host = await TestHost.StartAsync();
        foreach (var path in new[] { "/dav", "/dav/", "/dav/missing" })
        {
            using var response = await host.SendAsync("OPTIONS", path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("LOCK", response.Content.Headers.Allow);
            Assert.Equal("1, 2", response.Headers.GetValues("DAV").Single());
            Assert.False(response.Headers.Contains("X-MSDAVEXT"));
        }
        Assert.Equal("healthy", await host.Client.GetStringAsync("/health"));
        using var unknown = await host.SendAsync("UNKNOWN", "/dav/a");
        Assert.Equal(HttpStatusCode.NotImplemented, unknown.StatusCode);
    }

    [Fact]
    public async Task Files_support_streaming_ranges_head_and_http_preconditions()
    {
        await using var host = await TestHost.StartAsync();
        const string path = "/dav/r%C3%A9sum%C3%A9%20%23.bin";
        using var created = await host.SendAsync("PUT", path, "abcd");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var etag = created.Headers.ETag!.ToString();
        using var read = await host.SendAsync("GET", path);
        Assert.Equal("abcd", await read.Content.ReadAsStringAsync());
        Assert.Equal(etag, read.Headers.ETag!.ToString());
        using var head = await host.SendAsync("HEAD", path);
        Assert.Equal(4, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        using var range = await host.SendAsync("GET", path, headers: [("Range", "bytes=1-2")]);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal("bc", await range.Content.ReadAsStringAsync());
        using var cached = await host.SendAsync("GET", path, headers: [("If-None-Match", etag)]);
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
        using var stale = await host.SendAsync("PUT", path, "bad", [("If-Match", "\"stale\"")]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var exists = await host.SendAsync("PUT", path, "bad", [("If-None-Match", "*")]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, exists.StatusCode);
        Assert.Equal("abcd", await host.Client.GetStringAsync(path));
        using var changed = await host.SendAsync("PUT", path, "changed", [("If-Match", etag)]);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.NotEqual(etag, changed.Headers.ETag!.ToString());
    }

    [Fact]
    public async Task Collections_validate_parent_body_and_depth()
    {
        await using var host = await TestHost.StartAsync();
        using var missing = await host.SendAsync("MKCOL", "/dav/missing/child");
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        using var body = await host.SendAsync("MKCOL", "/dav/folder", "unsupported");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, body.StatusCode);
        using var created = await host.SendAsync("MKCOL", "/dav/folder");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var put = await host.SendAsync("PUT", "/dav/folder", "not a directory");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        Assert.Contains("PROPFIND", put.Content.Headers.Allow);
        Assert.DoesNotContain("PUT", put.Content.Headers.Allow);
        using var invalid = await host.SendAsync("DELETE", "/dav/folder", headers: [("Depth", "0")]);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Properties_preserve_xml_and_survive_restart_with_atomic_protected_property_failure()
    {
        await using var host = await TestHost.StartAsync();
        using var put = await host.SendAsync("PUT", "/dav/a", "content");
        using var patch = await host.SendXmlAsync("PROPPATCH", "/dav/a", """
            <D:propertyupdate xmlns:D="DAV:" xmlns:T="urn:test">
              <D:set><D:prop><T:color xml:lang="en">red<T:shade/>tail</T:color></D:prop></D:set>
            </D:propertyupdate>
            """);
        Assert.Equal((HttpStatusCode)207, patch.StatusCode);
        await host.RestartAsync();
        using var find = await host.SendXmlAsync("PROPFIND", "/dav/a", """
            <D:propfind xmlns:D="DAV:" xmlns:T="urn:test"><D:prop><T:color/><T:missing/></D:prop></D:propfind>
            """);
        var xml = XDocument.Parse(await find.Content.ReadAsStringAsync());
        var color = Assert.Single(xml.Descendants(XName.Get("color", "urn:test")));
        Assert.Equal("en", color.Attribute(XNamespace.Xml + "lang")!.Value);
        Assert.Equal("redtail", color.Value);
        Assert.Single(color.Elements(XName.Get("shade", "urn:test")));
        Assert.Contains("404", string.Join(' ', xml.Descendants(Dav + "status").Select(e => e.Value)));
        using var rejected = await host.SendXmlAsync("PROPPATCH", "/dav/a", """
            <D:propertyupdate xmlns:D="DAV:" xmlns:T="urn:test">
              <D:set><D:prop><T:color>blue</T:color><D:getetag>fake</D:getetag></D:prop></D:set>
            </D:propertyupdate>
            """);
        var statuses = XDocument.Parse(await rejected.Content.ReadAsStringAsync())
            .Descendants(Dav + "status").Select(e => e.Value).ToArray();
        Assert.Contains(statuses, s => s.Contains("403"));
        Assert.Contains(statuses, s => s.Contains("424"));
        using var unchanged = await host.SendAsync("PROPFIND", "/dav/a");
        Assert.Contains("red", await unchanged.Content.ReadAsStringAsync());
        Assert.DoesNotContain("blue", await unchanged.Content.ReadAsStringAsync());
        Assert.False(File.Exists(Path.Combine(host.ContentRoot, "properties.xml")));
    }

    [Fact]
    public async Task Propfind_supports_propname_include_and_collection_depth()
    {
        await using var host = await TestHost.StartAsync();
        using var directory = await host.SendAsync("MKCOL", "/dav/folder");
        using var file = await host.SendAsync("PUT", "/dav/folder/a", "one");
        using var shallow = await host.SendAsync("PROPFIND", "/dav/", headers: [("Depth", "1")]);
        var shallowXml = XDocument.Parse(await shallow.Content.ReadAsStringAsync());
        Assert.Equal(2, shallowXml.Descendants(Dav + "response").Count());
        using var names = await host.SendXmlAsync("PROPFIND", "/dav/folder/a",
            """<D:propfind xmlns:D="DAV:"><D:propname/></D:propfind>""");
        var namesXml = XDocument.Parse(await names.Content.ReadAsStringAsync());
        Assert.Empty(namesXml.Descendants(Dav + "getcontentlength").Single().Value);
        using var include = await host.SendXmlAsync("PROPFIND", "/dav/folder/a", """
            <D:propfind xmlns:D="DAV:" xmlns:T="urn:test"><D:allprop/><D:include><T:missing/></D:include></D:propfind>
            """);
        Assert.Contains("404", await include.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Locking_unmapped_resource_creates_normal_file_and_enforces_refresh_and_unlock()
    {
        await using var host = await TestHost.StartAsync();
        var token = await host.LockAsync("/dav/new", owner: "<T:name xmlns:T=\"urn:test\">owner</T:name>");
        Assert.Equal("", await host.Client.GetStringAsync("/dav/new"));
        using var denied = await host.SendAsync("PUT", "/dav/new", "changed");
        Assert.Equal((HttpStatusCode)423, denied.StatusCode);
        using var changed = await host.SendAsync("PUT", "/dav/new", "changed", [("If", $"(<{token}>)")]);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        using var refresh = await host.SendAsync("LOCK", "/dav/new",
            headers: [("If", $"(<{token}>)"), ("Timeout", "Second-60")]);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        Assert.Contains("Second-60", await refresh.Content.ReadAsStringAsync());
        Assert.False(refresh.Headers.Contains("Lock-Token"));
        using var discovery = await host.SendAsync("PROPFIND", "/dav/new");
        var xml = XDocument.Parse(await discovery.Content.ReadAsStringAsync());
        Assert.Equal("owner", xml.Descendants(XName.Get("name", "urn:test")).Single().Value);
        using var unlock = await host.SendAsync("UNLOCK", "/dav/new", headers: [("Lock-Token", $"<{token}>")]);
        Assert.Equal(HttpStatusCode.NoContent, unlock.StatusCode);
        Assert.Equal("changed", await host.Client.GetStringAsync("/dav/new"));
    }

    [Fact]
    public async Task Shared_locks_coexist_but_tokens_do_not_bypass_principal_ownership()
    {
        await using var host = await TestHost.StartAsync();
        var alice = await host.LockAsync("/dav/a", shared: true);
        host.User = "bob";
        var bob = await host.LockAsync("/dav/a", shared: true);
        using var conflict = await host.LockResponseAsync("/dav/a");
        Assert.Equal((HttpStatusCode)423, conflict.StatusCode);
        using var stolen = await host.SendAsync("PUT", "/dav/a", "bad", [("If", $"(<{alice}>)")]);
        Assert.Equal((HttpStatusCode)423, stolen.StatusCode);
        using var changed = await host.SendAsync("PUT", "/dav/a", "bob", [("If", $"(<{bob}>)")]);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        using var unlockOther = await host.SendAsync("UNLOCK", "/dav/a", headers: [("Lock-Token", $"<{alice}>")]);
        Assert.Equal(HttpStatusCode.Forbidden, unlockOther.StatusCode);
        using var unlockOwn = await host.SendAsync("UNLOCK", "/dav/a", headers: [("Lock-Token", $"<{bob}>")]);
        Assert.Equal(HttpStatusCode.NoContent, unlockOwn.StatusCode);
        host.User = "alice";
        using var stillLocked = await host.SendAsync("PUT", "/dav/a", "bad");
        Assert.Equal((HttpStatusCode)423, stillLocked.StatusCode);
    }

    [Fact]
    public async Task Depth_zero_collection_lock_protects_membership_not_child_contents()
    {
        await using var host = await TestHost.StartAsync();
        using var directory = await host.SendAsync("MKCOL", "/dav/folder");
        using var file = await host.SendAsync("PUT", "/dav/folder/a", "before");
        var token = await host.LockAsync("/dav/folder", depth: "0");
        using var content = await host.SendAsync("PUT", "/dav/folder/a", "after");
        Assert.Equal(HttpStatusCode.NoContent, content.StatusCode);
        using var membership = await host.SendAsync("MKCOL", "/dav/folder/new");
        Assert.Equal((HttpStatusCode)423, membership.StatusCode);
        using var delete = await host.SendAsync("DELETE", "/dav/folder/a");
        Assert.Equal((HttpStatusCode)423, delete.StatusCode);
        using var permitted = await host.SendAsync("MKCOL", "/dav/folder/new",
            headers: [("If", $"<http://localhost/dav/folder> (<{token}>)")]);
        Assert.Equal(HttpStatusCode.Created, permitted.StatusCode);
    }

    [Fact]
    public async Task Infinite_collection_lock_covers_current_and_future_descendants()
    {
        await using var host = await TestHost.StartAsync();
        using var directory = await host.SendAsync("MKCOL", "/dav/folder");
        var token = await host.LockAsync("/dav/folder", depth: "infinity");
        using var created = await host.SendAsync("PUT", "/dav/folder/a", "a", [("If", $"(<{token}>)")]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var blocked = await host.SendAsync("PUT", "/dav/folder/a", "b");
        Assert.Equal((HttpStatusCode)423, blocked.StatusCode);
        using var discovery = await host.SendAsync("PROPFIND", "/dav/folder/a");
        Assert.Contains(token, await discovery.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Concurrent_exclusive_acquisition_has_exactly_one_winner()
    {
        await using var host = await TestHost.StartAsync();
        using var file = await host.SendAsync("PUT", "/dav/a", "a");
        var responses = await Task.WhenAll(host.LockResponseAsync("/dav/a"), host.LockResponseAsync("/dav/a"));
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(responses, r => r.StatusCode == (HttpStatusCode)423);
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    [Fact]
    public async Task Recursive_lock_acquisition_cannot_partially_succeed()
    {
        await using var host = await TestHost.StartAsync();
        using var directory = await host.SendAsync("MKCOL", "/dav/folder");
        _ = await host.LockAsync("/dav/folder/a");
        using var parent = await host.LockResponseAsync("/dav/folder", depth: "infinity");
        Assert.Equal((HttpStatusCode)423, parent.StatusCode);
        using var find = await host.SendAsync("PROPFIND", "/dav/folder", headers: [("Depth", "0")]);
        Assert.Empty(XDocument.Parse(await find.Content.ReadAsStringAsync()).Descendants(Dav + "activelock"));
    }

    [Fact]
    public async Task Copy_does_not_require_source_token_and_move_requires_tagged_source_and_destination_tokens()
    {
        await using var host = await TestHost.StartAsync();
        using var source = await host.SendAsync("PUT", "/dav/source", "source");
        var sourceToken = await host.LockAsync("/dav/source");
        using var copy = await host.SendAsync("COPY", "/dav/source",
            headers: [("Destination", "http://localhost/dav/copy")]);
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        var targetToken = await host.LockAsync("/dav/target");
        using var missingSource = await host.SendAsync("MOVE", "/dav/source",
            headers: [("Destination", "http://localhost/dav/target")]);
        Assert.Equal((HttpStatusCode)423, missingSource.StatusCode);
        using var moved = await host.SendAsync("MOVE", "/dav/source", headers:
        [
            ("Destination", "http://localhost/dav/target"),
            ("If", $"<http://localhost/dav/source> (<{sourceToken}>) <http://localhost/dav/target> (<{targetToken}>)")
        ]);
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        Assert.Equal("source", await host.Client.GetStringAsync("/dav/target"));
        using var old = await host.SendAsync("GET", "/dav/source");
        Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        using var targetLocked = await host.SendAsync("PUT", "/dav/target", "bad");
        Assert.Equal((HttpStatusCode)423, targetLocked.StatusCode);
        using var oldToken = await host.SendAsync("UNLOCK", "/dav/source",
            headers: [("Lock-Token", $"<{sourceToken}>")]);
        Assert.Equal(HttpStatusCode.Conflict, oldToken.StatusCode);
    }

    [Fact]
    public async Task Descendant_lock_blocks_recursive_deletion_without_removing_siblings()
    {
        await using var host = await TestHost.StartAsync();
        using var directory = await host.SendAsync("MKCOL", "/dav/folder");
        var token = await host.LockAsync("/dav/folder/a");
        using var sibling = await host.SendAsync("PUT", "/dav/folder/b", "b");
        using var blocked = await host.SendAsync("DELETE", "/dav/folder");
        Assert.Equal((HttpStatusCode)207, blocked.StatusCode);
        Assert.Contains("423", await blocked.Content.ReadAsStringAsync());
        Assert.Equal("b", await host.Client.GetStringAsync("/dav/folder/b"));
        using var deleted = await host.SendAsync("DELETE", "/dav/folder", headers:
            [("If", $"<http://localhost/dav/folder/a> (<{token}>)")]);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var absent = await host.SendAsync("GET", "/dav/folder/a");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
    }

    [Theory]
    [InlineData("()")]
    [InlineData("(<urn:token>")]
    [InlineData("Not <urn:token>")]
    [InlineData("(<urn:token>) trailing")]
    [InlineData("([unquoted])")]
    [InlineData("(<urn:token>) <http://localhost/dav/a> (<urn:other>)")]
    public async Task Malformed_if_headers_fail_without_mutation(string condition)
    {
        await using var host = await TestHost.StartAsync();
        using var response = await host.SendAsync("PUT", "/dav/a", "bad", [("If", condition)]);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var missing = await host.SendAsync("GET", "/dav/a");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task If_grammar_evaluates_or_and_not_and_etags()
    {
        await using var host = await TestHost.StartAsync();
        using var created = await host.SendAsync("PUT", "/dav/a", "a");
        var etag = created.Headers.ETag!.ToString();
        var token = await host.LockAsync("/dav/a");
        using var failed = await host.SendAsync("PUT", "/dav/a", "bad",
            [("If", $"(<{token}> [\"wrong\"])")]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, failed.StatusCode);
        using var succeeded = await host.SendAsync("PUT", "/dav/a", "good",
            [("If", $"(<urn:unknown>) (<{token}> [{etag}] Not <DAV:no-lock>)")]);
        Assert.Equal(HttpStatusCode.NoContent, succeeded.StatusCode);
    }

    [Fact]
    public async Task Refresh_and_expiry_use_injected_time_without_cleanup_timer()
    {
        await using var host = await TestHost.StartAsync();
        var token = await host.LockAsync("/dav/a", timeout: "Second-10");
        host.Clock.Advance(TimeSpan.FromSeconds(9));
        using var refresh = await host.SendAsync("LOCK", "/dav/a",
            headers: [("If", $"(<{token}>)"), ("Timeout", "Second-20")]);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        host.Clock.Advance(TimeSpan.FromSeconds(11));
        using var blocked = await host.SendAsync("PUT", "/dav/a", "bad");
        Assert.Equal((HttpStatusCode)423, blocked.StatusCode);
        host.Clock.Advance(TimeSpan.FromSeconds(10));
        using var expired = await host.SendAsync("PUT", "/dav/a", "good");
        Assert.Equal(HttpStatusCode.NoContent, expired.StatusCode);
        using var oldRefresh = await host.SendAsync("LOCK", "/dav/a", headers: [("If", $"(<{token}>)")]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, oldRefresh.StatusCode);
    }

    [Fact]
    public async Task Restart_loses_locks_but_preserves_content_and_never_reuses_token()
    {
        await using var host = await TestHost.StartAsync();
        var token = await host.LockAsync("/dav/a");
        using var write = await host.SendAsync("PUT", "/dav/a", "persisted", [("If", $"(<{token}>)")]);
        await host.RestartAsync();
        Assert.Equal("persisted", await host.Client.GetStringAsync("/dav/a"));
        var next = await host.LockAsync("/dav/a");
        Assert.NotEqual(token, next);
        using var stale = await host.SendAsync("PUT", "/dav/a", "bad", [("If", $"(<{token}>)")]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    [Fact]
    public async Task Limits_and_safe_xml_fail_explicitly_without_creating_resources()
    {
        await using var host = await TestHost.StartAsync(options: o =>
        {
            o.MaxUploadBytes = 4;
            o.MaxXmlBytes = 256;
            o.MaxEntries = 2;
        });
        using var boundary = await host.SendAsync("PUT", "/dav/a", "1234");
        Assert.Equal(HttpStatusCode.Created, boundary.StatusCode);
        using var large = await host.SendAsync("PUT", "/dav/too-large", "12345");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        using var largeXml = await host.SendXmlAsync("PROPFIND", "/dav/", new string('x', 257));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, largeXml.StatusCode);
        using var dtd = await host.SendXmlAsync("PROPFIND", "/dav/", """
            <!DOCTYPE propfind [<!ENTITY x SYSTEM "file:///sensitive">]>
            <D:propfind xmlns:D="DAV:"><D:allprop/>&x;</D:propfind>
            """);
        Assert.Equal(HttpStatusCode.BadRequest, dtd.StatusCode);
        using var malformedLock = await host.SendXmlAsync("LOCK", "/dav/a", """
            <D:lockinfo xmlns:D="DAV:"><D:lockscope><D:exclusive/></D:lockscope>
            <D:locktype><D:write/><D:write/></D:locktype></D:lockinfo>
            """);
        Assert.Equal(HttpStatusCode.BadRequest, malformedLock.StatusCode);
        using var a = await host.SendAsync("PUT", "/dav/a", "a");
        using var traversalBoundary = await host.SendAsync("PROPFIND", "/dav/");
        Assert.Equal((HttpStatusCode)207, traversalBoundary.StatusCode);
        using var b = await host.SendAsync("PUT", "/dav/b", "b");
        using var traversal = await host.SendAsync("PROPFIND", "/dav/");
        Assert.Equal((HttpStatusCode)507, traversal.StatusCode);
    }

    [Fact]
    public async Task Resource_authorization_filters_enumeration_and_blocks_mutation()
    {
        await using var host = await TestHost.StartAsync(authorizer: new DenyPrivate());
        Directory.CreateDirectory(Path.Combine(host.ContentRoot, "private"));
        await File.WriteAllTextAsync(Path.Combine(host.ContentRoot, "private", "secret"), "secret");
        using var denied = await host.SendAsync("GET", "/dav/private/secret");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var find = await host.SendAsync("PROPFIND", "/dav/");
        Assert.DoesNotContain("private", await find.Content.ReadAsStringAsync());
        using var write = await host.SendAsync("PUT", "/dav/private/new", "bad");
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
    }

    [Fact]
    public async Task Endpoint_conventions_enforce_host_authentication()
    {
        await using var host = await TestHost.StartAsync(requireAuthorization: true);
        host.User = null;
        using var denied = await host.SendAsync("OPTIONS", "/dav/");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        host.User = "alice";
        using var allowed = await host.SendAsync("OPTIONS", "/dav/");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Named_mounts_keep_content_and_locks_isolated()
    {
        await using var host = await TestHost.StartAsync();
        _ = await host.LockAsync("/dav/a");
        using var created = await host.SendAsync("PUT", "/other/a", "independent");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("", await host.Client.GetStringAsync("/dav/a"));
        Assert.Equal("independent", await host.Client.GetStringAsync("/other/a"));
    }

    [Fact]
    public async Task Pathbase_destinations_and_multistatus_hrefs_remain_inside_mount()
    {
        await using var host = await TestHost.StartAsync(pathBase: "/base");
        using var source = await host.SendAsync("PUT", "/base/dav/source", "a");
        using var copy = await host.SendAsync("COPY", "/base/dav/source",
            headers: [("Destination", "http://localhost/base/dav/target")]);
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        using var directory = await host.SendAsync("MKCOL", "/base/dav/folder");
        _ = await host.LockAsync("/base/dav/folder/a");
        using var deletion = await host.SendAsync("DELETE", "/base/dav/folder");
        Assert.Equal((HttpStatusCode)207, deletion.StatusCode);
        Assert.Contains("/base/dav/folder/a", await deletion.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("http://different/dav/a", 502)]
    [InlineData("http://localhost/other/a", 403)]
    [InlineData("http://localhost/dav/a/child", 403)]
    [InlineData("http://localhost/dav/a%2fchild", 400)]
    public async Task Invalid_destinations_cannot_escape_or_overlap_source(string destination, int status)
    {
        await using var host = await TestHost.StartAsync();
        using var source = await host.SendAsync("PUT", "/dav/a", "a");
        using var response = await host.SendAsync("COPY", "/dav/a", headers: [("Destination", destination)]);
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public async Task Literal_percent_encoded_names_are_not_decoded_twice()
    {
        await using var host = await TestHost.StartAsync();
        using var created = await host.SendAsync("PUT", "/dav/literal%252Fname", "a");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(File.Exists(Path.Combine(host.ContentRoot, "literal%2Fname")));
        Assert.Equal("a", await host.Client.GetStringAsync("/dav/literal%252Fname"));
    }

    [Fact]
    public async Task Route_groups_and_absolute_path_destination_references_are_supported()
    {
        await using var host = await TestHost.StartAsync();
        using var created = await host.SendAsync("PUT", "/api/documents/source", "source");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var moved = await host.SendAsync("MOVE", "/api/documents/source",
            headers: [("Destination", "/api/documents/target")]);
        Assert.Equal(HttpStatusCode.Created, moved.StatusCode);
        Assert.Equal("source", await host.Client.GetStringAsync("/dav/target"));
        var token = await host.LockAsync("/api/documents/target");
        using var updated = await host.SendAsync("PUT", "/api/documents/target", "updated",
            [("If", $"</api/documents/target> (<{token}>)")]);
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        using var find = await host.SendAsync("PROPFIND", "/api/documents/");
        Assert.Contains("/api/documents/target", await find.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Content_metadata_survives_property_updates_copy_and_restart()
    {
        await using var host = await TestHost.StartAsync();
        using var created = await host.SendAsync("PUT", "/dav/a", "content",
            [("Content-Type", "application/x-test"), ("Content-Language", "fr")]);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var patched = await host.SendXmlAsync("PROPPATCH", "/dav/a", """
            <D:propertyupdate xmlns:D="DAV:" xmlns:T="urn:test"><D:set><D:prop><T:name>test</T:name></D:prop></D:set></D:propertyupdate>
            """);
        using var copied = await host.SendAsync("COPY", "/dav/a", headers: [("Destination", "/dav/copy.bin")]);
        Assert.Equal(HttpStatusCode.Created, copied.StatusCode);
        await host.RestartAsync();
        foreach (var path in new[] { "/dav/a", "/dav/copy.bin" })
        {
            using var read = await host.SendAsync("GET", path);
            Assert.Equal("application/x-test", read.Content.Headers.ContentType!.MediaType);
            Assert.Equal("fr", Assert.Single(read.Content.Headers.ContentLanguage));
            using var find = await host.SendAsync("PROPFIND", path);
            var xml = XDocument.Parse(await find.Content.ReadAsStringAsync());
            Assert.Equal("application/x-test", xml.Descendants(Dav + "getcontenttype").Single().Value);
            Assert.Equal("test", xml.Descendants(XName.Get("name", "urn:test")).Single().Value);
        }
    }

    [Fact]
    public async Task Failed_property_snapshot_commit_does_not_change_live_or_persisted_properties()
    {
        await using var host = await TestHost.StartAsync();
        using var created = await host.SendAsync("PUT", "/dav/a", "content");
        const string patch = """
            <D:propertyupdate xmlns:D="DAV:" xmlns:T="urn:test"><D:set><D:prop><T:name>{0}</T:name></D:prop></D:set></D:propertyupdate>
            """;
        using var initial = await host.SendXmlAsync("PROPPATCH", "/dav/a", string.Format(patch, "original"));
        var metadata = Path.Combine(host.MetadataRoot, "properties.xml");
        var backup = Path.Combine(host.MetadataRoot, "original.xml");
        File.Move(metadata, backup);
        Directory.CreateDirectory(metadata);
        try
        {
            using var failed = await host.SendXmlAsync("PROPPATCH", "/dav/a", string.Format(patch, "changed"));
            Assert.Contains(failed.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError });
            using var find = await host.SendAsync("PROPFIND", "/dav/a");
            Assert.Equal("original", XDocument.Parse(await find.Content.ReadAsStringAsync())
                .Descendants(XName.Get("name", "urn:test")).Single().Value);
        }
        finally
        {
            Directory.Delete(metadata);
            File.Move(backup, metadata);
        }
        await host.RestartAsync();
        using var persisted = await host.SendAsync("PROPFIND", "/dav/a");
        Assert.Equal("original", XDocument.Parse(await persisted.Content.ReadAsStringAsync())
            .Descendants(XName.Get("name", "urn:test")).Single().Value);
        Assert.Empty(Directory.GetFiles(host.MetadataRoot, "*.tmp"));
    }

    [Fact]
    public async Task Failed_creation_during_lock_acquisition_rolls_back_lock_state()
    {
        var fail = true;
        await using var host = await TestHost.StartAsync(decorate: store => new InterceptedStore(store,
            (_, _) => fail ? ValueTask.FromException(new WebdavException(507, "Injected storage failure.")) :
                ValueTask.CompletedTask));
        using var failed = await host.LockResponseAsync("/dav/a");
        Assert.Equal((HttpStatusCode)507, failed.StatusCode);
        fail = false;
        _ = await host.LockAsync("/dav/a");
    }

    [Fact]
    public async Task Lock_request_waits_for_inflight_mutation_commit()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ProbeCoordinator();
        await using var host = await TestHost.StartAsync(decorate: store => new InterceptedStore(store,
            async (_, cancellation) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(cancellation);
            }), coordinator: coordinator);
        var write = host.SendAsync("PUT", "/dav/a", "committed");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var locking = host.LockResponseAsync("/dav/a");
        try
        {
            await coordinator.SecondRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(locking.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        using var written = await write;
        using var locked = await locking;
        Assert.Equal(HttpStatusCode.Created, written.StatusCode);
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Equal("committed", await host.Client.GetStringAsync("/dav/a"));
    }

    [Fact]
    public async Task Moving_collection_preserves_dead_properties_without_moving_source_locks()
    {
        await using var host = await TestHost.StartAsync();
        using var directory = await host.SendAsync("MKCOL", "/dav/folder");
        using var file = await host.SendAsync("PUT", "/dav/folder/a", "a");
        using var patch = await host.SendXmlAsync("PROPPATCH", "/dav/folder/a", """
            <D:propertyupdate xmlns:D="DAV:" xmlns:T="urn:test"><D:set><D:prop><T:name>kept</T:name></D:prop></D:set></D:propertyupdate>
            """);
        var token = await host.LockAsync("/dav/folder", depth: "infinity");
        using var moved = await host.SendAsync("MOVE", "/dav/folder",
            headers: [("Destination", "/dav/moved"), ("If", $"(<{token}>)")]);
        Assert.Equal(HttpStatusCode.Created, moved.StatusCode);
        await host.RestartAsync();
        using var find = await host.SendAsync("PROPFIND", "/dav/moved/a");
        var xml = XDocument.Parse(await find.Content.ReadAsStringAsync());
        Assert.Equal("kept", xml.Descendants(XName.Get("name", "urn:test")).Single().Value);
        Assert.Empty(xml.Descendants(Dav + "activelock"));
        Assert.Equal("a", await host.Client.GetStringAsync("/dav/moved/a"));
    }

    [Fact]
    public async Task Overwriting_copy_preserves_destination_root_lock_but_never_copies_source_lock()
    {
        await using var host = await TestHost.StartAsync();
        var source = await host.LockAsync("/dav/source");
        using var content = await host.SendAsync("PUT", "/dav/source", "source", [("If", $"(<{source}>)")]);
        var target = await host.LockAsync("/dav/target");
        using var copied = await host.SendAsync("COPY", "/dav/source",
            headers: [("Destination", "/dav/target"), ("If", $"</dav/target> (<{target}>)")]);
        Assert.Equal(HttpStatusCode.NoContent, copied.StatusCode);
        using var find = await host.SendAsync("PROPFIND", "/dav/target");
        var xml = XDocument.Parse(await find.Content.ReadAsStringAsync());
        Assert.Equal(target, xml.Descendants(Dav + "locktoken").Single().Value);
        Assert.DoesNotContain(source, await find.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Real_http_transport_serves_the_mounted_resource()
    {
        await using var host = await TestHost.StartAsync(realHttp: true);
        using var created = await host.SendAsync("PUT", "/dav/a", "over HTTP");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("over HTTP", await host.Client.GetStringAsync("/dav/a"));
        _ = await host.LockAsync("/dav/a");
        using var denied = await host.SendAsync("PUT", "/dav/a", "blocked");
        Assert.Equal((HttpStatusCode)423, denied.StatusCode);
    }

    [Fact]
    public async Task Upload_rechecks_locks_acquired_while_request_body_is_still_arriving()
    {
        await using var host = await TestHost.StartAsync();
        using var content = new PausedContent();
        var uploading = host.SendContentAsync("PUT", "/dav/a", content);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            using var locked = await host.LockResponseAsync("/dav/a").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.Created, locked.StatusCode);
        }
        finally
        {
            content.Release.TrySetResult();
        }
        using var result = await uploading;
        Assert.Equal((HttpStatusCode)423, result.StatusCode);
        Assert.Equal("", await host.Client.GetStringAsync("/dav/a"));
    }

    [Fact]
    public async Task Recursive_copy_cannot_overwrite_locked_destination_descendants()
    {
        await using var host = await TestHost.StartAsync();
        using var source = await host.SendAsync("MKCOL", "/dav/source");
        using var child = await host.SendAsync("PUT", "/dav/source/a", "source");
        using var target = await host.SendAsync("MKCOL", "/dav/target");
        var token = await host.LockAsync("/dav/target/a");
        using var targetContent = await host.SendAsync("PUT", "/dav/target/a", "target", [("If", $"(<{token}>)")]);
        using var copied = await host.SendAsync("COPY", "/dav/source", headers: [("Destination", "/dav/target")]);
        Assert.Equal((HttpStatusCode)207, copied.StatusCode);
        Assert.Contains("423", await copied.Content.ReadAsStringAsync());
        Assert.Equal("target", await host.Client.GetStringAsync("/dav/target/a"));
        using var shallow = await host.SendAsync("COPY", "/dav/source",
            headers: [("Destination", "/dav/shallow"), ("Depth", "0")]);
        Assert.Equal(HttpStatusCode.Created, shallow.StatusCode);
        using var find = await host.SendAsync("PROPFIND", "/dav/shallow");
        Assert.Single(XDocument.Parse(await find.Content.ReadAsStringAsync()).Descendants(Dav + "response"));
    }

    [Fact]
    public async Task Moving_older_content_over_destination_advances_last_modified_validator()
    {
        await using var host = await TestHost.StartAsync();
        using var source = await host.SendAsync("PUT", "/dav/source", "source");
        using var target = await host.SendAsync("PUT", "/dav/target", "target");
        File.SetLastWriteTimeUtc(Path.Combine(host.ContentRoot, "source"), DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(Path.Combine(host.ContentRoot, "target"), DateTime.UtcNow.AddDays(-1));
        using var old = await host.SendAsync("GET", "/dav/target");
        var lastModified = old.Content.Headers.LastModified!.Value.ToString("R");
        using var moved = await host.SendAsync("MOVE", "/dav/source", headers: [("Destination", "/dav/target")]);
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        using var stale = await host.SendAsync("PUT", "/dav/target", "stale",
            [("If-Unmodified-Since", lastModified)]);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("source", await host.Client.GetStringAsync("/dav/target"));
    }

    [Fact]
    public async Task Failed_file_copy_does_not_remove_existing_destination()
    {
        var fail = false;
        await using var host = await TestHost.StartAsync(decorate: store => new InterceptedStore(store,
            (path, _) => fail && path == "/target"
                ? ValueTask.FromException(new WebdavException(507, "Injected storage failure."))
                : ValueTask.CompletedTask));
        using var source = await host.SendAsync("PUT", "/dav/source", "source");
        using var target = await host.SendAsync("PUT", "/dav/target", "original target");
        fail = true;
        using var copied = await host.SendAsync("COPY", "/dav/source", headers: [("Destination", "/dav/target")]);
        Assert.Equal((HttpStatusCode)507, copied.StatusCode);
        Assert.Equal("original target", await host.Client.GetStringAsync("/dav/target"));
    }

    private sealed class DenyPrivate : IWebdavAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(HttpContext context, WebdavAccess access, CancellationToken token) =>
            ValueTask.FromResult(!access.Path.StartsWith("/private", StringComparison.Ordinal));
    }
}

internal sealed class TestClock : TimeProvider
{
    private long timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref timestamp);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
    public void Advance(TimeSpan duration) => Interlocked.Add(ref timestamp, duration.Ticks);
}

internal sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var name = Request.Headers["X-User"].ToString();
        return Task.FromResult(name.Length == 0 ? AuthenticateResult.NoResult() :
            AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, name)], Scheme.Name)), Scheme.Name)));
    }
}

internal sealed class TestHost : IAsyncDisposable
{
    private WebApplication app = null!;
    private readonly string directory = Directory.CreateTempSubdirectory("Soukoku.Webdav.Tests-").FullName;
    private readonly Action<WebdavOptions>? options;
    private readonly IWebdavAuthorizer? authorizer;
    private readonly bool requireAuthorization;
    private readonly string? pathBase;
    private readonly Func<IWebdavStore, IWebdavStore>? decorate;
    private readonly IWebdavCoordinator? coordinator;
    private readonly bool realHttp;
    public string ContentRoot => Path.Combine(directory, "content");
    public string MetadataRoot => Path.Combine(directory, "metadata");
    public TestClock Clock { get; } = new();
    public HttpClient Client { get; private set; } = null!;
    public string? User { get; set; } = "alice";

    private TestHost(Action<WebdavOptions>? options, IWebdavAuthorizer? authorizer,
        bool requireAuthorization, string? pathBase, Func<IWebdavStore, IWebdavStore>? decorate,
        IWebdavCoordinator? coordinator, bool realHttp)
    {
        this.options = options;
        this.authorizer = authorizer;
        this.requireAuthorization = requireAuthorization;
        this.pathBase = pathBase;
        this.decorate = decorate;
        this.coordinator = coordinator;
        this.realHttp = realHttp;
    }

    public static async Task<TestHost> StartAsync(Action<WebdavOptions>? options = null,
        IWebdavAuthorizer? authorizer = null, bool requireAuthorization = false, string? pathBase = null,
        Func<IWebdavStore, IWebdavStore>? decorate = null, IWebdavCoordinator? coordinator = null,
        bool realHttp = false)
    {
        var host = new TestHost(options, authorizer, requireAuthorization, pathBase, decorate, coordinator, realHttp);
        await host.StartAppAsync();
        return host;
    }

    private async Task StartAppAsync()
    {
        var builder = WebApplication.CreateBuilder();
        if (realHttp)
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        else
            builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(Clock);
        var dav = builder.Services.AddWebdav();
        var physical = new PhysicalFileSystemOptions
        {
            RootPath = ContentRoot,
            MetadataPath = MetadataRoot
        };
        if (decorate is null)
            dav.AddPhysicalFileSystem(o =>
            {
                o.RootPath = physical.RootPath;
                o.MetadataPath = physical.MetadataPath;
            }, configureWebdav: options);
        else
            dav.AddStore(_ => decorate(new PhysicalFileSystemStore(physical)), configure: options,
                coordinator: coordinator is null ? null : _ => coordinator);
        dav.AddPhysicalFileSystem(o =>
        {
            o.RootPath = Path.Combine(directory, "other-content");
            o.MetadataPath = Path.Combine(directory, "other-metadata");
        }, "other");
        if (authorizer is not null)
            builder.Services.AddSingleton(authorizer);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", _ => { });
        builder.Services.AddAuthorization();
        app = builder.Build();
        if (pathBase is not null)
            app.UsePathBase(pathBase);
        app.UseAuthentication();
        app.UseAuthorization();
        var endpoint = app.MapWebdav();
        if (requireAuthorization)
            endpoint.RequireAuthorization();
        app.MapWebdav("/other", "other");
        app.MapGroup("/api").MapWebdav("/documents");
        app.MapGet("/health", () => "healthy");
        await app.StartAsync();
        Client = realHttp ? new HttpClient { BaseAddress = new Uri(app.Urls.Single()) } : app.GetTestClient();
    }

    public async Task RestartAsync()
    {
        Client.Dispose();
        await app.DisposeAsync();
        await StartAppAsync();
    }

    public Task<HttpResponseMessage> SendAsync(string method, string path, string? body = null,
        (string Name, string Value)[]? headers = null) =>
        SendCoreAsync(method, path, body is null ? null : new StringContent(body), headers);

    public Task<HttpResponseMessage> SendXmlAsync(string method, string path, string xml,
        (string Name, string Value)[]? headers = null) =>
        SendCoreAsync(method, path, new StringContent(xml, Encoding.UTF8, "application/xml"), headers);

    public Task<HttpResponseMessage> SendContentAsync(string method, string path, HttpContent content) =>
        SendCoreAsync(method, path, content, null);

    private async Task<HttpResponseMessage> SendCoreAsync(string method, string path, HttpContent? content,
        (string Name, string Value)[]? headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
        if (User is not null)
            request.Headers.Add("X-User", User);
        foreach (var (name, value) in headers ?? [])
            if (!request.Headers.TryAddWithoutValidation(name, value) && request.Content is not null)
            {
                request.Content.Headers.Remove(name);
                request.Content.Headers.TryAddWithoutValidation(name, value);
            }
        return await Client.SendAsync(request);
    }

    public Task<HttpResponseMessage> LockResponseAsync(string path, bool shared = false,
        string depth = "0", string timeout = "Second-120", string? owner = null) =>
        SendXmlAsync("LOCK", path,
            $"""
            <D:lockinfo xmlns:D="DAV:"><D:lockscope><D:{(shared ? "shared" : "exclusive")}/></D:lockscope>
            <D:locktype><D:write/></D:locktype>{(owner is null ? "" : $"<D:owner>{owner}</D:owner>")}</D:lockinfo>
            """, [("Depth", depth), ("Timeout", timeout)]);

    public async Task<string> LockAsync(string path, bool shared = false,
        string depth = "0", string timeout = "Second-120", string? owner = null)
    {
        using var response = await LockResponseAsync(path, shared, depth, timeout, owner);
        Assert.True(response.IsSuccessStatusCode, $"LOCK failed: {response.StatusCode}");
        return response.Headers.GetValues("Lock-Token").Single()[1..^1];
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.DisposeAsync();
        Directory.Delete(directory, true);
    }
}

internal sealed class InterceptedStore(IWebdavStore inner, Func<string, CancellationToken, ValueTask> beforePut)
    : IWebdavStore
{
    public StringComparer PathComparer => inner.PathComparer;
    public ValueTask<WebdavResource?> GetAsync(string path, CancellationToken token) => inner.GetAsync(path, token);
    public IAsyncEnumerable<WebdavResource> GetChildrenAsync(string path, CancellationToken token) =>
        inner.GetChildrenAsync(path, token);
    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken token) => inner.OpenReadAsync(path, token);
    public async ValueTask PutAsync(string path, Stream content, WebdavContentMetadata metadata, CancellationToken token)
    {
        await beforePut(path, token);
        await inner.PutAsync(path, content, metadata, token);
    }
    public ValueTask CreateCollectionAsync(string path, CancellationToken token) =>
        inner.CreateCollectionAsync(path, token);
    public ValueTask MoveAsync(string source, string destination, CancellationToken token) =>
        inner.MoveAsync(source, destination, token);
    public ValueTask DeleteAsync(string path, CancellationToken token) => inner.DeleteAsync(path, token);
    public ValueTask<IReadOnlyDictionary<XName, XElement>> GetPropertiesAsync(string path, CancellationToken token) =>
        inner.GetPropertiesAsync(path, token);
    public ValueTask SetPropertiesAsync(string path, IReadOnlyDictionary<XName, XElement> properties,
        CancellationToken token) => inner.SetPropertiesAsync(path, properties, token);
}

internal sealed class ProbeCoordinator : IWebdavCoordinator, IDisposable
{
    private readonly WebdavCoordinator inner = new();
    private int count;
    public TaskCompletionSource SecondRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask<IAsyncDisposable> EnterAsync(CancellationToken token)
    {
        if (Interlocked.Increment(ref count) == 2)
            SecondRequest.TrySetResult();
        return inner.EnterAsync(token);
    }
    public void Dispose() => inner.Dispose();
}

internal sealed class PausedContent : HttpContent
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes("prefix"));
        Started.TrySetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(Encoding.UTF8.GetBytes("suffix"));
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
