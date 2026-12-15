using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Soukoku.Webdav;

internal sealed class WebdavEngine(WebdavMount mount, string prefix)
{
    private static readonly XNamespace Dav = "DAV:";
    private const string Methods =
        "OPTIONS, GET, HEAD, PUT, DELETE, MKCOL, COPY, MOVE, PROPFIND, PROPPATCH, LOCK, UNLOCK";
    internal static readonly string[] SupportedMethods = Methods.Split(", ");
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private readonly IWebdavStore store = mount.Store;
    private readonly StringComparer comparer = mount.Store.PathComparer;

    public async Task InvokeAsync(HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<WebdavEngine>>();
        var originalCancellation = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(originalCancellation);
        timeout.CancelAfter(mount.Options.RequestTimeout);
        context.RequestAborted = timeout.Token;
        Stream? upload = null;
        try
        {
            var path = RequestPath(context);
            if (context.Request.Method == "PUT")
            {
                await AuthorizeAsync(context, path, WebdavOperation.Write);
                if (context.Request.Headers.ContainsKey("Content-Range"))
                    throw new WebdavException(400, "Partial PUT is not supported.");
                if (context.Request.Headers.ContentEncoding.Count > 0 &&
                    context.Request.Headers.ContentEncoding.ToString() != "identity")
                    throw new WebdavException(415, "Encoded uploads are not supported.");
                upload = await StageUploadAsync(context);
            }
            IResult result;
            await using (await mount.Coordinator.EnterAsync(context.RequestAborted))
            {
                result = await HandleAsync(context, path, upload);
            }
            await result.ExecuteAsync(context);
            logger.LogInformation("WebDAV {Method} on {Mount} completed with {StatusCode}. Trace {TraceId}",
                context.Request.Method, prefix, context.Response.StatusCode, context.TraceIdentifier);
        }
        catch (WebdavException exception) when (!context.Response.HasStarted)
        {
            logger.LogWarning("WebDAV {Method} on {Mount} rejected with {StatusCode}: {Reason}. Trace {TraceId}",
                context.Request.Method, prefix, exception.StatusCode, exception.Message, context.TraceIdentifier);
            await WriteErrorAsync(context, exception.StatusCode, exception.Condition,
                exception.ResourcePath is { } errorPath ? Href(context, errorPath) : null);
        }
        catch (XmlException exception) when (!context.Response.HasStarted)
        {
            logger.LogWarning("Invalid WebDAV XML at line {Line}. Trace {TraceId}",
                exception.LineNumber, context.TraceIdentifier);
            await WriteErrorAsync(context, 400);
        }
        catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
        {
            logger.LogWarning("WebDAV HTTP request rejected with {StatusCode}. Trace {TraceId}",
                exception.StatusCode, context.TraceIdentifier);
            await WriteErrorAsync(context, exception.StatusCode);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            logger.LogWarning("WebDAV request cancelled. Trace {TraceId}", context.TraceIdentifier);
            if (!originalCancellation.IsCancellationRequested && !context.Response.HasStarted)
            {
                context.RequestAborted = originalCancellation;
                await WriteErrorAsync(context, 408);
            }
            else if (context.Response.HasStarted)
                context.Abort();
        }
        catch (UnauthorizedAccessException exception) when (!context.Response.HasStarted)
        {
            logger.LogWarning(exception, "WebDAV storage access denied. Trace {TraceId}", context.TraceIdentifier);
            await WriteErrorAsync(context, 403);
        }
        catch (PathTooLongException exception) when (!context.Response.HasStarted)
        {
            logger.LogWarning(exception, "WebDAV path is too long. Trace {TraceId}", context.TraceIdentifier);
            await WriteErrorAsync(context, 414);
        }
        catch (IOException exception) when (!context.Response.HasStarted)
        {
            logger.LogError(exception, "WebDAV storage operation failed. Trace {TraceId}", context.TraceIdentifier);
            await WriteErrorAsync(context, StorageFailureStatus(exception));
        }
        finally
        {
            if (upload is not null)
                await upload.DisposeAsync();
            context.RequestAborted = originalCancellation;
        }
    }

    private async Task<IResult> HandleAsync(HttpContext context, string path, Stream? upload)
    {
        var request = context.Request;
        var method = request.Method;
        await AuthorizeAsync(context, path, method switch
        {
            "GET" or "HEAD" or "COPY" => WebdavOperation.Read,
            "OPTIONS" or "PROPFIND" => WebdavOperation.ReadProperties,
            "LOCK" or "UNLOCK" => WebdavOperation.Lock,
            "PROPPATCH" => WebdavOperation.WriteProperties,
            "DELETE" or "MOVE" => WebdavOperation.Delete,
            _ => WebdavOperation.Write
        });
        var resource = await store.GetAsync(path, context.RequestAborted);
        context.Response.Headers.Allow = string.Join(", ", SupportedMethods.Where(candidate =>
            !(resource?.IsCollection == true && candidate is "GET" or "HEAD" or "PUT") &&
            !(resource is not null && candidate == "MKCOL")));
        if (method == "OPTIONS")
        {
            context.Response.Headers["DAV"] = "1, 2";
            context.Response.Headers["MS-Author-Via"] = "DAV";
            return Results.StatusCode(200);
        }

        if (!SupportedMethods.Contains(method, StringComparer.Ordinal))
        {
            return Results.StatusCode(method is "POST" or "PATCH" or "TRACE" or "CONNECT" ? 405 : 501);
        }

        var ifHeader = request.Headers["If"].ToString();
        if (request.Headers.ContainsKey("If") && string.IsNullOrWhiteSpace(ifHeader))
            throw new WebdavException(400, "Malformed WebDAV If header.");
        var conditions = WebdavConditions.Parse(ifHeader);
        await EvaluateDavConditionsAsync(context, path, conditions);
        if (method is not ("GET" or "HEAD"))
            CheckHttpConditions(context, resource);
        var tokens = conditions.SelectMany(list => list.Conditions)
            .Where(item => !item.IsETag).Select(item => item.Value).ToHashSet(StringComparer.Ordinal);

        switch (method)
        {
            case "GET":
            case "HEAD":
                if (resource is null)
                    throw new WebdavException(404, "The resource does not exist.");
                if (resource.IsCollection)
                    throw new WebdavException(405, "Collection downloads are not supported.");
                var stream = await store.OpenReadAsync(path, context.RequestAborted);
                if (resource.Content?.ContentLanguage is { } language)
                    context.Response.Headers.ContentLanguage = language;
                return Results.Stream(stream, ContentType(resource), lastModified: resource.Modified,
                    entityTag: EntityTagHeaderValue.Parse(resource.ETag!), enableRangeProcessing: true);
            case "PROPFIND":
                return await PropfindAsync(context, path, resource);
            case "PROPPATCH":
                return await ProppatchAsync(context, path, resource, tokens);
            case "LOCK":
                return await LockAsync(context, path, resource, tokens);
            case "UNLOCK":
                return Unlock(context, path);
            case "PUT":
                if (resource?.IsCollection == true)
                    throw new WebdavException(405, "PUT cannot replace a collection.");
                if (resource is null)
                    await CheckParentAsync(context, path, tokens);
                RequireLocks(context, path, tokens);
                if (request.ContentType is { } contentType && !MediaTypeHeaderValue.TryParse(contentType, out _))
                    throw new WebdavException(400, "Invalid content type.");
                await store.PutAsync(path, upload!, new WebdavContentMetadata(
                    request.ContentType, request.Headers.ContentLanguage.Count > 0
                        ? request.Headers.ContentLanguage.ToString() : null), context.RequestAborted);
                context.Response.Headers.ETag = (await store.GetAsync(path, context.RequestAborted))!.ETag;
                return Results.StatusCode(resource is null ? 201 : 204);
            case "MKCOL":
                if (await HasBodyAsync(context))
                    throw new WebdavException(415, "MKCOL request bodies are not supported.");
                if (resource is not null)
                    throw new WebdavException(405, "The resource already exists.");
                await CheckParentAsync(context, path, tokens);
                RequireLocks(context, path, tokens);
                await store.CreateCollectionAsync(path, context.RequestAborted);
                return Results.StatusCode(201);
            case "DELETE":
                if (resource is null)
                    throw new WebdavException(404, "The resource does not exist.");
                if (request.Headers.TryGetValue("Depth", out var deleteDepth) && deleteDepth != "infinity")
                    throw new WebdavException(400, "DELETE requires infinite depth.");
                return await DeleteAsync(context, path, resource, tokens);
            case "COPY":
            case "MOVE":
                return await CopyMoveAsync(context, path, resource, tokens);
            default:
                throw new InvalidOperationException("Unhandled WebDAV method.");
        }
    }

    private async Task<IResult> PropfindAsync(HttpContext context, string path, WebdavResource? resource)
    {
        if (resource is null)
            throw new WebdavException(404, "The resource does not exist.");
        var body = await ReadXmlAsync(context);
        if (body is not null && body.Name != Dav + "propfind")
            throw new WebdavException(400, "Expected DAV:propfind.");
        var mode = body?.Elements().Where(e => e.Name == Dav + "prop" ||
            e.Name == Dav + "propname" || e.Name == Dav + "allprop").ToArray() ?? [];
        if (body is not null && mode.Length != 1)
            throw new WebdavException(400, "Specify one PROPFIND selection.");
        var selection = mode.FirstOrDefault();
        var depth = Depth(context, "infinity", true);
        var resources = await WalkAsync(resource, depth, context.RequestAborted,
            item => CanAuthorizeAsync(context, item.Path, WebdavOperation.ReadProperties));
        var responses = new List<XElement>();
        foreach (var item in resources)
        {
            if (!await CanAuthorizeAsync(context, item.Path, WebdavOperation.ReadProperties))
                continue;
            var available = await PropertiesAsync(context, item);
            var names = selection?.Name == Dav + "prop"
                ? selection.Elements().Select(p => p.Name)
                : available.Keys.Concat(body?.Element(Dav + "include")?.Elements().Select(p => p.Name) ?? []);
            var found = new List<XElement>();
            var missing = new List<XElement>();
            foreach (var name in names.Distinct())
                if (available.TryGetValue(name, out var value))
                    found.Add(selection?.Name == Dav + "propname" ? new XElement(name) : new XElement(value));
                else
                    missing.Add(new XElement(name));
            var response = new XElement(Dav + "response", new XElement(Dav + "href", Href(context, item)));
            if (found.Count > 0 || missing.Count == 0)
                response.Add(Propstat(found, 200));
            if (missing.Count > 0)
                response.Add(Propstat(missing, 404));
            responses.Add(response);
        }
        return XmlResult(new XElement(Dav + "multistatus", responses), 207);
    }

    private async Task<IResult> ProppatchAsync(HttpContext context, string path, WebdavResource? resource,
        HashSet<string> tokens)
    {
        if (resource is null)
            throw new WebdavException(404, "The resource does not exist.");
        RequireLocks(context, path, tokens);
        var body = await ReadXmlAsync(context);
        if (body?.Name != Dav + "propertyupdate")
            throw new WebdavException(400, "Expected DAV:propertyupdate.");
        var operations = new List<(XElement Property, bool Remove)>();
        foreach (var operation in body.Elements())
        {
            if (operation.Name != Dav + "set" && operation.Name != Dav + "remove" ||
                operation.Elements().Count() != 1 || operation.Element(Dav + "prop") is not { } prop ||
                !prop.HasElements)
                throw new WebdavException(400, "Invalid property update.");
            operations.AddRange(prop.Elements().Select(p => (p, operation.Name == Dav + "remove")));
        }
        if (operations.Count == 0)
            throw new WebdavException(400, "A property update must contain changes.");
        var protectedNames = operations.Where(o => o.Property.Name.Namespace == Dav)
            .Select(o => o.Property.Name).ToHashSet();
        var values = (await store.GetPropertiesAsync(path, context.RequestAborted))
            .ToDictionary(p => p.Key, p => p.Value);
        if (protectedNames.Count == 0)
        {
            foreach (var (property, remove) in operations)
                if (remove)
                    values.Remove(property.Name);
                else
                    values[property.Name] = new XElement(property);
            if (values.Values.Sum(value => (long)System.Text.Encoding.UTF8.GetByteCount(
                    value.ToString(SaveOptions.DisableFormatting))) > mount.Options.MaxXmlBytes)
                throw new WebdavException(507, "The resource property limit was exceeded.");
            await store.SetPropertiesAsync(path, values, context.RequestAborted);
        }
        var response = new XElement(Dav + "response", new XElement(Dav + "href", Href(context, resource)));
        foreach (var group in operations.Select(o => o.Property.Name).Distinct().GroupBy(name =>
                     protectedNames.Contains(name) ? 403 : protectedNames.Count > 0 ? 424 : 200))
            response.Add(Propstat(group.Select(name => new XElement(name)), group.Key,
                group.Key == 403 ? "cannot-modify-protected-property" : null));
        return XmlResult(new XElement(Dav + "multistatus", response), 207);
    }

    private async Task<IResult> LockAsync(HttpContext context, string path, WebdavResource? resource,
        HashSet<string> tokens)
    {
        var body = await ReadXmlAsync(context);
        var timeout = LockTimeout(context);
        var principal = WebdavPath.Principal(context.User);
        WebdavLock item;
        if (body is null)
        {
            var matches = mount.Locks.GetActiveLocks().Where(l => comparer.Equals(l.Path, path) &&
                tokens.Contains(l.Token) && l.Principal == principal).ToArray();
            if (matches.Length != 1)
                throw new WebdavException(412, "Refresh requires exactly one owned lock at this root.");
            item = mount.Locks.Refresh(matches[0].Token, timeout);
        }
        else
        {
            if (body.Name != Dav + "lockinfo" ||
                body.Elements(Dav + "locktype").Count() != 1 ||
                body.Elements(Dav + "lockscope").Count() != 1 ||
                body.Element(Dav + "locktype")?.Elements().Count() != 1 ||
                body.Element(Dav + "locktype")?.Elements().First().Name != Dav + "write" ||
                body.Element(Dav + "lockscope")?.Elements().Count() != 1 ||
                body.Element(Dav + "lockscope")?.Elements().First().Name is not { } scope ||
                scope != Dav + "exclusive" && scope != Dav + "shared" ||
                body.Elements(Dav + "owner").Count() > 1)
                throw new WebdavException(400, "Invalid write-lock request.");
            var depth = Depth(context, "infinity", false);
            if (resource is null)
                await CheckParentAsync(context, path, tokens);
            if (resource?.IsCollection == true && depth == "infinity")
                foreach (var child in await WalkAsync(resource, depth, context.RequestAborted))
                    await AuthorizeAsync(context, child.Path, WebdavOperation.Lock);
            item = mount.Locks.Create(path, principal, scope == Dav + "shared", depth == "infinity",
                body.Element(Dav + "owner"), timeout);
            if (resource is null)
            {
                var created = false;
                try
                {
                    await store.PutAsync(path, Stream.Null, new WebdavContentMetadata(), context.RequestAborted);
                    created = true;
                }
                finally
                {
                    if (!created)
                        mount.Locks.Remove(item.Token);
                }
            }
            context.Response.Headers["Lock-Token"] = $"<{item.Token}>";
        }
        return XmlResult(new XElement(Dav + "prop",
            new XElement(Dav + "lockdiscovery", ActiveLock(context, item))), resource is null ? 201 : 200);
    }

    private IResult Unlock(HttpContext context, string path)
    {
        var header = context.Request.Headers["Lock-Token"].ToString();
        if (header.Length < 3 || header[0] != '<' || header[^1] != '>' ||
            !Uri.TryCreate(header[1..^1], UriKind.Absolute, out _))
            throw new WebdavException(400, "A valid Lock-Token header is required.");
        var item = mount.Locks.GetActiveLocks().SingleOrDefault(l =>
            l.Token == header[1..^1] && comparer.Equals(l.Path, path));
        if (item is null)
            throw new WebdavException(409, "The resource is not locked by this token.", "lock-token-matches-request-uri");
        if (item.Principal != WebdavPath.Principal(context.User))
            throw new WebdavException(403, "The lock belongs to another principal.");
        mount.Locks.Remove(item.Token);
        return Results.StatusCode(204);
    }

    private async Task<IResult> DeleteAsync(HttpContext context, string path, WebdavResource resource,
        HashSet<string> tokens)
    {
        if (path == "/")
            throw new WebdavException(403, "The mount root cannot be deleted.");
        await AuthorizeAsync(context, WebdavPath.Parent(path), WebdavOperation.Write);
        RequireLocks(context, WebdavPath.Parent(path), tokens);
        var entries = await WalkAsync(resource, "infinity", context.RequestAborted);
        var failures = await PreflightAsync(context, entries, WebdavOperation.Delete, tokens, true);
        if (failures.Count > 0)
            return Multistatus(context, failures);
        var errors = await RemoveTreeAsync(context, entries);
        if (errors.FirstOrDefault(error => comparer.Equals(error.Path, path)) is { Status: > 0 } rootError)
            throw new WebdavException(rootError.Status, "The resource could not be deleted.");
        return errors.Count > 0 ? Multistatus(context, errors) : Results.StatusCode(204);
    }

    private async Task<IResult> CopyMoveAsync(HttpContext context, string path, WebdavResource? resource,
        HashSet<string> tokens)
    {
        if (resource is null)
            throw new WebdavException(404, "The resource does not exist.");
        var move = context.Request.Method == "MOVE";
        var destination = ResolveHref(context, context.Request.Headers["Destination"].ToString());
        if (path == "/" || destination == "/" ||
            WebdavPath.IsWithin(destination, path, comparer) || WebdavPath.IsWithin(path, destination, comparer))
            throw new WebdavException(403, "Overlapping source and destination trees are not supported.");
        var depth = Depth(context, "infinity", !move);
        if (move && depth != "infinity")
            throw new WebdavException(400, "MOVE requires infinite depth.");
        if (depth == "1")
            throw new WebdavException(400, "COPY does not support depth 1.");
        var overwrite = context.Request.Headers["Overwrite"].ToString();
        if (overwrite.Length > 0 && overwrite is not ("T" or "F"))
            throw new WebdavException(400, "Overwrite must be T or F.");
        await AuthorizeAsync(context, destination, WebdavOperation.Write);
        var target = await store.GetAsync(destination, context.RequestAborted);
        if (target is not null && overwrite == "F")
            throw new WebdavException(412, "The destination already exists.");
        await CheckParentAsync(context, destination, tokens);
        if (move)
        {
            await AuthorizeAsync(context, WebdavPath.Parent(path), WebdavOperation.Write);
            RequireLocks(context, WebdavPath.Parent(path), tokens);
        }
        var sourceEntries = await WalkAsync(resource, depth, context.RequestAborted);
        var targetEntries = target is null ? [] : await WalkAsync(target, "infinity", context.RequestAborted);
        var failures = await PreflightAsync(context, sourceEntries,
            move ? WebdavOperation.Delete : WebdavOperation.Read, tokens, move);
        if (!move)
            failures.AddRange(await PreflightAsync(context, sourceEntries,
                WebdavOperation.ReadProperties, tokens, false));
        failures.AddRange(await PreflightAsync(context, targetEntries, WebdavOperation.Delete, tokens, true));
        foreach (var entry in sourceEntries)
        {
            var mapped = destination + entry.Path[path.Length..];
            if (!await CanAuthorizeAsync(context, mapped, WebdavOperation.Create) ||
                !move && !await CanAuthorizeAsync(context, mapped, WebdavOperation.WriteProperties))
            {
                if (comparer.Equals(mapped, destination))
                    throw new WebdavException(403, "Destination access denied.");
                failures.Add((mapped, 403));
                continue;
            }
            try { RequireLocks(context, mapped, tokens); }
            catch (WebdavException exception) when (exception.StatusCode == 423 && !comparer.Equals(mapped, destination))
            {
                failures.Add((mapped, 423));
            }
        }
        if (failures.Count > 0)
            return Multistatus(context, failures);

        if (target is not null && (resource.IsCollection || target.IsCollection))
        {
            failures.AddRange(await RemoveTreeAsync(context, targetEntries, preserveRootLock: true));
            if (failures.Count > 0)
                return Multistatus(context, failures);
        }
        if (move)
        {
            await store.MoveAsync(path, destination, context.RequestAborted);
            foreach (var item in mount.Locks.GetActiveLocks().Where(l => WebdavPath.IsWithin(l.Path, path, comparer)))
                mount.Locks.Remove(item.Token);
            return Results.StatusCode(target is null ? 201 : 204);
        }
        foreach (var entry in sourceEntries)
        {
            var mapped = destination + entry.Path[path.Length..];
            try
            {
                var properties = await store.GetPropertiesAsync(entry.Path, context.RequestAborted);
                if (entry.IsCollection)
                    await store.CreateCollectionAsync(mapped, context.RequestAborted);
                else
                {
                    await using var stream = await store.OpenReadAsync(entry.Path, context.RequestAborted);
                    await store.PutAsync(mapped, stream, new WebdavContentMetadata(
                        ContentType(entry), entry.Content?.ContentLanguage), context.RequestAborted);
                }
                await store.SetPropertiesAsync(mapped, properties, context.RequestAborted);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WebdavException)
            {
                LogRecursiveFailure(context, exception);
                failures.Add((mapped, StorageFailureStatus(exception)));
                break;
            }
        }
        if (failures.FirstOrDefault(error => comparer.Equals(error.Path, destination)) is { Status: > 0 } copyError)
            throw new WebdavException(copyError.Status, "The resource could not be copied.");
        return failures.Count > 0 ? Multistatus(context, failures) : Results.StatusCode(target is null ? 201 : 204);
    }

    private async Task<List<(string Path, int Status)>> PreflightAsync(HttpContext context,
        IReadOnlyList<WebdavResource> entries, WebdavOperation operation, HashSet<string> tokens, bool checkLocks)
    {
        var failures = new List<(string, int)>();
        foreach (var entry in entries)
        {
            if (!await CanAuthorizeAsync(context, entry.Path, operation))
                failures.Add((entry.Path, 403));
            else if (checkLocks)
            {
                try { RequireLocks(context, entry.Path, tokens); }
                catch (WebdavException exception) when (exception.StatusCode == 423)
                {
                    failures.Add((entry.Path, 423));
                }
            }
        }
        if (failures.Any(f => comparer.Equals(f.Item1, entries[0].Path)))
            throw new WebdavException(failures[0].Item2, "The operation is not permitted on the root resource.");
        return failures;
    }

    private async Task<List<(string Path, int Status)>> RemoveTreeAsync(HttpContext context,
        IReadOnlyList<WebdavResource> entries, bool preserveRootLock = false)
    {
        var failures = new List<(string, int)>();
        foreach (var entry in entries.Reverse())
        {
            if (failures.Any(f => WebdavPath.IsWithin(f.Item1, entry.Path, comparer)))
                continue;
            try
            {
                await store.DeleteAsync(entry.Path, context.RequestAborted);
                foreach (var item in mount.Locks.GetActiveLocks().Where(l =>
                             comparer.Equals(l.Path, entry.Path) &&
                             !(preserveRootLock && comparer.Equals(l.Path, entries[0].Path))))
                    mount.Locks.Remove(item.Token);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WebdavException)
            {
                LogRecursiveFailure(context, exception);
                failures.Add((entry.Path, StorageFailureStatus(exception)));
            }
        }
        return failures;
    }

    private async Task<IReadOnlyDictionary<XName, XElement>> PropertiesAsync(
        HttpContext context, WebdavResource resource)
    {
        var result = (await store.GetPropertiesAsync(resource.Path, context.RequestAborted))
            .ToDictionary(p => p.Key, p => p.Value);
        void Set(string name, object? value) => result[Dav + name] = new XElement(Dav + name, value);
        Set("displayname", resource.Path == "/" ? "/" : resource.Path[(resource.Path.LastIndexOf('/') + 1)..]);
        Set("creationdate", resource.Created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        Set("getlastmodified", resource.Modified.UtcDateTime.ToString("R", CultureInfo.InvariantCulture));
        Set("resourcetype", resource.IsCollection ? new XElement(Dav + "collection") : null);
        if (!resource.IsCollection)
        {
            Set("getcontentlength", resource.Length.ToString(CultureInfo.InvariantCulture));
            Set("getcontenttype", ContentType(resource));
            if (resource.Content?.ContentLanguage is { } language)
                Set("getcontentlanguage", language);
            Set("getetag", resource.ETag);
        }
        Set("supportedlock", new[] { "exclusive", "shared" }.Select(scope =>
            new XElement(Dav + "lockentry",
                new XElement(Dav + "lockscope", new XElement(Dav + scope)),
                new XElement(Dav + "locktype", new XElement(Dav + "write")))));
        Set("lockdiscovery", mount.Locks.GetActiveLocks().Where(l => Covers(l, resource.Path))
            .Select(l => ActiveLock(context, l)));
        return result;
    }

    private XElement ActiveLock(HttpContext context, WebdavLock item) =>
        new(Dav + "activelock",
            new XElement(Dav + "locktype", new XElement(Dav + "write")),
            new XElement(Dav + "lockscope", new XElement(Dav + (item.Shared ? "shared" : "exclusive"))),
            new XElement(Dav + "depth", item.InfiniteDepth ? "infinity" : "0"),
            item.Owner is null ? null : new XElement(item.Owner),
            new XElement(Dav + "timeout", $"Second-{Math.Max(1, (long)Math.Ceiling(item.Timeout.TotalSeconds))}"),
            new XElement(Dav + "locktoken", new XElement(Dav + "href", item.Token)),
            new XElement(Dav + "lockroot", new XElement(Dav + "href", Href(context, item.Path))));

    private async Task EvaluateDavConditionsAsync(HttpContext context, string path,
        IReadOnlyList<DavConditionList> lists)
    {
        foreach (var group in lists.GroupBy(list => list.Href is null ? path : ResolveHref(context, list.Href), comparer))
        {
            if (!comparer.Equals(group.Key, path))
                await AuthorizeAsync(context, group.Key, WebdavOperation.Write);
            var resource = await store.GetAsync(group.Key, context.RequestAborted);
            var active = mount.Locks.GetActiveLocks().Where(l => Covers(l, group.Key))
                .Select(l => l.Token).ToHashSet(StringComparer.Ordinal);
            if (!group.Any(list => list.Conditions.All(condition =>
                    (condition.IsETag
                        ? resource?.ETag is { } etag && EntityTagHeaderValue.Parse(etag)
                            .Compare(EntityTagHeaderValue.Parse(condition.Value), false)
                        : active.Contains(condition.Value)) != condition.Negated)))
                throw new WebdavException(412, "A WebDAV If condition was not satisfied.");
        }
    }

    private static void CheckHttpConditions(HttpContext context, WebdavResource? resource)
    {
        var headers = context.Request.Headers;
        if (headers.TryGetValue("If-Match", out var match))
        {
            if (!EntityTagHeaderValue.TryParseList([match.ToString()], out var tags))
                throw new WebdavException(400, "Malformed If-Match header.");
            if (resource is null || !tags.Any(t => t.Tag == "*" ||
                    resource.ETag is { } etag && EntityTagHeaderValue.Parse(etag).Compare(t, true)))
                throw new WebdavException(412, "If-Match was not satisfied.");
        }
        else if (headers.TryGetValue("If-Unmodified-Since", out var unmodified) &&
                 HeaderUtilities.TryParseDate(unmodified.ToString(), out var date) &&
                 resource is not null && resource.Modified.ToUnixTimeSeconds() > date.ToUnixTimeSeconds())
            throw new WebdavException(412, "The resource has changed.");

        if (headers.TryGetValue("If-None-Match", out var none))
        {
            if (!EntityTagHeaderValue.TryParseList([none.ToString()], out var tags))
                throw new WebdavException(400, "Malformed If-None-Match header.");
            if (resource is not null && tags.Any(t => t.Tag == "*" ||
                    resource.ETag is { } etag && EntityTagHeaderValue.Parse(etag).Compare(t, false)))
                throw new WebdavException(412, "If-None-Match was not satisfied.");
        }
    }

    private void RequireLocks(HttpContext context, string path, HashSet<string> tokens)
    {
        foreach (var group in mount.Locks.GetActiveLocks().Where(l => Covers(l, path))
                     .GroupBy(l => l.Path, comparer))
            if (!group.Any(l => tokens.Contains(l.Token) && l.Principal == WebdavPath.Principal(context.User)))
                throw new WebdavException(423, "A qualifying write-lock token is required.",
                    "lock-token-submitted", group.Key);
    }

    private bool Covers(WebdavLock item, string path) =>
        comparer.Equals(item.Path, path) || item.InfiniteDepth && WebdavPath.IsWithin(path, item.Path, comparer);

    private async Task CheckParentAsync(HttpContext context, string path, HashSet<string> tokens)
    {
        if (path == "/")
            throw new WebdavException(405, "The mount root already exists.");
        var parent = WebdavPath.Parent(path);
        await AuthorizeAsync(context, parent, WebdavOperation.Write);
        await AuthorizeAsync(context, path, WebdavOperation.Create);
        if ((await store.GetAsync(parent, context.RequestAborted))?.IsCollection != true)
            throw new WebdavException(409, "The parent collection does not exist.");
        RequireLocks(context, parent, tokens);
    }

    private async Task<List<WebdavResource>> WalkAsync(WebdavResource root, string depth, CancellationToken token,
        Func<WebdavResource, ValueTask<bool>>? include = null)
    {
        var entries = new List<WebdavResource> { root };
        for (var index = 0; index < entries.Count; index++)
        {
            var item = entries[index];
            if (!item.IsCollection || depth == "0" || depth == "1" && index > 0)
                continue;
            await foreach (var child in store.GetChildrenAsync(item.Path, token))
            {
                if (include is not null && !await include(child))
                    continue;
                if (entries.Count == mount.Options.MaxEntries)
                    throw new WebdavException(507, "The traversal limit was exceeded.");
                entries.Add(child);
            }
        }
        return entries;
    }

    private async ValueTask<bool> CanAuthorizeAsync(HttpContext context, string path, WebdavOperation operation) =>
        await context.RequestServices.GetRequiredService<IWebdavAuthorizer>().AuthorizeAsync(
            context, new WebdavAccess(store, path, operation), context.RequestAborted);

    private async ValueTask AuthorizeAsync(HttpContext context, string path, WebdavOperation operation)
    {
        if (!await CanAuthorizeAsync(context, path, operation))
            throw new WebdavException(403, "Resource access denied.");
    }

    private string RequestPath(HttpContext context)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget?.Split('?')[0] ?? "";
        RejectEncodedSeparators(raw);
        return WebdavPath.Normalize("/" + context.Request.RouteValues["path"]?.ToString());
    }

    private string ResolveHref(HttpContext context, string href)
    {
        RejectEncodedSeparators(href);
        var origin = new Uri(context.Request.GetEncodedUrl());
        if (href.StartsWith('/') && !href.StartsWith("//"))
            href = origin.GetLeftPart(UriPartial.Authority) + href;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new WebdavException(400, "A valid absolute resource URI is required.");
        if (uri.Scheme != origin.Scheme || uri.Authority != origin.Authority)
            throw new WebdavException(502, "Cross-origin destinations are not supported.");
        var path = uri.GetComponents(UriComponents.Path, UriFormat.Unescaped);
        path = "/" + path.TrimStart('/');
        var basePath = context.Request.PathBase.Value + MountPath(context);
        if (!path.StartsWith(basePath, StringComparison.OrdinalIgnoreCase) ||
            path.Length > basePath.Length && path[basePath.Length] != '/')
            throw new WebdavException(403, "The resource is outside this mount.");
        return WebdavPath.Normalize(path[basePath.Length..]);
    }

    private static void RejectEncodedSeparators(string path)
    {
        if (path.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            throw new WebdavException(400, "Encoded path separators are not supported.");
    }

    private string Href(HttpContext context, WebdavResource resource) =>
        Href(context, resource.Path) + (resource.IsCollection && resource.Path != "/" ? "/" : "");

    private string Href(HttpContext context, string path) =>
        context.Request.PathBase.ToUriComponent() +
        string.Join('/', MountPath(context).Split('/').Select(Uri.EscapeDataString)) +
        (path == "/" ? "/" : "/" + string.Join('/', path[1..].Split('/').Select(Uri.EscapeDataString)));

    private static string MountPath(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var relative = context.Request.RouteValues["path"]?.ToString() ?? "";
        return path[..(path.Length - relative.Length)].TrimEnd('/');
    }

    private static string ContentType(WebdavResource resource) =>
        resource.Content?.ContentType ??
        (ContentTypes.TryGetContentType(resource.Path, out var value) ? value : "application/octet-stream");

    private static string Depth(HttpContext context, string defaultValue, bool allowOne)
    {
        var depth = context.Request.Headers["Depth"].ToString();
        if (depth.Length == 0)
            depth = defaultValue;
        if (depth != "0" && depth != "infinity" && !(allowOne && depth == "1"))
            throw new WebdavException(400, "Invalid Depth header.");
        return depth;
    }

    private TimeSpan LockTimeout(HttpContext context)
    {
        var header = context.Request.Headers["Timeout"].ToString();
        if (header.Length == 0)
            return mount.Options.DefaultLockTimeout;
        foreach (var part in header.Split(',').Select(s => s.Trim()))
        {
            if (part == "Infinite")
                return mount.Options.MaxLockTimeout;
            if (part.StartsWith("Second-", StringComparison.Ordinal) &&
                uint.TryParse(part.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
                seconds > 0)
                return TimeSpan.FromSeconds(Math.Min(seconds, mount.Options.MaxLockTimeout.TotalSeconds));
        }
        throw new WebdavException(400, "No supported lock timeout was supplied.");
    }

    private async Task<XElement?> ReadXmlAsync(HttpContext context)
    {
        await using var buffer = new MemoryStream();
        await CopyLimitedAsync(context.Request.Body, buffer, mount.Options.MaxXmlBytes, context.RequestAborted);
        if (buffer.Length == 0)
            return null;
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) ||
            type.MediaType != "application/xml" && type.MediaType != "text/xml" &&
            !type.MediaType.ToString().EndsWith("+xml", StringComparison.OrdinalIgnoreCase))
            throw new WebdavException(415, "An XML content type is required.");
        buffer.Position = 0;
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = mount.Options.MaxXmlBytes
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.PreserveWhitespace, context.RequestAborted);
        return document.Root ?? throw new WebdavException(400, "An XML document element is required.");
    }

    private async Task<Stream> StageUploadAsync(HttpContext context)
    {
        if (context.Request.ContentLength > mount.Options.MaxUploadBytes)
            throw new WebdavException(413, "The upload limit was exceeded.");
        var file = new FileStream(Path.Combine(Path.GetTempPath(), $"webdav-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var complete = false;
        try
        {
            await CopyLimitedAsync(context.Request.Body, file, mount.Options.MaxUploadBytes, context.RequestAborted);
            file.Position = 0;
            complete = true;
            return file;
        }
        finally
        {
            if (!complete)
                await file.DisposeAsync();
        }
    }

    private static async Task CopyLimitedAsync(Stream input, Stream output, long limit, CancellationToken token)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) > 0)
        {
            total += read;
            if (total > limit)
                throw new WebdavException(413, "The request body limit was exceeded.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    private static async Task<bool> HasBodyAsync(HttpContext context)
    {
        var buffer = new byte[1];
        return await context.Request.Body.ReadAsync(buffer, context.RequestAborted) != 0;
    }

    private static XElement Propstat(IEnumerable<XElement> properties, int status, string? condition = null) =>
        new(Dav + "propstat", new XElement(Dav + "prop", properties),
            new XElement(Dav + "status", $"HTTP/1.1 {status} {ReasonPhrases.GetReasonPhrase(status)}"),
            condition is null ? null : new XElement(Dav + "error", new XElement(Dav + condition)));

    private static IResult XmlResult(XElement element, int status) =>
        Results.Content(new XDocument(element).ToString(SaveOptions.DisableFormatting),
            "application/xml; charset=utf-8", statusCode: status);

    private IResult Multistatus(HttpContext context, IEnumerable<(string Path, int Status)> failures) =>
        XmlResult(new XElement(Dav + "multistatus", failures
            .GroupBy(failure => failure.Path, comparer)
            .Select(group => group.OrderBy(failure => failure.Status == 403 ? 0 : 1).First())
            .Select(failure =>
            new XElement(Dav + "response",
                new XElement(Dav + "href", Href(context, failure.Path)),
                new XElement(Dav + "status",
                    $"HTTP/1.1 {failure.Status} {ReasonPhrases.GetReasonPhrase(failure.Status)}")))), 207);

    private static Task WriteErrorAsync(HttpContext context, int status, string? condition = null, string? href = null)
    {
        var allow = context.Response.Headers.Allow;
        context.Response.Clear();
        if (status == 405 && allow.Count > 0)
            context.Response.Headers.Allow = allow;
        return XmlResult(new XElement(Dav + "error",
            condition is null ? null : new XElement(Dav + condition,
                href is null ? null : new XElement(Dav + "href", href))), status).ExecuteAsync(context);
    }

    private static void LogRecursiveFailure(HttpContext context, Exception exception) =>
        context.RequestServices.GetRequiredService<ILogger<WebdavEngine>>()
            .LogError(exception, "Recursive WebDAV operation failed. Trace {TraceId}", context.TraceIdentifier);

    private static int StorageFailureStatus(Exception exception) => exception switch
    {
        WebdavException dav => dav.StatusCode,
        UnauthorizedAccessException => 403,
        PathTooLongException => 414,
        FileNotFoundException => 404,
        DirectoryNotFoundException => 409,
        IOException when (exception.HResult & 0xFFFF) is 39 or 112 => 507,
        _ => 500
    };
}
