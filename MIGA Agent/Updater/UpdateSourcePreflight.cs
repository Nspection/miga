using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    public enum SourcePreflightStatus
    {
        Waiting,
        Running,
        Done,
        Failed,
        Skipped
    }

    public sealed record SourcePreflightStep(string Title, SourcePreflightStatus Status, string? Detail = null)
    {
        public string StatusText => Status switch
        {
            SourcePreflightStatus.Running => UpdateTexts.PreflightRunning,
            SourcePreflightStatus.Done => UpdateTexts.PreflightDone,
            SourcePreflightStatus.Failed => UpdateTexts.PreflightFailedStatus,
            SourcePreflightStatus.Skipped => UpdateTexts.PreflightSkipped,
            _ => UpdateTexts.PreflightWaiting
        };

        public string AutomationName => $"{Title}: {StatusText}";
    }

    public sealed record SourcePreflightResult(
        bool Success,
        IReadOnlyList<SourcePreflightStep> Steps,
        string? ErrorText,
        bool Retryable)
    {
        public static SourcePreflightResult Failed(IReadOnlyList<SourcePreflightStep> steps, string error,
            bool retryable) => new(false, steps, error, retryable);
    }

    /// <summary>
    /// Five mandatory preflight steps of the «Изменить источник» dialog (04-UX §3.3, §3.6):
    /// 1 HTTPS/TLS, 2 manifest at the fixed v2 path, 3 signature, 4 channel/time/sequence,
    /// 5 platform artifact HEAD request. Nothing is downloaded and nothing is saved here; the
    /// caller saves the source only after a fully successful preflight.
    /// </summary>
    public sealed class UpdateSourcePreflight
    {
        public const int StepCount = 5;
        private readonly UpdateOptions options;
        private readonly UpdateVerifier verifier;
        private readonly HttpClient client;

        public UpdateSourcePreflight(UpdateOptions options, UpdateVerifier verifier, HttpClient? client = null)
        {
            this.options = options;
            this.verifier = verifier;
            client = client ?? UpdateHttp.CreateClient(options);
            this.client = client;
        }

        public static IReadOnlyList<SourcePreflightStep> InitialSteps() => new[]
        {
            new SourcePreflightStep(UpdateTexts.PreflightTlsStep, SourcePreflightStatus.Waiting),
            new SourcePreflightStep(UpdateTexts.PreflightManifestStep, SourcePreflightStatus.Waiting),
            new SourcePreflightStep(UpdateTexts.PreflightSignatureStep, SourcePreflightStatus.Waiting),
            new SourcePreflightStep(UpdateTexts.PreflightWindowStep, SourcePreflightStatus.Waiting),
            new SourcePreflightStep(UpdateTexts.PreflightArtifactStep, SourcePreflightStatus.Waiting)
        };

        public async Task<SourcePreflightResult> CheckAsync(string origin, string channel,
            IProgress<IReadOnlyList<SourcePreflightStep>>? progress, CancellationToken cancellationToken)
        {
            var steps = InitialSteps().ToList();
            void Report() => progress?.Report(steps.ToArray());
            void Set(int index, SourcePreflightStatus status, string? detail = null)
            {
                steps[index] = steps[index] with { Status = status, Detail = detail };
                Report();
            }
            void SkipFrom(int index)
            {
                for (var i = index; i < steps.Count; i++) steps[i] = steps[i] with { Status = SourcePreflightStatus.Skipped };
                Report();
            }

            if (!UpdateOrigin.TryNormalize(origin, out var normalized, out var originError))
                return SourcePreflightResult.Failed(steps, originError, retryable: false);
            var manifestUri = new Uri(new Uri(normalized), $"/update/{channel}/v2/manifest.json");

            byte[] manifest;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(options.FetchTimeout);
                // Step 1: DNS/TCP/TLS to the site, no redirects.
                Set(0, SourcePreflightStatus.Running);
                HttpResponseMessage response;
                try
                {
                    response = await client
                        .GetAsync(manifestUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Set(0, SourcePreflightStatus.Failed, UpdateTexts.PreflightUnreachable);
                    SkipFrom(1);
                    return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightUnreachable, retryable: true);
                }
                catch (Exception error) when (error is HttpRequestException or System.IO.IOException)
                {
                    var tls = error is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException };
                    var text = tls ? UpdateTexts.PreflightTls : UpdateTexts.PreflightUnreachable;
                    Set(0, SourcePreflightStatus.Failed, text);
                    SkipFrom(1);
                    return SourcePreflightResult.Failed(steps, text, retryable: true);
                }

                using (response)
                {
                    if ((int)response.StatusCode is >= 300 and < 400)
                    {
                        Set(0, SourcePreflightStatus.Failed, UpdateTexts.PreflightRedirect);
                        SkipFrom(1);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightRedirect, retryable: false);
                    }
                    Set(0, SourcePreflightStatus.Done);

                    // Step 2: the fixed manifest path must return a bounded JSON envelope.
                    Set(1, SourcePreflightStatus.Running);
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    {
                        Set(1, SourcePreflightStatus.Failed, UpdateTexts.PreflightNoManifest);
                        SkipFrom(2);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightNoManifest, retryable: true);
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        var message = response.StatusCode == HttpStatusCode.ServiceUnavailable
                            ? UpdateTexts.SourceBusy : UpdateTexts.PreflightUnreachable;
                        Set(1, SourcePreflightStatus.Failed, message);
                        SkipFrom(2);
                        return SourcePreflightResult.Failed(steps, message, retryable: true);
                    }
                    try
                    {
                        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
                            .ConfigureAwait(false);
                        using var buffer = new System.IO.MemoryStream();
                        var chunk = new byte[8192];
                        while (true)
                        {
                            var read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                            if (read == 0) break;
                            if (buffer.Length + read > options.MaxManifestBytes)
                            {
                                Set(1, SourcePreflightStatus.Failed, UpdateTexts.PreflightBadManifest);
                                SkipFrom(2);
                                return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightBadManifest,
                                    retryable: true);
                            }
                            buffer.Write(chunk, 0, read);
                        }
                        manifest = buffer.ToArray();
                    }
                    catch (Exception error) when (error is System.IO.IOException or HttpRequestException)
                    {
                        Set(1, SourcePreflightStatus.Failed, UpdateTexts.PreflightUnreachable);
                        SkipFrom(2);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightUnreachable, retryable: true);
                    }
                    if (manifest.Length == 0)
                    {
                        Set(1, SourcePreflightStatus.Failed, UpdateTexts.PreflightNoManifest);
                        SkipFrom(2);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightNoManifest, retryable: true);
                    }
                    try
                    {
                        _ = EnvelopeCodec.Parse(manifest);
                    }
                    catch (UpdateManifestException)
                    {
                        Set(1, SourcePreflightStatus.Failed, UpdateTexts.PreflightBadManifest);
                        SkipFrom(2);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightBadManifest, retryable: true);
                    }
                    Set(1, SourcePreflightStatus.Done);
                }
            }

            // Step 3-4: signature, canonical form, channel, time, sequence, revocation.
            Set(2, SourcePreflightStatus.Running);
            AuthenticManifest authentic;
            try
            {
                authentic = verifier.VerifyAuthentic(manifest, normalized);
            }
            catch (UpdateFailure failure)
            {
                var step3Codes = new[]
                {
                    "UPD_ENVELOPE", "UPD_BASE64", "UPD_KEY_UNKNOWN", "UPD_KEY_INVALID", "UPD_SIG_INVALID",
                    "UPD_CANONICAL", "UPD_SCHEMA"
                };
                if (step3Codes.Contains(failure.WireCode))
                {
                    Set(2, SourcePreflightStatus.Failed, UpdateTexts.PreflightSignature);
                    SkipFrom(3);
                    return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightSignature, retryable: true);
                }
                Set(2, SourcePreflightStatus.Done);
                Set(3, SourcePreflightStatus.Failed,
                    failure.WireCode == "UPD_CHANNEL" ? UpdateTexts.PreflightChannel : UpdateTexts.PreflightExpired);
                SkipFrom(4);
                var text = failure.WireCode == "UPD_CHANNEL" ? UpdateTexts.PreflightChannel : UpdateTexts.PreflightExpired;
                return SourcePreflightResult.Failed(steps, text, retryable: failure.WireCode != "UPD_CHANNEL");
            }
            Set(2, SourcePreflightStatus.Done);

            Set(3, SourcePreflightStatus.Running);
            var payload = authentic.Payload;
            var state = verifier.Store.Read(payload.Channel);
            if (state != null)
            {
                if (payload.Sequence < state.Sequence)
                {
                    Set(3, SourcePreflightStatus.Failed, UpdateTexts.PreflightStale);
                    SkipFrom(4);
                    return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightStale, retryable: false);
                }
                if (payload.Sequence == state.Sequence &&
                    !string.Equals(authentic.ManifestSha256, state.ManifestSha256, StringComparison.Ordinal))
                {
                    Set(3, SourcePreflightStatus.Failed, UpdateTexts.PreflightSequenceConflict);
                    SkipFrom(4);
                    return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightSequenceConflict, retryable: false);
                }
                if (payload.RevocationSequence > 0 && payload.RevocationSequence < state.RevocationSequence)
                {
                    Set(3, SourcePreflightStatus.Failed, UpdateTexts.PreflightRevoked);
                    SkipFrom(4);
                    return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightRevoked, retryable: false);
                }
            }
            if (payload.Revoked ||
                authentic.SignatureKeyIds.Any(key => (state?.RevokedKeys ?? Array.Empty<string>()).Contains(key,
                    StringComparer.Ordinal)))
            {
                Set(3, SourcePreflightStatus.Failed, UpdateTexts.PreflightRevoked);
                SkipFrom(4);
                return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightRevoked, retryable: false);
            }
            Set(3, SourcePreflightStatus.Done);

            // Step 5: platform block and artifact availability (HEAD, no body, no redirect).
            Set(4, SourcePreflightStatus.Running);
            if (payload.Windows is not { } windows)
            {
                Set(4, SourcePreflightStatus.Failed, UpdateTexts.PreflightNoPlatform);
                return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightNoPlatform, retryable: false);
            }
            var artifactUri = new Uri(windows.Url, UriKind.Absolute);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(options.FetchTimeout);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, artifactUri);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token).ConfigureAwait(false);
                    if ((int)response.StatusCode is >= 300 and < 400 || !response.IsSuccessStatusCode)
                    {
                        Set(4, SourcePreflightStatus.Failed, UpdateTexts.PreflightArtifact);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightArtifact, retryable: true);
                    }
                    if (response.Content.Headers.ContentLength is { } length && length != windows.Size)
                    {
                        Set(4, SourcePreflightStatus.Failed, UpdateTexts.PreflightArtifact);
                        return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightArtifact, retryable: true);
                    }
                }
                catch (Exception error) when (error is HttpRequestException or System.IO.IOException or OperationCanceledException)
                {
                    Set(4, SourcePreflightStatus.Failed, UpdateTexts.PreflightArtifact);
                    return SourcePreflightResult.Failed(steps, UpdateTexts.PreflightArtifact, retryable: true);
                }
            }
            Set(4, SourcePreflightStatus.Done);
            return new SourcePreflightResult(true, steps, null, false);
        }
    }
}
