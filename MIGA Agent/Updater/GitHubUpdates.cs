using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MIGA_Agent.Updater;

public enum UpdateDeliverySource { Unknown, Site, GitHub }

internal sealed record GitHubRelease(long Id, IReadOnlyDictionary<string, GitHubAsset> Assets);
internal sealed record GitHubAsset(long ReleaseId, long Id, string Name, Uri Download);
internal sealed record GitHubManifest(GitHubRelease Release, byte[] Envelope);
internal sealed record GitHubCatalog(List<GitHubManifest> Manifests, bool WindowLimited, bool ManifestMissing, bool PageUnavailable);

/// <summary>Only public release manifests and their named assets in the built-in repository.</summary>
internal sealed class GitHubUpdates : IDisposable
{
    internal const string Repository = "Nspection/miga";
    private const string Api = "https://api.github.com/repos/" + Repository + "/releases";
    private const string Web = "https://github.com/" + Repository + "/releases";
    private const int PageSize = 20;
    private const int MaxPages = 2;
    private const int MaxCandidates = 3;
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private static readonly Regex IdentitySegment = new(@"\A[A-Za-z0-9][A-Za-z0-9._+~-]{0,179}\z");
    // Match the original URL so URI normalization cannot hide a different path or empty user info.
    private static readonly Regex ReleaseAssetRedirect = new(
        @"\A(?i:https://(?:release-assets|objects)\.githubusercontent\.com)(?::0*443)?" +
        @"/github-production-release-asset(?:-[a-z0-9]+)?/[0-9]+/" +
        @"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}(?:\?[^#]*)?\z",
        RegexOptions.CultureInvariant);
    private readonly HttpClient client;
    private readonly UpdateOptions options;

    internal GitHubUpdates(UpdateOptions options, HttpMessageHandler? handler)
    {
        this.options = options;
        client = handler == null
            ? new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ConnectTimeout = options.FetchTimeout,
                SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }
            })
            : new HttpClient(handler);
        client.Timeout = Timeout.InfiniteTimeSpan;
    }

    internal async Task<GitHubCatalog> FetchCatalogAsync(CancellationToken token)
    {
        var releases = new List<(GitHubRelease Release, GitHubAsset Asset)>();
        var releaseIds = new HashSet<long>();
        var releaseTags = new HashSet<string>(StringComparer.Ordinal);
        var windowLimited = false;
        var manifestMissing = false;
        var pageUnavailable = false;
        var candidates = 0;
        for (var page = 1; page <= MaxPages; page++)
        {
            using var request = CreateCatalogRequest(token);
            int releaseCount;
            try
            {
                using var document = await FetchPageAsync(page, request.Token, token).ConfigureAwait(false);
                releaseCount = document.RootElement.GetArrayLength();
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (ReadReleaseFlag(item, "draft") || ReadReleaseFlag(item, "prerelease") != (options.Channel == "qa")) continue;
                    if (++candidates > MaxCandidates)
                    {
                        windowLimited = true;
                        break;
                    }
                    var release = ParseRelease(item, releaseIds, releaseTags);
                    var asset = FindAsset(release, "manifest.json");
                    if (asset == null) { manifestMissing = true; continue; }
                    releases.Add((release, asset));
                }
            }
            catch (Exception error) when (IsCatalogTransportFailure(error, request.Token, token))
            {
                if (page == 1) throw Unavailable(CatalogRequestFailure("releases", page, error, request.Token));
                UpdateLog.Warn(CatalogRequestFailure("releases", page, error, request.Token));
                pageUnavailable = true;
                break;
            }

            if (candidates > MaxCandidates || releaseCount < PageSize) break;
            if (page == MaxPages) windowLimited = true;
        }

        // These are small manifests from one source. Fetch the entire bounded
        // window under one deadline without serial network round trips.
        var downloaded = await Task.WhenAll(releases.Select(item =>
            FetchManifestAsync(item.Release, item.Asset, token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return new GitHubCatalog(downloaded.OfType<GitHubManifest>().ToList(),
            windowLimited, manifestMissing || downloaded.Any(item => item == null), pageUnavailable);
    }

    private static bool ReadReleaseFlag(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Unavailable("invalid release status fields");
        return flag.GetBoolean();
    }

    private CancellationTokenSource CreateCatalogRequest(CancellationToken token)
    {
        var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        // The pages are serial and the manifest bodies run in parallel. Leave room
        // inside the shared deadline for the remaining requests after a timeout.
        request.CancelAfter(TimeSpan.FromTicks(Math.Max(1, options.FetchTimeout.Ticks / (MaxPages + 2))));
        return request;
    }

    private async Task<JsonDocument> FetchPageAsync(int page, CancellationToken token, CancellationToken caller)
    {
        using var response = await SendAsync(new Uri($"{Api}?per_page={PageSize}&page={page}"),
            api: true, token, caller).ConfigureAwait(false);
        EnsureStatus(response, package: false, catalog: true);
        var document = JsonDocument.Parse(await ReadBoundedAsync(response, MaxPageBytes, token).ConfigureAwait(false));
        if (document.RootElement.ValueKind == JsonValueKind.Array &&
            document.RootElement.GetArrayLength() <= PageSize)
            return document;
        document.Dispose();
        throw Unavailable("invalid release list shape");
    }

    private static bool IsCatalogTransportFailure(Exception error, CancellationToken request, CancellationToken catalog) =>
        !catalog.IsCancellationRequested &&
        (error is UpdateFailure { WireCode: "UPD_GITHUB_UNAVAILABLE" } or IOException or JsonException ||
         (request.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException));

    private static string CatalogRequestFailure(string kind, long id, Exception error, CancellationToken request) =>
        $"GitHub {kind} {id} unavailable: " +
        (request.IsCancellationRequested ? "timeout" : error is UpdateFailure ? error.Message : error.GetType().Name);

    private async Task<GitHubManifest?> FetchManifestAsync(GitHubRelease release, GitHubAsset asset, CancellationToken token)
    {
        using var request = CreateCatalogRequest(token);
        try
        {
            using var response = await OpenAssetAsync(asset, request.Token, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            EnsureStatus(response, package: false, catalog: false);
            byte[] bytes = await ReadBoundedAsync(response, options.MaxManifestBytes, request.Token).ConfigureAwait(false);
            return bytes.Length == 0 ? null : new GitHubManifest(release, bytes);
        }
        catch (Exception error) when (IsCatalogTransportFailure(error, request.Token, token))
        {
            UpdateLog.Warn(CatalogRequestFailure("manifest", release.Id, error, request.Token));
            return null;
        }
    }

    private static GitHubRelease ParseRelease(JsonElement item, HashSet<long> releaseIds, HashSet<string> releaseTags)
    {
        var id = ReadIdentityId(item);
        var tag = ReadIdentityString(item, "tag_name");
        if (!IdentitySegment.IsMatch(tag) || ReadIdentityString(item, "url") != $"{Api}/{id}" ||
            ReadIdentityString(item, "html_url") != $"{Web}/tag/{tag}" ||
            !releaseIds.Add(id) || !releaseTags.Add(tag))
            throw Invalid("invalid or repeated release identity");

        if (!item.TryGetProperty("assets", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw Unavailable("invalid release asset list shape");
        var assetIds = new HashSet<long>();
        var assets = new Dictionary<string, GitHubAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.EnumerateArray())
        {
            var assetId = ReadIdentityId(entry);
            var name = ReadIdentityString(entry, "name");
            var expected = $"{Web}/download/{tag}/{name}";
            if (!IdentitySegment.IsMatch(name) || ReadIdentityString(entry, "url") != $"{Api}/assets/{assetId}" ||
                ReadIdentityString(entry, "browser_download_url") != expected ||
                !assetIds.Add(assetId) || !assets.TryAdd(name, new GitHubAsset(id, assetId, name, new Uri(expected))))
                throw Invalid("invalid or ambiguous release asset identity");
        }
        return new GitHubRelease(id, assets);
    }

    private static long ReadIdentityId(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var id) || id <= 0)
            throw Invalid("invalid identity field: id");
        return id;
    }

    private static string ReadIdentityString(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw Invalid("invalid identity field: " + name);
        try { return value.GetString()!; }
        catch (InvalidOperationException) { throw Invalid("invalid identity field: " + name); }
    }

    internal static GitHubAsset? FindAsset(GitHubRelease release, string name)
    {
        if (!release.Assets.TryGetValue(name, out var asset)) return null;
        if (asset.Name != name) throw Invalid("ambiguous release asset name");
        return asset;
    }

    internal async Task<HttpResponseMessage> OpenPackageAsync(GitHubAsset asset, long signedSize,
        CancellationToken caller, CancellationToken download)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(download);
        timeout.CancelAfter(options.FetchTimeout);
        HttpResponseMessage response;
        try
        {
            response = await OpenAssetAsync(asset, timeout.Token, caller, package: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!caller.IsCancellationRequested &&
            (timeout.IsCancellationRequested || error.InnerException is TimeoutException))
        {
            throw AssetUnavailable("package response timed out");
        }
        try
        {
            EnsureStatus(response, package: true, catalog: false);
            if (response.Content.Headers.ContentLength is { } length && length != signedSize)
                throw new UpdateFailure("UPD_SIZE", UpdateTexts.Corrupt, "GitHub asset length differs from signed size");
            caller.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) throw AssetUnavailable("package response timed out");
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private async Task<HttpResponseMessage> OpenAssetAsync(GitHubAsset asset, CancellationToken token,
        CancellationToken caller, bool package = false)
    {
        var uri = asset.Download;
        for (var step = 0; step <= 2; step++)
        {
            var response = await SendAsync(uri, api: false, token, caller, package).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
            using (response)
            {
                if (step == 2 || response.Headers.Location is not { IsAbsoluteUri: true } next ||
                    next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com") ||
                    !ReleaseAssetRedirect.IsMatch(next.OriginalString))
                    throw Invalid("unapproved release asset redirect");
                uri = next;
            }
        }
        throw Invalid("too many release redirects");
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, bool api, CancellationToken token,
        CancellationToken caller, bool package = false)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (api)
        {
            request.Headers.UserAgent.ParseAdd("MIGA-Update");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        }
        UpdateLog.Info($"GitHub update request destination={uri.Host} kind={(api ? "releases" : package ? "package" : "manifest")}");
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            // A timeout cannot erase a received redirect, HTTP error or size mismatch.
            if (!caller.IsCancellationRequested) return response;
            response.Dispose();
            throw new OperationCanceledException(caller);
        }
        catch (Exception) when (caller.IsCancellationRequested)
        {
            throw new OperationCanceledException(caller);
        }
        catch (Exception error) when (IsTlsFailure(error))
        {
            throw new UpdateFailure("UPD_TLS", UpdateTexts.Tls, "GitHub TLS verification failed");
        }
        catch (HttpRequestException error) when (package && IsTransferInterrupted(error))
        {
            throw AssetUnavailable("connection interrupted");
        }
        catch (HttpRequestException error)
        {
            throw Unavailable(error.HttpRequestError.ToString());
        }
    }

    private static void EnsureStatus(HttpResponseMessage response, bool package, bool catalog)
    {
        if (response.StatusCode == HttpStatusCode.OK) return;
        var reason = $"HTTP {(int)response.StatusCode}";
        if (package && (int)response.StatusCode is 404 or 408 or 410 or 429 or 500 or 502 or 503 or 504)
            throw AssetUnavailable(reason);
        if ((int)response.StatusCode is >= 300 and < 400) throw Invalid("unexpected redirect");
        if (package) throw new UpdateFailure("UPD_FETCH", UpdateTexts.Network, "GitHub package " + reason);
        throw Unavailable((catalog ? "releases " : "manifest ") + reason);
    }

    internal static bool IsTlsFailure(Exception error)
    {
        // HttpClient can wrap a transport failure in cancellation when its token expires concurrently.
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
            if (cause is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                return true;
        return false;
    }

    internal static bool IsTransferInterrupted(Exception error) =>
        error is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError } ||
        error is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError } ||
        error is IOException { InnerException: System.Net.Sockets.SocketException } ||
        error is System.Net.Sockets.SocketException;

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, long limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit) throw Invalid("response exceeds size limit");
        using var closeOnCancel = token.Register(response.Dispose);
        await using var stream = await response.Content.ReadAsStreamAsync(token).WaitAsync(token).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token).AsTask().WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (count == 0) return data.ToArray();
            if (data.Length + count > limit) throw Invalid("response exceeds size limit");
            data.Write(buffer, 0, count);
        }
    }

    internal static UpdateFailure Unavailable(string reason) =>
        new("UPD_GITHUB_UNAVAILABLE", "GitHub недоступен.", reason);

    internal static UpdateFailure AssetUnavailable(string reason) =>
        new("UPD_GITHUB_ASSET_UNAVAILABLE", "Файл недоступен на GitHub.", reason);

    private static UpdateFailure Invalid(string reason) => new("UPD_URL", UpdateTexts.Authenticity, "GitHub: " + reason);

    public void Dispose() => client.Dispose();
}
