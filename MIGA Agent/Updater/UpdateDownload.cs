using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    public sealed record UpdateDownloadProgress(long Received, long Total, string? Message = null);

    public sealed record DownloadedPackage(string Path, string Kind, string Version, long Size, string Sha256)
    {
        public UpdateDeliverySource DownloadedFrom { get; init; }
        internal UpdateCandidate? Authorization { get; init; }
    }

    /// <summary>
    /// Resolves and validates a package that a previous attempt already downloaded. This is
    /// the single set of cache rules for the confirmation text and for the downloader itself:
    /// the file belongs to the current candidate (product version and artifact kind), exists,
    /// has the signed size and its SHA-256 equals the signed hash. Only the hash is expensive,
    /// so the UI first checks existence and size and hashes off the UI thread.
    /// </summary>
    public static class UpdatePackageCache
    {
        /// <summary>Consent covered installing the cached package only and the cache is gone.</summary>
        public const string LostWireCode = "UPD_CACHE_LOST";

        public static string TargetPath(UpdateCandidate candidate, UpdateOptions options)
        {
            var extension = candidate.Artifact.Kind == "msp" ? "msp" : "msi";
            var staging = Path.Combine(options.UpdatesRoot, SafeSegment(candidate.Windows.ProductVersion));
            var fileName = $"MIGA-{SafeSegment(candidate.Windows.ProductVersion)}-x64.{extension}";
            return Path.Combine(staging, fileName);
        }

        /// <summary>Cheap metadata-only pre-check: a candidate file with the signed size exists.</summary>
        public static bool HasExpectedFileSize(UpdateCandidate candidate, UpdateOptions options)
        {
            try
            {
                var target = TargetPath(candidate, options);
                return File.Exists(target) && new FileInfo(target).Length == candidate.Artifact.Size;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                return false;
            }
        }

        public static bool IsUsable(string target, UpdateCandidate candidate)
        {
            try
            {
                return File.Exists(target) &&
                       new FileInfo(target).Length == candidate.Artifact.Size &&
                       string.Equals(InstalledRelease.HashFile(target), candidate.Artifact.Sha256, StringComparison.Ordinal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                return false;
            }
        }

        public static bool IsUsable(UpdateCandidate candidate, UpdateOptions options) =>
            IsUsable(TargetPath(candidate, options), candidate);

        public static Task<bool> IsUsableAsync(UpdateCandidate candidate, UpdateOptions options,
            CancellationToken cancellationToken = default) =>
            IsUsableAsyncOverride is { } seam
                ? seam(candidate, options, cancellationToken)
                : Task.Run(() => IsUsable(candidate, options), cancellationToken);

        /// <summary>
        /// Test seam: holds the off-thread cache hash at a known point (MIGA-22 lifecycle
        /// regressions). Production code leaves it null and uses the real <see cref="IsUsable"/>.
        /// </summary>
        internal static Func<UpdateCandidate, UpdateOptions, CancellationToken, Task<bool>>? IsUsableAsyncOverride { get; set; }

        private static string SafeSegment(string value)
        {
            var chars = value.Select(character =>
                char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '_').ToArray();
            return new string(chars);
        }
    }

    /// <summary>
    /// HTTPS-only transport: no redirects, no proxy, TLS 1.2+, host allowlist and
    /// a hard response size limit (ARCH-A-SECURITY В§6.1).
    /// </summary>
    public static class UpdateHttp
    {
        public static HttpClient CreateClient(UpdateOptions options, HttpMessageHandler? handler = null)
        {
            if (handler == null)
            {
                var sockets = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    AutomaticDecompression = DecompressionMethods.None,
                    ConnectTimeout = options.FetchTimeout,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
                };
                sockets.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                handler = sockets;
            }
            var client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = options.MaxManifestBytes
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MIGA-Updater/1");
            return client;
        }

        /// <summary>Transport-shape validation only (origin equality is a verifier responsibility).</summary>
        public static void ValidateShape(Uri uri, UpdateOptions options, bool artifact)
        {
            var failureText = artifact ? UpdateTexts.Authenticity : UpdateTexts.Network;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new UpdateFailure("UPD_TLS", UpdateTexts.Tls, "only https is allowed");
            if (uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                throw new UpdateFailure("UPD_URL", failureText, "userinfo/fragment are not allowed");
            if (!options.AllowNonStandardHttpsPort && uri.Port != 443)
                throw new UpdateFailure("UPD_URL", failureText, $"port {uri.Port} is not 443");
        }

        public static void Validate(Uri uri, UpdateOptions options, string sourceOrigin, bool artifact)
        {
            var failureText = artifact ? UpdateTexts.Authenticity : UpdateTexts.Network;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new UpdateFailure("UPD_TLS", UpdateTexts.Tls, "only https is allowed");
            if (uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                throw new UpdateFailure("UPD_URL", failureText, "userinfo/fragment are not allowed");
            // D1: the transport host is the configured source origin; trust comes from the signature.
            if (!UpdateOrigin.SameOrigin(uri.ToString(), sourceOrigin))
                throw new UpdateFailure("UPD_URL", failureText,
                    $"host '{uri.Host}' is not the configured update source origin");
            if (!options.AllowNonStandardHttpsPort && uri.Port != 443)
                throw new UpdateFailure("UPD_URL", failureText, $"port {uri.Port} is not 443");
        }

        public static UpdateFailure Map(Exception error, string fallbackCode, string fallbackText)
        {
            if (error is UpdateFailure failure) return failure;
            if (error is HttpRequestException { InnerException: AuthenticationException } http)
                return new UpdateFailure("UPD_TLS", UpdateTexts.Tls, http.Message, error);
            if (error is HttpRequestException request)
                return new UpdateFailure("UPD_SOURCE_UNREACHABLE", UpdateTexts.SourceUnreachable,
                    request.Message, error);
            if (error is SocketException socket)
                return new UpdateFailure("UPD_SOURCE_UNREACHABLE", UpdateTexts.SourceUnreachable,
                    socket.Message, error);
            if (error is IOException io)
                return new UpdateFailure(fallbackCode, fallbackText, io.Message, error);
            if (error is TaskCanceledException timeout)
                return new UpdateFailure("UPD_SOURCE_UNREACHABLE", UpdateTexts.SourceUnreachable,
                    "the request timed out", timeout);
            return new UpdateFailure(fallbackCode, fallbackText, error.Message, error);
        }
    }

    public sealed class ManifestFetcher
    {
        private readonly UpdateOptions options;
        private readonly HttpClient client;
        private readonly bool ownsClient;

        public ManifestFetcher(UpdateOptions options, HttpClient? client = null)
        {
            this.options = options;
            ownsClient = client == null;
            this.client = client ?? UpdateHttp.CreateClient(options);
        }

        public async Task<byte[]> FetchAsync(Uri manifestUri, string sourceOrigin, CancellationToken cancellationToken)
        {
            var uri = manifestUri;
            UpdateHttp.Validate(uri, options, sourceOrigin, artifact: false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.FetchTimeout);
            try
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                using var closeOnCancel = timeout.Token.Register(response.Dispose);
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new UpdateFailure("UPD_URL", UpdateTexts.SourceRedirect,
                        $"redirect {(int)response.StatusCode} is not followed");
                // D10: 404/410 is "no update data at this address", not "no internet".
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    throw new UpdateFailure("UPD_NO_MANIFEST", UpdateTexts.NoManifest,
                        $"manifest HTTP {(int)response.StatusCode}");
                if (!response.IsSuccessStatusCode)
                    throw new UpdateFailure("UPD_SOURCE_UNREACHABLE",
                        response.StatusCode == HttpStatusCode.ServiceUnavailable ? UpdateTexts.SourceBusy : UpdateTexts.SourceUnreachable,
                        $"manifest HTTP {(int)response.StatusCode}", httpStatus: (int)response.StatusCode);
                if (response.Content.Headers.ContentLength is { } length && length > options.MaxManifestBytes)
                    throw new UpdateFailure("UPD_ENVELOPE", UpdateTexts.Authenticity,
                        $"manifest content-length {length} exceeds {options.MaxManifestBytes}");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                while (true)
                {
                    var read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (buffer.Length + read > options.MaxManifestBytes)
                        throw new UpdateFailure("UPD_ENVELOPE", UpdateTexts.Authenticity,
                            $"manifest exceeds {options.MaxManifestBytes} bytes");
                    buffer.Write(chunk, 0, read);
                }
                if (buffer.Length == 0)
                    throw new UpdateFailure("UPD_NO_MANIFEST", UpdateTexts.NoManifest, "manifest is empty");
                return buffer.ToArray();
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                throw new UpdateFailure("UPD_SOURCE_UNREACHABLE", UpdateTexts.SourceUnreachable,
                    "manifest request timed out");
            }
            catch (Exception error) when (error is not UpdateFailure and not OperationCanceledException)
            {
                throw UpdateHttp.Map(error, "UPD_SOURCE_UNREACHABLE", UpdateTexts.SourceUnreachable);
            }
        }

        public void Dispose()
        {
            if (ownsClient) client.Dispose();
        }
    }

    public sealed class PackageDownloader
    {
        private readonly UpdateOptions options;
        private readonly HttpClient client;
        private readonly bool ownsClient;

        public PackageDownloader(UpdateOptions options, HttpClient? client = null)
        {
            this.options = options;
            ownsClient = client == null;
            this.client = client ?? UpdateHttp.CreateClient(options);
        }

        public async Task<DownloadedPackage> DownloadAsync(UpdateCandidate candidate, IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken, bool allowNetworkDownload = true)
        {
            using var lease = await PackageMaintenance.AcquireAsync(options, cancellationToken).ConfigureAwait(false);
            return await DownloadLockedAsync(candidate, progress, cancellationToken, allowNetworkDownload).ConfigureAwait(false);
        }

        internal async Task<DownloadedPackage> DownloadLockedAsync(UpdateCandidate candidate,
            IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken, bool allowNetworkDownload,
            Func<CancellationToken, Task<HttpResponseMessage>>? openPackage = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = new Uri(candidate.Artifact.Url);
            // The same-origin rule was already enforced by the verifier against the manifest
            // origin; here only the transport shape (https/443/no userinfo/fragment) is checked.
            UpdateHttp.ValidateShape(uri, options, artifact: true);
            var target = UpdatePackageCache.TargetPath(candidate, options);
            var staging = Path.GetDirectoryName(target)!;
            try
            {
                FileUpdateStateStore.TrustedDirectory.EnsurePathShape(staging);
                Directory.CreateDirectory(staging);
                PackageMaintenance.RejectLink(target);
                PackageMaintenance.RejectLink(target + ".partial");
                if (options.HardenDownloadStaging)
                    FileUpdateStateStore.TrustedDirectory.Ensure(staging);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed,
                    "cannot prepare download directory: " + error.Message, error);
            }
            var partial = target + ".partial";

            if (await UpdatePackageCache.IsUsableAsync(candidate, options, cancellationToken).ConfigureAwait(false))
            {
                await PackageMaintenance.PublishAsync(options, target, candidate, false, cancellationToken).ConfigureAwait(false);
                // Verified package from a previous attempt (cancel/busy/failed) is reused:
                // no HTTP request, so «Повторить обновление» does not download again.
                UpdateLog.Info($"package cache hit: {target} size={candidate.Artifact.Size} " +
                               $"sha256={candidate.Artifact.Sha256} (no download)");
                return new DownloadedPackage(target, candidate.Artifact.Kind, candidate.Windows.ProductVersion,
                    candidate.Artifact.Size, candidate.Artifact.Sha256)
                {
                    DownloadedFrom = PackageOrigin.Read(target, candidate.Artifact.Sha256)
                };
            }
            if (!allowNetworkDownload)
            {
                // The user agreed to install the cached package only. A lost or changed cache
                // needs a new explicit consent for downloading; never silently fetch the file.
                throw new UpdateFailure(UpdatePackageCache.LostWireCode, UpdateTexts.PackageCacheLost,
                    "cached package is no longer usable and this consent covered installation only");
            }

            var created = false;
            try
            {
                PackageMaintenance.RemovePartial(partial);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                using var response = openPackage == null
                    ? await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false)
                    : await openPackage(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                using var closeOnCancel = timeout.Token.Register(response.Dispose);
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new UpdateFailure("UPD_TLS", UpdateTexts.Tls,
                        $"redirect {(int)response.StatusCode} is not followed");
                if (!response.IsSuccessStatusCode)
                    throw new UpdateFailure("UPD_FETCH", UpdateTexts.Network,
                        $"package HTTP {(int)response.StatusCode}");
                var total = response.Content.Headers.ContentLength ?? candidate.Artifact.Size;
                if (openPackage != null && response.Content.Headers.ContentLength is { } length &&
                    length != candidate.Artifact.Size)
                    throw new UpdateFailure("UPD_SIZE", UpdateTexts.Corrupt, "GitHub asset length differs from signed size");
                if (total > options.MaxPackageBytes)
                    throw new UpdateFailure("UPD_SIZE", UpdateTexts.Corrupt,
                        $"package content-length {total} exceeds {options.MaxPackageBytes}");

                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long received = 0;
                var lastReport = 0L;
                await using (var output = OpenPartial(partial))
                {
                    created = true;
                    while (true)
                    {
                        int read;
                        try
                        {
                            read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                        }
                        catch (Exception error) when (openPackage != null && GitHubUpdates.IsTlsFailure(error))
                        {
                            throw new UpdateFailure("UPD_TLS", UpdateTexts.Tls, "GitHub package TLS failure", error);
                        }
                        catch (Exception error) when (openPackage != null && received < candidate.Artifact.Size &&
                            !cancellationToken.IsCancellationRequested &&
                            (GitHubUpdates.IsTransferInterrupted(error) ||
                             error is OperationCanceledException { InnerException: TimeoutException } ||
                             (timeout.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException)))
                        {
                            throw GitHubUpdates.AssetUnavailable("connection interrupted during package download");
                        }
                        catch (Exception error) when (error is IOException or HttpRequestException or SocketException)
                        {
                            timeout.Token.ThrowIfCancellationRequested();
                            throw UpdateHttp.Map(error, "UPD_FETCH", UpdateTexts.Network);
                        }
                        if (read == 0) break;
                        received += read;
                        if (received > candidate.Artifact.Size || received > options.MaxPackageBytes)
                            throw new UpdateFailure("UPD_SIZE", UpdateTexts.Corrupt,
                                $"package exceeds {options.MaxPackageBytes} bytes");
                        hash.AppendData(buffer, 0, read);
                        try
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed,
                                "cannot write the package file: " + error.Message, error);
                        }
                        if (progress != null && received - lastReport >= 256 * 1024)
                        {
                            lastReport = received;
                            progress.Report(new UpdateDownloadProgress(received, total));
                        }
                    }
                    try
                    {
                        await output.FlushAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed,
                            "cannot flush the package file: " + error.Message, error);
                    }
                }
                // The FileStream is closed here. Only now may the verified file be moved:
                // an open FileShare.None handle would make File.Move fail on Windows.
                var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                progress?.Report(new UpdateDownloadProgress(received, total));
                // An explicit incorrect Content-Length was already rejected above.
                if (openPackage != null && received < candidate.Artifact.Size)
                    throw GitHubUpdates.AssetUnavailable("incomplete package response");
                if (received != candidate.Artifact.Size)
                    throw new UpdateFailure("UPD_SIZE", UpdateTexts.Corrupt,
                        $"downloaded {received} bytes, manifest expects {candidate.Artifact.Size}");
                if (!string.Equals(digest, candidate.Artifact.Sha256, StringComparison.Ordinal))
                    throw new UpdateFailure("UPD_HASH", UpdateTexts.Corrupt,
                        $"downloaded sha256 {digest} differs from manifest");
                try
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    PackageOrigin.Clear(target);
                    await PackageMaintenance.PublishAsync(options, target, candidate, true, timeout.Token).ConfigureAwait(false);
                    created = false;
                    PackageOrigin.Record(target, digest, openPackage == null ? UpdateDeliverySource.Site : UpdateDeliverySource.GitHub);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed,
                        "cannot publish the verified package: " + error.Message, error);
                }
                if (!File.Exists(target))
                    throw new UpdateFailure("UPD_HASH", UpdateTexts.DefenderRemoved, "the package disappeared after verification");
                return new DownloadedPackage(target, candidate.Artifact.Kind, candidate.Windows.ProductVersion,
                    received, digest)
                {
                    DownloadedFrom = openPackage == null ? UpdateDeliverySource.Site : UpdateDeliverySource.GitHub
                };
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                if (created) Delete(partial);
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (created) Delete(partial);
                throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed,
                    "local package file operation failed: " + error.Message, error);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (created)
                {
                    if (error is UpdateFailure { WireCode: "UPD_GITHUB_ASSET_UNAVAILABLE" })
                        File.Delete(partial);
                    else Delete(partial);
                }
                var mapped = UpdateHttp.Map(error, "UPD_FETCH", UpdateTexts.Network);
                if (mapped.WireCode == "UPD_HASH") throw new UpdateFailure("UPD_HASH", UpdateTexts.DefenderRemoved,
                    mapped.Message, mapped);
                throw mapped;
            }
            catch (OperationCanceledException)
            {
                if (created) Delete(partial);
                throw new UpdateFailure("UPD_FETCH", UpdateTexts.Network, "package download timed out");
            }
        }

        public void Dispose()
        {
            if (ownsClient) client.Dispose();
        }

        private static FileStream OpenPartial(string path)
        {
            try
            {
                return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    128 * 1024, FileOptions.SequentialScan);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new UpdateFailure("UPD_FILE", UpdateTexts.FileWriteFailed,
                    "cannot create the package file: " + error.Message, error);
            }
        }

        private static void Delete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { UpdateLog.Warn(error.Message); }
        }
    }
}
