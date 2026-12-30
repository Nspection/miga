using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MIGA_Agent.Updater;
using Microsoft.Win32;

namespace MIGA_Agent.Tests;

internal static partial class UpdaterTests
{
    private const string QaPackage = "MIGA-1.3.36-x64.msi";
    private const string GitHubStorage = "https://release-assets.githubusercontent.com";
    private const string GitHubAssetId = "abcdef01-2345-6789-abcd-ef0123456789";
    private const string GitHubAssetPath = "/github-production-release-asset/123456/" + GitHubAssetId;
    private const string GitHubLegacyAssetPath = "/github-production-release-asset-2/123456/" + GitHubAssetId;

    public static async Task RunGitHubTestsAsync()
    {
        using var fixture = new Fixture();
        var bytes = Encoding.UTF8.GetBytes("independent update transport test bytes");
        var signed = fixture.Manifest(packageBytes: bytes);
        var newer = fixture.Manifest(sequence: 43, packageBytes: bytes);
        var legacy = fixture.Manifest(productVersion: "1.3.34", sequence: 41, notBefore: Now.AddDays(-3), notAfter: Now.AddDays(-2));
        var catalog = new[] { Release(10, "misleading"), Release(11, "1.99"), Release(12, "old"),
            Release(13, "more-history"), Release(14, "draft", draft: true), Release(15, "stable", qa: false) };

        ProbeHandler GitHub(bool missingPackage = false, bool badHash = false) => new((url, _) =>
        {
            if (url.Host == "api.github.com") return Json(catalog);
            if (url.AbsolutePath.EndsWith("/misleading/manifest.json")) return Ok(signed);
            if (url.AbsolutePath.EndsWith("/1.99/manifest.json")) return Ok(newer);
            if (url.AbsolutePath.EndsWith("/old/manifest.json")) return Ok(legacy);
            if (url.AbsolutePath.EndsWith("/1.99/" + QaPackage))
            {
                if (missingPackage) return Status(HttpStatusCode.Gone);
                return Redirect(GitHubStorage + GitHubAssetPath + "?sig=test");
            }
            if (url.Host == "release-assets.githubusercontent.com")
                return Ok(badHash ? new byte[bytes.Length] : bytes);
            throw new InvalidOperationException("unexpected GitHub request " + url.AbsolutePath);
        });

        UpdateCoordinator Create(ProbeHandler github, ProbeHandler site, IUpdateSourceStore? preferences = null,
            string installed = "1.3.35", string channel = "qa", TimeSpan? fetchTimeout = null)
        {
            var options = fixture.Options(fixture.NewRoot(), channel: channel, installedVersion: installed, fetchTimeout: fetchTimeout);
            return new UpdateCoordinator(options, fixture.Store(options), site, preferences ?? new InMemoryUpdateSourceStore(),
                gitHubHandler: github);
        }

        var disabled = new InMemoryUpdateSourceStore(seedOrigin: "https://owner.example.org");
        var networkOff = GitHub();
        var owner = new ProbeHandler((_, _) => Ok(signed));
        using (var client = Create(networkOff, owner, disabled))
        {
            Check(!client.CurrentSource.PreferGitHub, "a legacy installer seed defaults to site-only");
            var answer = await client.CheckAsync(default);
            Check(answer.Candidate?.FoundAt == UpdateDeliverySource.Site && networkOff.Requests.IsEmpty,
                "site-only check does not contact GitHub");
            client.SaveGitHubPreference(true);
            client.SaveSiteSource("https://second.example.org");
            Check(!client.CurrentSource.PreferGitHub, "permission does not migrate to a second site");
            client.SaveSiteSource("https://OWNER.example.org/");
            Check(client.CurrentSource.PreferGitHub, "original normalized origin recovers its permission");
            client.SaveOfficialSource();
            Check(client.CurrentSource.PreferGitHub, "the official origin defaults to GitHub");
        }

        var firstGitHub = GitHub();
        var unusedSite = new ProbeHandler((_, _) => Ok(signed));
        using (var client = Create(firstGitHub, unusedSite))
        {
            var result = await client.CheckAsync(default);
            var offer = result.Candidate ?? throw new Exception("expected GitHub offer");
            Check(offer.Payload.Sequence == 43 && offer.FoundAt == UpdateDeliverySource.GitHub &&
                  offer.GitHubPackage?.ReleaseId == 11 && unusedSite.Requests.IsEmpty, "signed sequence wins, package is matched within release");
            Check(firstGitHub.Requests.Count == 4, "one catalog and only three channel manifests");
            var a = await client.DownloadAsync(offer, null, default);
            Check(a.DownloadedFrom == UpdateDeliverySource.GitHub && File.Exists(a.Path) && unusedSite.Requests.IsEmpty,
                "GitHub download uses approved redirect without contacting site");
            var before = firstGitHub.Requests.Count;
            client.SaveGitHubPreference(false);
            await ExpectFailure("UPD_OFFER_CHANGED", () => client.DownloadAsync(offer, null, default));
            var siteAnswer = await client.CheckAsync(default);
            var b = await client.DownloadAsync(siteAnswer.Candidate!, null, default, allowNetworkDownload: false);
            Check(firstGitHub.Requests.Count == before && b.Path == a.Path &&
                  b.DownloadedFrom == UpdateDeliverySource.GitHub, "site reauthorizes the same cache file and preserves provenance");
            Check(Directory.GetFiles(client.Options.UpdatesRoot, "*.msi", SearchOption.AllDirectories).Length == 1,
                "same bytes leave one MSI");
        }

        var fallback = GitHub(missingPackage: true);
        int siteManifests = 0, sitePackages = 0;
        var sameSite = new ProbeHandler((url, _) =>
        {
            if (url.AbsolutePath.EndsWith("/manifest.json")) { siteManifests++; return Ok(newer); }
            sitePackages++;
            return Ok(bytes);
        });
        using (var client = Create(fallback, sameSite))
        {
            var result = await client.CheckAsync(default);
            var offer = result.Candidate!;
            await ExpectFailure(UpdatePackageCache.LostWireCode,
                () => client.DownloadAsync(offer, null, default, allowNetworkDownload: false));
            Check(sameSite.Requests.IsEmpty, "cached consent cannot initiate fallback or download");
            var loaded = await client.DownloadAsync(offer, null, default);
            Check(loaded.DownloadedFrom == UpdateDeliverySource.Site && loaded.Authorization?.FoundAt == UpdateDeliverySource.Site &&
                  siteManifests == 1 && sitePackages == 1 && !File.Exists(loaded.Path + ".partial"),
                "one independent signed fallback and one complete copy");
            client.PromoteVerifiedFallback(client.CurrentOffer!.Context, offer, loaded.Authorization!, default);
            Check(siteManifests == 1, "fallback hand-off repeats trust checks without another fetch");
        }

        using (var client = Create(GitHub(missingPackage: true),
            new ProbeHandler((_, _) => Ok(fixture.Manifest(sequence: 44, packageBytes: [1, 2, 3])))))
        {
            var result = await client.CheckAsync(default);
            await ExpectFailure("UPD_OFFER_CHANGED", () => client.DownloadAsync(result.Candidate!, null, default));
        }
        using (var client = Create(GitHub(badHash: true), new ProbeHandler((_, _) => throw new Exception("unexpected site fallback"))))
        {
            var result = await client.CheckAsync(default);
            await ExpectFailure("UPD_HASH", () => client.DownloadAsync(result.Candidate!, null, default));
        }
        using (var client = Create(GitHub(missingPackage: true), new ProbeHandler((_, _) => Ok(signed))))
        {
            var result = await client.CheckAsync(default);
            await ExpectFailure("UPD_SEQUENCE", () => client.DownloadAsync(result.Candidate!, null, default));
        }

        var interrupted = new ProbeHandler((url, _) =>
        {
            if (url.Host == "api.github.com") return Json(new[] { Release(1, "qa") });
            if (url.AbsolutePath.EndsWith("/manifest.json")) return Ok(signed);
            var response = Status(HttpStatusCode.OK);
            response.Content = new StreamContent(new InterruptedStream(bytes));
            response.Content.Headers.ContentLength = bytes.Length;
            return response;
        });
        var freshCopy = new ProbeHandler((url, _) => Ok(url.AbsolutePath.EndsWith("/manifest.json") ? signed : bytes));
        using (var client = Create(interrupted, freshCopy))
        {
            var result = await client.CheckAsync(default);
            var loaded = await client.DownloadAsync(result.Candidate!, null, default);
            Check(loaded.DownloadedFrom == UpdateDeliverySource.Site && File.ReadAllBytes(loaded.Path).SequenceEqual(bytes) &&
                  freshCopy.Requests.Count == 2 && !File.Exists(loaded.Path + ".partial"),
                "an interrupted body is discarded before downloading a complete site copy");
        }

        ProbeHandler AssetResponse(byte[] body, long? declaredLength = null) => new((url, _) =>
        {
            if (url.Host == "api.github.com") return Json(new[] { Release(1, "qa") });
            if (url.AbsolutePath.EndsWith("/manifest.json")) return Ok(signed);
            var response = Status(HttpStatusCode.OK);
            response.Content = new StreamContent(new NonSeekableBody(body));
            response.Content.Headers.ContentLength = declaredLength;
            Check(response.Content.Headers.ContentLength == declaredLength, "the asset has the intended response framing");
            return response;
        });

        freshCopy = new ProbeHandler((url, _) => Ok(url.AbsolutePath.EndsWith("/manifest.json") ? signed : bytes));
        using (var client = Create(AssetResponse(bytes[..8]), freshCopy))
        {
            var result = await client.CheckAsync(default);
            var loaded = await client.DownloadAsync(result.Candidate!, null, default);
            Check(loaded.DownloadedFrom == UpdateDeliverySource.Site && freshCopy.Requests.Count == 2 &&
                  File.ReadAllBytes(loaded.Path).SequenceEqual(bytes) && !File.Exists(loaded.Path + ".partial"),
                "short body with clean EOF and no Content-Length falls back to an identical signed package");
        }
        var differentSite = new ProbeHandler((_, _) => Ok(fixture.Manifest(sequence: 44, packageBytes: [1, 2, 3])));
        using (var client = Create(AssetResponse(bytes[..8]), differentSite))
        {
            var result = await client.CheckAsync(default);
            await ExpectFailure("UPD_OFFER_CHANGED", () => client.DownloadAsync(result.Candidate!, null, default));
            Check(differentSite.Requests.Count == 1, "short body cannot cause a different site package to be downloaded");
        }
        foreach (var (body, declaredLength) in new (byte[], long?)[]
                 { (bytes[..8], 8), ([.. bytes, 0], null) })
        {
            using var client = Create(AssetResponse(body, declaredLength),
                new ProbeHandler((_, _) => throw new Exception("a size violation cannot fall back")));
            var result = await client.CheckAsync(default);
            await ExpectFailure("UPD_SIZE", () => client.DownloadAsync(result.Candidate!, null, default));
        }

        var packageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingPackage = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloading = new ProbeHandler((url, _) =>
        {
            if (url.Host == "api.github.com") return Task.FromResult(Json(new[] { Release(1, "qa") }));
            if (url.AbsolutePath.EndsWith("/manifest.json")) return Task.FromResult(Ok(signed));
            packageStarted.TrySetResult();
            return pendingPackage.Task;
        }, delayed: true);
        var untouched = new ProbeHandler((_, _) => throw new Exception("unexpected site fallback"));
        using (var client = Create(downloading, untouched))
        {
            var result = await client.CheckAsync(default);
            var transfer = client.DownloadAsync(result.Candidate!, null, default);
            await packageStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            client.SaveGitHubPreference(false);
            pendingPackage.TrySetResult(Status(HttpStatusCode.NotFound));
            try { await transfer; throw new Exception("canceled download returned a file"); }
            catch (OperationCanceledException) { }
            Check(untouched.Requests.IsEmpty && client.CurrentOffer == null &&
                  Directory.GetFiles(client.Options.UpdatesRoot, "*.msi*", SearchOption.AllDirectories).Length == 0,
                "disabling GitHub during asset fetch prevents fallback and publishing the package");
        }

        var denied = new ProbeHandler((_, _) => Status(HttpStatusCode.Forbidden));
        var noNewer = new ProbeHandler((_, _) => Ok(fixture.Manifest(productVersion: "1.3.35")));
        using (var client = Create(denied, noNewer))
        {
            var result = await client.CheckAsync(default);
            Check(result.Status == UpdateCheckStatus.Partial && denied.Requests.Count == 1 && noNewer.Requests.Count == 1,
                "rate-limited GitHub and current site have a partial result");
        }

        const string websiteUnavailable = "Выбранный сайт: недоступен.";
        foreach (var preferGitHub in new[] { false, true })
        {
            foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Gone, HttpStatusCode.OK,
                         HttpStatusCode.ServiceUnavailable })
            {
                var preferences = new InMemoryUpdateSourceStore(seedOrigin: "https://owner.example.org");
                var github = new ProbeHandler((_, _) => Status(HttpStatusCode.Forbidden));
                var site = new ProbeHandler((_, _) => status == HttpStatusCode.OK ? Ok([]) : Status(status));
                using var client = Create(github, site, preferences);
                if (preferGitHub) client.SaveGitHubPreference(true);
                var result = await client.CheckAsync(default);
                Check(result.Status == UpdateCheckStatus.Failed && github.Requests.Count == (preferGitHub ? 1 : 0),
                    "the selected site failure keeps the requested GitHub policy");
                var expected = UpdateTexts.NoManifest + (preferGitHub ? "\nGitHub: недоступен." : "");
                if (status == HttpStatusCode.ServiceUnavailable)
                {
                    Check(result.Failure?.WireCode == "UPD_SOURCE_UNREACHABLE" &&
                          client.LastCheck?.IsSourceBusy(client.CurrentSource) == true &&
                          client.LastResultText().Contains(websiteUnavailable, StringComparison.Ordinal),
                        "an actual HTTP 503 retains the unavailable source and busy status");
                    continue;
                }
                Check(result.Failure?.WireCode == "UPD_NO_MANIFEST" && client.LastResultText() == expected,
                    "404, 410 and empty responses explain the missing site data exactly once");
                var last = client.LastCheck!;
                UpdateLastCheckStore.Create(client.Options).Record(last with
                {
                    SourceSummary = preferGitHub ? "GitHub: недоступен.\n" + websiteUnavailable : websiteUnavailable
                });
                Check(client.LastResultText() == expected, "old check records keep the corrected presentation");
            }
        }
        using (var client = Create(GitHub(), noNewer = new ProbeHandler((_, _) => Ok(newer)), installed: "1.3.36"))
        {
            var result = await client.CheckAsync(default);
            Check(result.Status == UpdateCheckStatus.NoUpdateInWindow && noNewer.Requests.Count == 1 &&
                  !UpdateAutoCheckPlanner.IsNetworkFailure(result) &&
                  client.LastResultText() == UpdateTexts.GitHubWindowNoUpdate + "\nВыбранный сайт: обновлений нет." &&
                  client.EntryStatus().Text == UpdateTexts.GitHubWindowNoUpdate,
                "current signed release survives older expired history and reports a neutral limited result");
        }

        var otherChannel = Enumerable.Range(1, 20).Select(id => Release(id, "stable", qa: false)).ToArray();
        var pageLimited = new ProbeHandler((url, _) => url.Host == "api.github.com"
            ? Json(otherChannel)
            : throw new Exception("the other channel's manifest must be skipped"));
        using (var client = Create(pageLimited, noNewer = new ProbeHandler((_, _) => Ok(newer)), installed: "1.3.36"))
        {
            var result = await client.CheckAsync(default);
            Check(result.Status == UpdateCheckStatus.NoUpdateInWindow && pageLimited.Requests.Count == 2 &&
                  noNewer.Requests.Count == 1 && !UpdateAutoCheckPlanner.IsNetworkFailure(result),
                "the page limit is also neutral when no current-channel manifest has been checked");
        }

        foreach (var metadataMissing in new[] { true, false })
        {
            var missingManifest = new ProbeHandler((url, _) =>
            {
                if (url.Host == "api.github.com")
                    return Json(new[] { Release(1, "current"), Release(2, "missing", manifest: !metadataMissing) });
                return url.AbsolutePath.EndsWith("/current/manifest.json") ? Ok(newer) : Status(HttpStatusCode.NotFound);
            });
            using var client = Create(missingManifest, noNewer = new ProbeHandler((_, _) => Ok(newer)), installed: "1.3.36");
            var result = await client.CheckAsync(default);
            Check(result.Status == UpdateCheckStatus.Partial && noNewer.Requests.Count == 1 &&
                  missingManifest.Requests.Count == (metadataMissing ? 2 : 3) &&
                  client.LastResultText().Contains("GitHub: часть манифестов недоступна.", StringComparison.Ordinal),
                "a missing or 404 manifest after a current signed release yields an actual partial check");
        }

        foreach (var malformed in new[] { false, true })
        {
            var accompanyingRelease = new ProbeHandler((url, _) =>
            {
                if (url.Host == "api.github.com")
                    return Json(new[] { Release(1, "update"), Release(2, "other") });
                if (url.AbsolutePath.EndsWith("/update/manifest.json")) return Ok(newer);
                return malformed ? Ok("{}"u8.ToArray()) : Status(HttpStatusCode.NotFound);
            });
            using var client = Create(accompanyingRelease,
                new ProbeHandler((_, _) => throw new Exception("the site must not be contacted")));
            var result = await client.CheckAsync(default);
            Check(malformed
                    ? result.Status == UpdateCheckStatus.Failed && result.Failure?.WireCode == "UPD_ENVELOPE"
                    : result.Candidate?.FoundAt == UpdateDeliverySource.GitHub && result.Candidate.Payload.Sequence == 43,
                "a missing manifest preserves a verified offer, while a trust failure stops the attempt");
        }

        foreach (var failure in new Func<HttpResponseMessage>[]
                 {
                     () => Status(HttpStatusCode.TooManyRequests),
                     () => Status(HttpStatusCode.ServiceUnavailable),
                     () => Body(new FailingManifestBody()),
                     () => Body(new HangingManifestBody())
                 })
        {
            foreach (var installed in new[] { "1.3.35", "1.3.36" })
            {
                var github = new ProbeHandler((url, _) => url.Host == "api.github.com"
                    ? Json(new[] { Release(1, "broken"), Release(2, "valid") })
                    : url.AbsolutePath.EndsWith("/valid/manifest.json") ? Ok(newer) : failure());
                var site = new ProbeHandler((_, _) => Ok(newer));
                using var client = Create(github, site, installed: installed, fetchTimeout: TimeSpan.FromSeconds(2));
                var result = await client.CheckAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
                if (installed == "1.3.35")
                    Check(result.Candidate?.FoundAt == UpdateDeliverySource.GitHub && site.Requests.IsEmpty,
                        "a failed or timed-out sibling does not erase a valid offer or cause a site request");
                else
                    Check(result.Status == UpdateCheckStatus.Partial && site.Requests.Count == 1 &&
                          result.SourceSummary?.Contains("часть манифестов", StringComparison.Ordinal) == true,
                        "a failed or timed-out sibling remains partial without a suitable GitHub offer");
            }
        }

        foreach (var secondPageFailure in new Func<HttpResponseMessage>[]
                 {
                     () => Status(HttpStatusCode.TooManyRequests),
                     () => Status(HttpStatusCode.ServiceUnavailable),
                     () => Body(new HangingManifestBody()),
                     () => Ok("["u8.ToArray()),
                     () =>
                     {
                         var release = Release(22, "1.3.36-qa");
                         release.Remove("draft");
                         return Json(new[] { release });
                     }
                 })
        {
            foreach (var installed in new[] { "1.3.35", "1.3.36" })
            {
                var firstPage = new[] { Release(1, "valid") }
                    .Concat(Enumerable.Range(2, 19).Select(id => Release(id, "stable", qa: false))).ToArray();
                var github = new ProbeHandler((url, _) => url.Host != "api.github.com"
                    ? Ok(newer)
                    : url.Query.EndsWith("&page=1", StringComparison.Ordinal) ? Json(firstPage) : secondPageFailure());
                var site = new ProbeHandler((_, _) => Ok(newer));
                using var client = Create(github, site, installed: installed, fetchTimeout: TimeSpan.FromSeconds(2));
                var result = await client.CheckAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
                Check(github.Requests.Count == 3, "a failed second page still checks the manifest from the first");
                if (installed == "1.3.35")
                    Check(result.Candidate?.FoundAt == UpdateDeliverySource.GitHub && site.Requests.IsEmpty,
                        "a failed second page cannot erase the offer from the first");
                else
                    Check(result.Status == UpdateCheckStatus.Partial && site.Requests.Count == 1 &&
                          result.SourceSummary?.Contains("часть списка выпусков", StringComparison.Ordinal) == true,
                        "the failed second page is reported as a partial result when the site has no newer package");
            }
        }

        const string tag = "1.3.36-qa";
        var invalidIdentities = new (string Scenario, Action<JsonObject> Change)[]
        {
            ("missing release ID", release => release.Remove("id")),
            ("non-numeric release ID", release => release["id"] = "22"),
            ("out-of-range release ID", release => release["id"] = ulong.MaxValue),
            ("non-positive release ID", release => release["id"] = 0),
            ("missing tag", release => release.Remove("tag_name")),
            ("non-string tag", release => release["tag_name"] = 22),
            ("unsafe tag with matching URLs", release => ChangeTag(release, "../miga")),
            ("missing release API URL", release => release.Remove("url")),
            ("non-string release API URL", release => release["url"] = new JsonObject()),
            ("mismatched release API URL", release => release["url"] = $"{GitHubReleaseApi}/33"),
            ("missing release page URL", release => release.Remove("html_url")),
            ("non-string release page URL", release => release["html_url"] = true),
            ("foreign release page URL", release => release["html_url"] = $"https://github.com/other/miga/releases/tag/{tag}"),
            ("repeated release ID", release =>
            {
                release["id"] = 1;
                release["url"] = $"{GitHubReleaseApi}/1";
            }),
            ("repeated tag", release => ChangeTag(release, "valid")),
            ("non-object asset", release => Assets(release)[0] = false),
            ("missing asset name", release => AssetEntry(release, 0).Remove("name")),
            ("non-string asset name", release => AssetEntry(release, 0)["name"] = 44),
            ("unsafe asset name with matching URLs", release => Assets(release)[0] = Asset(44, tag, "../manifest.json")),
            ("missing asset ID", release => AssetEntry(release, 0).Remove("id")),
            ("non-numeric asset ID", release => AssetEntry(release, 0)["id"] = "44"),
            ("missing asset API URL", release => AssetEntry(release, 0).Remove("url")),
            ("non-string asset API URL", release => AssetEntry(release, 0)["url"] = new JsonArray()),
            ("mismatched asset API URL", release => AssetEntry(release, 0)["url"] = $"{GitHubReleaseApi}/assets/55"),
            ("missing asset download URL", release => AssetEntry(release, 0).Remove("browser_download_url")),
            ("non-string asset download URL", release => AssetEntry(release, 0)["browser_download_url"] = false),
            ("mismatched asset download URL", release => Assets(release)[0] = Asset(44, "other-tag", "manifest.json")),
            ("invalid package download URL", release => AssetEntry(release, 1)["browser_download_url"] =
                $"{GitHubReleaseWeb}/download/{tag}/{QaPackage}?download=1"),
            ("repeated asset ID", release => Assets(release).Add(Asset(44, tag, "checksums.txt"))),
            ("repeated asset name ignoring case", release => Assets(release).Add(Asset(46, tag, "MANIFEST.JSON")))
        };
        foreach (var (scenario, change) in invalidIdentities)
        {
            foreach (var page in new[] { 1, 2 })
            {
                var invalid = Release(22, tag);
                change(invalid);
                var valid = Release(1, "valid");
                var firstPage = page == 1 ? new[] { valid, invalid } : new[] { valid }.Concat(
                    Enumerable.Range(2, 19).Select(id => Release(id, $"stable-{id}", qa: false))).ToArray();
                var github = new ProbeHandler((url, _) => url.Host != "api.github.com"
                    ? Ok(newer)
                    : url.Query.EndsWith("&page=1", StringComparison.Ordinal) ? Json(firstPage) : Json(new[] { invalid }));
                var site = new ProbeHandler((_, _) => Ok(newer));
                using var client = Create(github, site);
                var result = await client.CheckAsync(default);
                Check(result.Status == UpdateCheckStatus.Failed && result.Failure?.WireCode == "UPD_URL" &&
                      result.Candidate == null && site.Requests.IsEmpty && github.Requests.Count == page &&
                      github.Requests.All(url => url.Host == "api.github.com"),
                    $"{scenario} on page {page} must stop the catalog before manifest and site requests");
            }
        }

        static JsonArray Assets(JsonObject release) => release["assets"]!.AsArray();
        static JsonObject AssetEntry(JsonObject release, int index) => Assets(release)[index]!.AsObject();
        static void ChangeTag(JsonObject release, string tag)
        {
            release["tag_name"] = tag;
            release["html_url"] = $"{GitHubReleaseWeb}/tag/{tag}";
            Assets(release)[0] = Asset(44, tag, "manifest.json");
            Assets(release)[1] = Asset(45, tag, QaPackage);
        }

        var hanging = new HangingManifestBody();
        var cancelGitHub = new ProbeHandler((url, _) => url.Host == "api.github.com"
            ? Json(new[] { Release(1, "valid"), Release(2, "hanging") })
            : url.AbsolutePath.EndsWith("/valid/manifest.json") ? Ok(newer) : Body(hanging));
        var cancelSite = new ProbeHandler((_, _) => Ok(newer));
        using (var client = Create(cancelGitHub, cancelSite))
        using (var cancel = new CancellationTokenSource())
        {
            var check = client.CheckAsync(cancel.Token);
            await hanging.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            try
            {
                await check.WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("the cancelled check returned a result");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(client.CurrentOffer == null && client.LastCheck == null && cancelSite.Requests.IsEmpty,
                "user cancellation discards completed and pending manifests without probing the site");
        }

        var badTrust = new ProbeHandler((url, _) =>
        {
            if (url.Host == "api.github.com") return Json(new[] { Release(1, "broken"), Release(2, "valid"), Release(3, "tls") });
            if (url.AbsolutePath.EndsWith("/broken/manifest.json")) return Status(HttpStatusCode.ServiceUnavailable);
            if (url.AbsolutePath.EndsWith("/valid/manifest.json")) return Ok(newer);
            throw new HttpRequestException(HttpRequestError.SecureConnectionError);
        });
        using (var client = Create(badTrust, new ProbeHandler((_, _) => throw new Exception("unexpected site fallback"))))
        {
            var result = await client.CheckAsync(default);
            Check(result.Status == UpdateCheckStatus.Failed && result.Failure?.WireCode == "UPD_TLS" && result.Candidate == null,
                "a sibling network failure cannot hide a TLS failure");
        }

        var tls = new ProbeHandler((_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError));
        using (var client = Create(tls, new ProbeHandler((_, _) => throw new Exception("unexpected site fallback"))))
        {
            var result = await client.CheckAsync(default);
            Check(result.Failure?.WireCode == "UPD_TLS", "GitHub TLS trust failure is explicit");
        }

        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new ProbeHandler((_, _) => { entered.TrySetResult(); return pending.Task; }, delayed: true);
        using (var client = Create(delayed, new ProbeHandler((_, _) => throw new Exception("unexpected site fallback"))))
        {
            var operation = client.CheckAsync(default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            client.SaveGitHubPreference(false);
            pending.SetResult(Json(catalog));
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(3));
            Check(result.Status == UpdateCheckStatus.Busy && delayed.Requests.Count == 1 &&
                  client.LastCheck == null && client.CurrentOffer == null && client.Store.Read(client.Options.Channel) == null,
                "late result is discarded without requests, settings status or trusted state");
        }

        var stable = new ProbeHandler((url, _) => url.Host == "api.github.com"
            ? Json(new[] { Release(1, "qa"), Release(2, "stable", qa: false), Release(3, "draft", draft: true, qa: false) })
            : url.AbsolutePath.EndsWith("/stable/manifest.json")
                ? Ok(fixture.Manifest(channel: "stable"))
                : throw new Exception("incorrect release channel requested"));
        using (var client = Create(stable, new ProbeHandler((_, _) => throw new Exception("unexpected site fallback")), channel: "stable"))
        {
            var result = await client.CheckAsync(default);
            Check(result.Status == UpdateCheckStatus.UpdateAvailable && stable.Requests.Count == 2,
                "stable skips prerelease and draft");
        }

        await RunGitHubRedirectTestsAsync(fixture, bytes);
        await RunGitHubPackageFailoverTestsAsync(fixture, bytes);
        await RunSiteRetryAfterFallbackTestsAsync(fixture, bytes);
        await RunInterruptedSiteFallbackTestsAsync(fixture, bytes);
        await RunSiteRetryWithIdenticalGitHubManifestAsync(fixture, bytes);
        Console.WriteLine("Windows GitHub policy, catalog, cache, package failover and persisted sequence checks passed");
    }

    private static async Task RunGitHubRedirectTestsAsync(Fixture fixture, byte[] bytes)
    {
        var signed = fixture.Manifest(packageBytes: bytes);
        var catalog = new[] { Release(1, "qa") };
        UpdateCoordinator Create(ProbeHandler github, out ProbeHandler site)
        {
            var options = fixture.Options(fixture.NewRoot(), channel: "qa", installedVersion: "1.3.35");
            site = new ProbeHandler((_, _) => throw new Exception("unexpected site fallback"));
            return new UpdateCoordinator(options, fixture.Store(options), site, new InMemoryUpdateSourceStore(),
                gitHubHandler: github);
        }

        foreach (var (host, path) in new[]
        {
            (GitHubStorage, GitHubAssetPath),
            ("https://objects.githubusercontent.com:443", GitHubLegacyAssetPath)
        })
        {
            var manifestUrl = host + path + "?sig=manifest%2Btoken&download=manifest.json";
            var packageUrl = host + path + "?sig=package%2Btoken&download=MIGA.msi";
            var github = new ProbeHandler((url, _) =>
            {
                if (url.Host == "api.github.com") return Json(catalog);
                if (url.Host == "github.com")
                    return Redirect(url.AbsolutePath.EndsWith("/manifest.json") ? manifestUrl : packageUrl);
                if (url.OriginalString == manifestUrl) return Ok(signed);
                if (url.OriginalString == packageUrl) return Ok(bytes);
                throw new InvalidOperationException("unexpected GitHub asset request");
            });
            using var client = Create(github, out var site);
            var result = await client.CheckAsync(default);
            var offer = result.Candidate ?? throw new Exception("expected offer from redirected GitHub manifest");
            Check(offer.FoundAt == UpdateDeliverySource.GitHub, "redirected manifest retains GitHub provenance");
            var loaded = await client.DownloadAsync(offer, null, default);
            Check(loaded.DownloadedFrom == UpdateDeliverySource.GitHub && File.ReadAllBytes(loaded.Path).SequenceEqual(bytes) &&
                  Directory.GetFiles(client.Options.UpdatesRoot, "*.msi", SearchOption.AllDirectories).Length == 1 &&
                  github.Requests.Count == 5 && site.Requests.IsEmpty,
                "redirected manifest and MSI yield one verified GitHub package with no site request");
        }

        var rejected = new[]
        {
            "https://objects.githubusercontent.com.evil.example" + GitHubAssetPath,
            "https://release-assets.githubusercontent.com." + GitHubAssetPath,
            "http://release-assets.githubusercontent.com" + GitHubAssetPath,
            GitHubStorage + ":444" + GitHubAssetPath,
            "https://user@release-assets.githubusercontent.com" + GitHubAssetPath,
            "https://@release-assets.githubusercontent.com" + GitHubAssetPath,
            GitHubStorage + GitHubAssetPath + "?sig=test#",
            GitHubStorage + "/github-production-release-assets/123456/" + GitHubAssetId,
            GitHubStorage + "/github-production-release-asset-/123456/" + GitHubAssetId,
            GitHubStorage + "/github-production-release-asset/repo/" + GitHubAssetId,
            GitHubStorage + "/github-production-release-asset/123456/not-a-uuid",
            GitHubStorage + GitHubAssetPath + "/extra",
            GitHubStorage + "/outside/.." + GitHubAssetPath,
            GitHubStorage + GitHubAssetPath.Replace("/123456/", "/%3123456/")
        };
        foreach (var location in rejected)
        {
            foreach (var manifestRedirect in new[] { true, false })
            {
                var github = new ProbeHandler((url, _) =>
                {
                    if (url.Host == "api.github.com") return Json(catalog);
                    if (url.AbsolutePath.EndsWith("/manifest.json") && !manifestRedirect) return Ok(signed);
                    return Redirect(location);
                });
                using var client = Create(github, out var site);
                var result = await client.CheckAsync(default);
                if (manifestRedirect)
                    Check(result.Status == UpdateCheckStatus.Failed && result.Failure?.WireCode == "UPD_URL" &&
                          result.Candidate == null, $"unapproved manifest redirect fails trust: {location}");
                else
                    await ExpectFailure("UPD_URL", () => client.DownloadAsync(result.Candidate!, null, default));
                var updates = client.Options.UpdatesRoot;
                Check(github.Requests.Count == (manifestRedirect ? 2 : 3) && site.Requests.IsEmpty &&
                      (!Directory.Exists(updates) || Directory.GetFiles(updates, "*.msi", SearchOption.AllDirectories).Length == 0),
                    $"unapproved redirect gets no request, fallback or MSI: {location}");
            }
        }

        var loop = new ProbeHandler((url, _) => url.Host == "api.github.com" ? Json(catalog) :
            Redirect(GitHubStorage + GitHubAssetPath));
        using var loopingClient = Create(loop, out var loopSite);
        var failed = await loopingClient.CheckAsync(default);
        Check(failed.Failure?.WireCode == "UPD_URL" && loop.Requests.Count == 4 && loopSite.Requests.IsEmpty,
            "approved destination cannot bypass the two-redirect limit");
    }

    private static async Task RunGitHubPackageFailoverTestsAsync(Fixture fixture, byte[] bytes)
    {
        var manifest = fixture.Manifest(sequence: 100, packageBytes: bytes);
        async Task<HttpResponseMessage> DelayHeaders(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("the package request must have a deadline");
        }
        Task<HttpResponseMessage> TimeoutBody(CancellationToken _)
        {
            var response = Body(new InterruptedStream(bytes,
                new OperationCanceledException("read timed out", new TimeoutException())));
            response.Content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(response);
        }

        var unavailable = new (string Name, bool Redirect, Func<CancellationToken, Task<HttpResponseMessage>> Respond)[]
        {
            ("GitHub 503", false, _ => Task.FromResult(Status(HttpStatusCode.ServiceUnavailable))),
            ("CDN 503", true, _ => Task.FromResult(Status(HttpStatusCode.ServiceUnavailable))),
            ("408", false, _ => Task.FromResult(Status(HttpStatusCode.RequestTimeout))),
            ("429", true, _ => Task.FromResult(Status(HttpStatusCode.TooManyRequests))),
            ("500", false, _ => Task.FromResult(Status(HttpStatusCode.InternalServerError))),
            ("502", true, _ => Task.FromResult(Status(HttpStatusCode.BadGateway))),
            ("504", true, _ => Task.FromResult(Status(HttpStatusCode.GatewayTimeout))),
            ("DNS failure", false, _ => throw new HttpRequestException(HttpRequestError.NameResolutionError)),
            ("connection failure", true, _ => throw new HttpRequestException(HttpRequestError.ConnectionError)),
            ("header deadline", true, DelayHeaders),
            ("body timeout", true, TimeoutBody)
        };
        foreach (var (name, redirect, respond) in unavailable)
        {
            var github = PackageProbe(manifest, redirect, respond);
            var site = new ProbeHandler((url, _) => Ok(url.AbsolutePath.EndsWith("/manifest.json") ? manifest : bytes));
            var options = fixture.Options(fixture.NewRoot(), fetchTimeout: TimeSpan.FromSeconds(2));
            using var client = new UpdateCoordinator(options, fixture.Store(options), site, new InMemoryUpdateSourceStore(),
                gitHubHandler: github);
            var selected = (await client.CheckAsync(default)).Candidate!;
            var result = await client.DownloadAsync(selected, null, default).WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.DownloadedFrom == UpdateDeliverySource.Site && File.ReadAllBytes(result.Path).SequenceEqual(bytes) &&
                  github.Requests.Count == (redirect ? 4 : 3) && site.Requests.Count == 2 &&
                  Directory.GetFiles(options.UpdatesRoot, "*.msi", SearchOption.AllDirectories).Length == 1 &&
                  !File.Exists(result.Path + ".partial"),
                $"{name}: one independent site manifest, one site package and no partial file");
        }

        foreach (var (code, respond) in new (string, Func<CancellationToken, Task<HttpResponseMessage>>)[]
                 {
                     ("UPD_TLS", _ => throw new HttpRequestException(HttpRequestError.SecureConnectionError)),
                     ("UPD_FETCH", _ => Task.FromResult(Status(HttpStatusCode.Forbidden)))
                 })
        {
            var options = fixture.Options(fixture.NewRoot());
            var site = new ProbeHandler((_, _) => throw new Exception("permanent or trust failure cannot contact the site"));
            using var client = new UpdateCoordinator(options, fixture.Store(options), site, new InMemoryUpdateSourceStore(),
                gitHubHandler: PackageProbe(manifest, redirect: true, respond));
            var selected = (await client.CheckAsync(default)).Candidate!;
            await ExpectFailure(code, () => client.DownloadAsync(selected, null, default));
            Check(site.Requests.IsEmpty, $"{code}: failed closed without checking the site");
        }

        // Expire the linked download budget as the handler returns headers, without a timer race.
        foreach (var redirect in new[] { false, true })
        foreach (var (status, length, expected) in new[]
        {
            (401, -1, "UPD_FETCH"), (403, -1, "UPD_FETCH"), (501, -1, "UPD_FETCH"),
            (302, -1, "UPD_URL"), (200, 0, "UPD_SIZE"), (200, bytes.Length + 1, "UPD_SIZE"),
            (503, -1, "UPD_GITHUB_ASSET_UNAVAILABLE"), (200, bytes.Length, "UPD_GITHUB_ASSET_UNAVAILABLE"),
            (0, -1, "UPD_TLS"), (403, -1, "cancelled")
        })
        {
            using var deadline = new CancellationTokenSource();
            var handler = PackageProbe(manifest, redirect, _ =>
            {
                deadline.Cancel();
                if (status == 0) throw new HttpRequestException(HttpRequestError.SecureConnectionError);
                var response = Status((HttpStatusCode)status);
                if (status == 302) response.Headers.Location = new Uri("https://invalid.example/file");
                if (length >= 0) response.Content.Headers.ContentLength = length;
                return Task.FromResult(response);
            });
            using var github = new GitHubUpdates(fixture.Options(fixture.NewRoot()), handler);
            var asset = new GitHubAsset(1, 2, QaPackage,
                new Uri("https://github.com/Nspection/miga/releases/download/qa/" + QaPackage));
            if (expected == "cancelled")
            {
                try
                {
                    using var response = await github.OpenPackageAsync(asset, bytes.Length, deadline.Token, deadline.Token);
                    throw new Exception("cancelled request returned headers");
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            }
            else await ExpectFailure(expected, () => github.OpenPackageAsync(asset, bytes.Length, default, deadline.Token));
            Check(handler.Requests.Count == (redirect ? 2 : 1), $"late HTTP {status} redirect={redirect}");
        }

        var packageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = PackageProbe(manifest, redirect: true, token =>
        {
            packageStarted.TrySetResult();
            return DelayHeaders(token);
        });
        var cancelledOptions = fixture.Options(fixture.NewRoot());
        var untouched = new ProbeHandler((_, _) => throw new Exception("user cancellation cannot contact the site"));
        using var cancelledClient = new UpdateCoordinator(cancelledOptions, fixture.Store(cancelledOptions), untouched,
            new InMemoryUpdateSourceStore(), gitHubHandler: pending);
        using var cancel = new CancellationTokenSource();
        var offer = (await cancelledClient.CheckAsync(default)).Candidate!;
        var operation = cancelledClient.DownloadAsync(offer, null, cancel.Token);
        await packageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        try
        {
            _ = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("cancelled download returned a package");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(untouched.Requests.IsEmpty, "user cancellation remains distinct from the package deadline");
        Console.WriteLine("MIGA-57 R1 Windows: 11 transient package failures, TLS, HTTP 403 and cancellation passed");
    }

    private static async Task RunInterruptedSiteFallbackTestsAsync(Fixture fixture, byte[] bytes)
    {
        const string revokedRelease = "1.3.20";
        var githubManifest = fixture.Manifest(sequence: 100, packageBytes: bytes);
        var siteManifest = fixture.Manifest(sequence: 101, packageBytes: bytes,
            revokedReleases: [revokedRelease], revocationSequence: 1);

        foreach (var cancelTransfer in new[] { false, true })
        {
            var options = fixture.Options(fixture.NewRoot());
            var github = PackageProbe(githubManifest, redirect: false,
                _ => Task.FromResult(Status(HttpStatusCode.ServiceUnavailable)));
            var siteTransferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var manifest = siteManifest;
            var interrupted = true;
            var site = new ProbeHandler(async (url, token) =>
            {
                if (url.AbsolutePath.EndsWith("/manifest.json")) return Ok(manifest);
                if (!interrupted) return Ok(bytes);
                if (!cancelTransfer) return Body(new InterruptedStream(bytes));
                siteTransferStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("cancelled site request returned a package");
            }, delayed: true);

            using var client = new UpdateCoordinator(options, fixture.Store(options), site,
                new InMemoryUpdateSourceStore(), gitHubHandler: github);
            var original = (await client.CheckAsync(default)).Candidate!;
            Check(original.FoundAt == UpdateDeliverySource.GitHub && original.Payload.Sequence == 100,
                "the initial catalog offers GitHub sequence 100 before the interrupted fallback");
            if (cancelTransfer) client.Verifier.Record(original);
            using var cancellation = new CancellationTokenSource();
            var transfer = client.DownloadAsync(original, null, cancellation.Token);
            if (cancelTransfer)
            {
                await siteTransferStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cancellation.Cancel();
                try
                {
                    await transfer.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new Exception("cancelled site transfer returned a package");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
            else await ExpectFailure("UPD_FETCH", () => transfer);

            var saved = client.Store.Read("qa");
            Check(saved?.Sequence == (cancelTransfer ? 100 : 0) && saved.RevocationSequence == 1 &&
                  saved.RevokedReleases?.SequenceEqual([revokedRelease]) == true &&
                  !UpdatePackageCache.IsUsable(original, options),
                "the interrupted transfer saves revocations independently from the unverified package");
            interrupted = false;
            var githubRequests = github.Requests.Count;
            var siteRequests = site.Requests.Count;
            await ExpectFailure("UPD_REVOKED",
                () => client.DownloadAsync(original, null, default, allowNetworkDownload: false));
            Check(site.Requests.Count == siteRequests, "installation-only consent cannot fetch the replacement authority");
            manifest = githubManifest;
            await ExpectFailure("UPD_REVOKED", () => client.DownloadAsync(original, null, default));
            Check(github.Requests.Count == githubRequests && site.Requests.Count == siteRequests + 1,
                "retry checks the site's current authority before requesting the package");
            manifest = siteManifest;
            var package = await client.DownloadAsync(original, null, default);
            var authorization = package.Authorization!;
            client.Verifier.VerifyDownloadedArtifact(authorization, package.Path);
            Check(authorization.Payload.Sequence == 101 && authorization.Payload.RevocationSequence == 1 &&
                  package.DownloadedFrom == UpdateDeliverySource.Site && github.Requests.Count == githubRequests,
                "retry with the original offer downloads the same verified package from the site directly");

            foreach (var (sequence, error) in new[] { (99, "UPD_SEQUENCE"), (100, "UPD_SEQUENCE_CONFLICT") })
            {
                manifest = fixture.Manifest(sequence: sequence, packageBytes: bytes,
                    revokedReleases: [revokedRelease], revocationSequence: 1);
                var refused = await client.CheckAsync(default);
                Check(refused.Candidate == null && refused.Failure?.WireCode == error,
                    "the site check preserves the signed GitHub sequence floor and hash binding");
            }
            manifest = siteManifest;
            var fresh = (await client.CheckAsync(default)).Candidate!;
            Check(fresh.FoundAt == UpdateDeliverySource.Site && fresh.ManifestSha256 == authorization.ManifestSha256,
                "a fresh check reaches the verified site manifest before the package sequence advances");
            var cached = await client.DownloadAsync(fresh, null, default, allowNetworkDownload: false);
            Check(cached.Path == package.Path, "a fresh site check can reuse the verified bytes");
            client.Verifier.Record(authorization);
            Check(client.Store.Read("qa") is { Sequence: 101, RevocationSequence: 1 },
                "successful verification advances the site package sequence");
        }
        Console.WriteLine("MIGA-57 R10 Windows: cancelled and broken site transfers, direct retry and fresh check passed");
    }

    private static async Task RunSiteRetryAfterFallbackTestsAsync(Fixture fixture, byte[] bytes)
    {
        const string oldRelease = "1.3.20";
        var githubManifest = fixture.Manifest(sequence: 100, packageBytes: bytes);
        var siteManifest = fixture.Manifest(sequence: 101, packageBytes: bytes,
            revokedReleases: [oldRelease], revocationSequence: 1);
        var options = fixture.Options(fixture.NewRoot());
        var preferences = new InMemoryUpdateSourceStore();
        string downloadedPath;
        UpdateCandidate promoted;
        using (var client = Open(siteManifest, out var retryGitHub, out var retrySite))
        {
            var initial = (await client.CheckAsync(default)).Candidate!;
            var initialContext = client.CurrentOffer!.Context;
            Check(initial.Payload.Sequence == 100 && initial.FoundAt == UpdateDeliverySource.GitHub,
                "GitHub initializes the offer before the site fallback");
            var package = await client.DownloadAsync(initial, null, default);
            downloadedPath = package.Path;
            var authorization = package.Authorization!;
            Check(authorization.Payload.Sequence == 101 && authorization.Payload.RevocationSequence == 1 &&
                  package.DownloadedFrom == UpdateDeliverySource.Site,
                "an identical package is authorized by the newer site manifest");
            // This test uses fixture bytes in place of an MSI. Record the sequence that
            // VerifyDownloadedPackage persists after the MSI identity check, then omit installation.
            client.Verifier.VerifyDownloadedArtifact(authorization, package.Path);
            client.Verifier.Record(authorization);
            var different = authorization with { Artifact = authorization.Artifact with { Sha256 = new string('f', 64) } };
            await ExpectFailure("UPD_OFFER_CHANGED", () => Task.FromResult(
                client.PromoteVerifiedFallback(initialContext, initial, different, default)));
            Check(client.CurrentOffer?.Context == initialContext, "a different package cannot replace the current offer");

            var offerChanged = 0;
            client.OfferChanged += () => offerChanged++;
            promoted = client.PromoteVerifiedFallback(initialContext, initial, authorization, default);
            var retryOffer = client.CurrentOffer!;
            Check(retryOffer.Candidate == promoted && retryOffer.Context != initialContext &&
                  promoted.Payload.Sequence == 101 && promoted.FoundAt == UpdateDeliverySource.Site && offerChanged == 1,
                "the verified site offer replaces the GitHub offer for both the window and notification card");
            var notice = new UpdateNoticeController((DateTimeOffset?)null);
            Check(notice.Evaluate(initialContext.Key, true, Now) == UpdateNoticeDecision.Show &&
                  notice.CommitFirstFrame(initialContext.Key, true, Now) == UpdateNoticeCommitResult.Recorded &&
                  notice.Evaluate(initialContext.Key, false, Now) == UpdateNoticeDecision.Hide &&
                  retryOffer.ReplacesContextKey == initialContext.Key &&
                  notice.TryReplaceOpenOffer(retryOffer.ReplacesContextKey!, retryOffer.Context.Key) &&
                  notice.Evaluate(retryOffer.Context.Key, true, Now) == UpdateNoticeDecision.Show &&
                  notice.CommitFirstFrame(retryOffer.Context.Key, true, Now) == UpdateNoticeCommitResult.None &&
                  notice.LastShownAtUtc == Now,
                "an open card can retry the newly authorized offer without recording a new presentation");
            notice.Dismiss();
            Check(!notice.TryReplaceOpenOffer(initialContext.Key, retryOffer.Context.Key) &&
                  notice.Evaluate(retryOffer.Context.Key, true, Now) == UpdateNoticeDecision.None,
                "a dismissed card still waits for the reminder interval");
            var requestCount = retryGitHub.Requests.Count + retrySite.Requests.Count;
            await ExpectFailure("UPD_REVOKED", () => client.DownloadAsync(initial, null, default, allowNetworkDownload: false));
            var cached = await client.DownloadAsync(retryOffer.Candidate, null, default, allowNetworkDownload: false);
            Check(cached.Path == package.Path && cached.Authorization == promoted &&
                  cached.DownloadedFrom == UpdateDeliverySource.Site &&
                  retryGitHub.Requests.Count + retrySite.Requests.Count == requestCount,
                "a same-window retry uses the verified site authorization and cached package without a manual check");

            var checkedAgain = await client.CheckAsync(default);
            Check(checkedAgain.Candidate is { FoundAt: UpdateDeliverySource.Site } fresh &&
                  fresh.Payload.Sequence == 101 && client.AcceptsInstallRecheck(retryOffer.Context, fresh, default),
                "the newer site snapshot reauthorizes the cached package at hand-off after cancellation");

            client.SaveSiteSource("https://mirror.example.org");
            await ExpectFailure("UPD_OFFER_CHANGED", () => client.DownloadAsync(promoted, null, default, allowNetworkDownload: false));
            Check(client.CurrentOffer == null, "changing source withdraws the promoted offer");
            client.SaveOfficialSource();
        }

        var expiredHistory = fixture.Manifest(sequence: 99, packageBytes: bytes,
            notBefore: Now.AddDays(-3), notAfter: Now.AddDays(-2));
        using (var restarted = Open(siteManifest, out var github, out var site, olderGitHubResponse: expiredHistory))
        {
            var result = await restarted.CheckAsync(default);
            var retry = result.Candidate!;
            Check(restarted.CurrentSource.PreferGitHub && retry.FoundAt == UpdateDeliverySource.Site &&
                  retry.Payload.Sequence == 101 && github.Requests.Count == 3 && site.Requests.Count == 1,
                "a reopened coordinator checks the GitHub catalog with expired history, then retries the saved site offer");
            var cached = await restarted.DownloadAsync(retry, null, default, allowNetworkDownload: false);
            var saved = restarted.Store.Read("qa");
            Check(cached.DownloadedFrom == UpdateDeliverySource.Site && site.Requests.Count == 1 &&
                  saved is { Sequence: 101, RevocationSequence: 1 } &&
                  saved.RevokedReleases?.SequenceEqual([oldRelease]) == true &&
                  saved.ManifestSha256 == retry.ManifestSha256 && cached.Path == downloadedPath,
                "the retry reuses one verified site MSI and preserves the site's sequence, revocation and hash");
        }

        var invalidSignature = fixture.EnvelopeWithOriginalSignatureFor(
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture.PayloadBytes()).Replace("1.3.36", "1.3.37")));
        foreach (var (siteResponse, wireCode) in new[]
                 {
                     (githubManifest, "UPD_REVOKED"),
                     (fixture.Manifest(sequence: 100, packageBytes: bytes,
                         revokedReleases: [oldRelease], revocationSequence: 1), "UPD_SEQUENCE"),
                     (fixture.Manifest(sequence: 101, packageBytes: [1, 2, 3],
                         revokedReleases: [oldRelease], revocationSequence: 1), "UPD_SEQUENCE_CONFLICT"),
                     (invalidSignature, "UPD_SIG_INVALID"),
                     (fixture.Manifest(sequence: 102, packageBytes: bytes, revoked: true,
                         revokedReleases: [oldRelease], revocationSequence: 1), "UPD_REVOKED")
                 })
        {
            using var reopened = Open(siteResponse, out var github, out var site);
            var result = await reopened.CheckAsync(default);
            Check(result.Failure?.WireCode == wireCode && result.Candidate == null &&
                  github.Requests.Count == 2 && site.Requests.Count == 1 &&
                  reopened.Store.Read("qa") is { Sequence: 101, RevocationSequence: 1 },
                $"site {wireCode} cannot authorize a package or change the saved sequence");
        }

        foreach (var (githubResponse, wireCode) in new[]
                 {
                     (invalidSignature, "UPD_SIG_INVALID"),
                     (fixture.Manifest(sequence: 101, packageBytes: [1, 2, 3],
                         revokedReleases: [oldRelease], revocationSequence: 1), "UPD_SEQUENCE_CONFLICT"),
                     (fixture.Manifest(sequence: 100, packageBytes: bytes, revoked: true), "UPD_REVOKED")
                 })
        {
            using var reopened = Open(siteManifest, out _, out var site, githubResponse);
            var result = await reopened.CheckAsync(default);
            Check(result.Failure?.WireCode == wireCode && result.Candidate == null && site.Requests.IsEmpty,
                $"GitHub {wireCode} stops the check before contacting the site");
        }

        var newGitHubRevocation = fixture.Manifest(sequence: 100, packageBytes: bytes,
            revokedReleases: [oldRelease, "1.3.21"], revocationSequence: 2);
        using (var reopened = Open(siteManifest, out _, out var site, newGitHubRevocation))
        {
            var result = await reopened.CheckAsync(default);
            var saved = reopened.Store.Read("qa");
            Check(result.Failure?.WireCode == "UPD_SEQUENCE" && result.Candidate == null && site.Requests.IsEmpty &&
                  saved is { Sequence: 101, RevocationSequence: 2 } &&
                  saved.RevokedReleases?.Contains("1.3.21") == true,
                "a new trusted GitHub revocation is retained and blocks fallback from the stale catalog");
        }

        var revokedRelease = fixture.Manifest(sequence: 102, packageBytes: bytes, signingKey: "b",
            revokedKeys: [KeyId], revokedReleases: [oldRelease, "1.3.21", "1.3.36"], revocationSequence: 3);
        using (var reopened = Open(revokedRelease, out _, out var site))
        {
            var result = await reopened.CheckAsync(default);
            Check(result.Failure?.WireCode == "UPD_REVOKED_OFFERED" && result.Candidate == null &&
                  site.Requests.Count == 1 && reopened.Store.Read("qa")?.Sequence == 101,
                "the site records an authenticated revocation and refuses the withdrawn package");
            Check(reopened.Store.Read("qa")?.RevokedReleases?.Contains("1.3.36") == true,
                "the next check cannot forget the authenticated revocation");
            await ExpectFailure("UPD_KEY_REVOKED", () => reopened.DownloadAsync(promoted, null, default, allowNetworkDownload: false));
        }
        using (var reopened = Open(siteManifest, out _, out var site))
        {
            var result = await reopened.CheckAsync(default);
            Check(result.Failure?.WireCode == "UPD_KEY_REVOKED" && result.Candidate == null && site.Requests.IsEmpty &&
                  reopened.Store.Read("qa") is { Sequence: 101, RevocationSequence: 3 },
                "a previously revoked GitHub signing key blocks the site check");
        }
        Console.WriteLine("MIGA-57 R2 Windows: persisted site retry, cache reuse, sequence, signature and revocation passed");

        UpdateCoordinator Open(byte[] siteResponse, out ProbeHandler github, out ProbeHandler site,
            byte[]? githubResponse = null, byte[]? olderGitHubResponse = null)
        {
            github = PackageProbe(githubResponse ?? githubManifest, redirect: false,
                _ => Task.FromResult(Status(HttpStatusCode.ServiceUnavailable)), olderGitHubResponse);
            site = new ProbeHandler((url, _) => Ok(url.AbsolutePath.EndsWith("/manifest.json") ? siteResponse : bytes));
            return new UpdateCoordinator(options, fixture.Store(options), site, preferences, gitHubHandler: github);
        }
    }

    private static async Task RunSiteRetryWithIdenticalGitHubManifestAsync(Fixture fixture, byte[] bytes)
    {
        var manifest = fixture.Manifest(sequence: 100, packageBytes: bytes);
        var siteAvailable = true;
        var hasAsset = true;
        var assetAvailable = false;
        var githubManifest = manifest;
        var github = new ProbeHandler((url, _) =>
        {
            if (url.Host == "api.github.com")
            {
                var release = Release(1, "qa");
                if (!hasAsset) ((JsonArray)release["assets"]!).RemoveAt(1);
                return Json(new[] { release });
            }
            if (url.AbsolutePath.EndsWith("/manifest.json")) return Ok(githubManifest);
            return assetAvailable ? Ok(bytes) : Status(HttpStatusCode.ServiceUnavailable);
        });
        var site = new ProbeHandler((url, _) => siteAvailable
            ? Ok(url.AbsolutePath.EndsWith("/manifest.json") ? manifest : bytes)
            : Status(HttpStatusCode.ServiceUnavailable));
        var options = fixture.Options(fixture.NewRoot());
        using var client = new UpdateCoordinator(options, fixture.Store(options), site,
            new InMemoryUpdateSourceStore(), gitHubHandler: github);

        var initial = (await client.CheckAsync(default)).Candidate!;
        var initialContext = client.CurrentOffer!.Context;
        var downloaded = await client.DownloadAsync(initial, null, default);
        var authorization = downloaded.Authorization!;
        client.Verifier.VerifyDownloadedArtifact(authorization, downloaded.Path);
        client.Verifier.Record(authorization);
        var promoted = client.PromoteVerifiedFallback(initialContext, initial, authorization, default);
        var siteContext = client.CurrentOffer!.Context;
        Check(downloaded.DownloadedFrom == UpdateDeliverySource.Site &&
              promoted.ManifestSha256 == initial.ManifestSha256 &&
              promoted.Payload.Sequence == initial.Payload.Sequence && siteContext != initialContext,
            "GitHub 503 promotes a site offer authorized by the identical signed manifest");

        var notice = new UpdateNoticeController((DateTimeOffset?)null);
        Check(notice.Evaluate(siteContext.Key, true, Now) == UpdateNoticeDecision.Show &&
              notice.CommitFirstFrame(siteContext.Key, true, Now) == UpdateNoticeCommitResult.Recorded,
            "the site offer is visible on the card after the cancelled installer");
        var requests = github.Requests.Count + site.Requests.Count;
        var cached = await client.DownloadAsync(promoted, null, default, allowNetworkDownload: false);
        client.Verifier.VerifyDownloadedArtifact(promoted, cached.Path);
        Check(cached.Path == downloaded.Path && cached.DownloadedFrom == UpdateDeliverySource.Site &&
              github.Requests.Count + site.Requests.Count == requests,
            "the site retry verifies the same MSI from cache before revalidation");

        siteAvailable = false;
        hasAsset = false;
        var fresh = (await client.CheckAsync(default)).Candidate!;
        var freshOffer = client.CurrentOffer!;
        Check(fresh.FoundAt == UpdateDeliverySource.GitHub && fresh.GitHubPackage == null &&
              client.AcceptsInstallRecheck(siteContext, fresh, default) &&
              github.Requests.Count + site.Requests.Count == requests + 2,
            "identical GitHub metadata reauthorizes cached MSI with neither site access nor a release asset");
        Check(freshOffer.ReplacesContextKey == siteContext.Key &&
              notice.TryReplaceOpenOffer(freshOffer.ReplacesContextKey!, freshOffer.Context.Key) &&
              notice.Evaluate(freshOffer.Context.Key, true, Now) == UpdateNoticeDecision.None &&
              notice.WantsVisible && notice.LastShownAtUtc == Now,
            "the visible card follows the identical GitHub offer with its original presentation time");

        hasAsset = true;
        assetAvailable = true;
        var recovered = (await client.CheckAsync(default)).Candidate!;
        Check(recovered.GitHubPackage != null && client.AcceptsInstallRecheck(siteContext, recovered, default) &&
              !client.AcceptsInstallRecheck(freshOffer.Context, recovered, default),
            "a recovered GitHub asset confirms the identical site offer; GitHub asset identity still binds GitHub consent");

        githubManifest = fixture.Manifest(sequence: 101, packageBytes: bytes);
        var changedManifest = (await client.CheckAsync(default)).Candidate!;
        Check(!client.AcceptsInstallRecheck(siteContext, changedManifest, default),
            "different signed metadata requires new consent even for the same MSI");
        githubManifest = fixture.Manifest(sequence: 102, packageBytes: [1, 2, 3]);
        var changedArtifact = (await client.CheckAsync(default)).Candidate!;
        Check(!client.AcceptsInstallRecheck(siteContext, changedArtifact, default),
            "a different signed MSI cannot inherit the cached install consent");
        client.SaveSiteSource("https://mirror.example.org");
        Check(!client.AcceptsInstallRecheck(siteContext, recovered, default),
            "switching the configured source invalidates the original authorization");
        Console.WriteLine("MIGA-57 R6 Windows: identical signed site retry, GitHub recovery and card revalidation passed");
    }

    private static ProbeHandler PackageProbe(byte[] manifest, bool redirect,
        Func<CancellationToken, Task<HttpResponseMessage>> respond, byte[]? olderManifest = null) => new((url, token) =>
    {
        if (url.Host == "api.github.com")
            return Task.FromResult(Json(olderManifest == null
                ? new[] { Release(1, "qa") }
                : new[] { Release(1, "qa"), Release(2, "old") }));
        if (olderManifest != null && url.AbsolutePath.EndsWith("/old/manifest.json"))
            return Task.FromResult(Ok(olderManifest));
        if (url.AbsolutePath.EndsWith("/manifest.json")) return Task.FromResult(Ok(manifest));
        if (redirect && url.Host == "github.com")
            return Task.FromResult(Redirect(GitHubStorage + GitHubLegacyAssetPath));
        return respond(token);
    }, delayed: true);

    public static void RunGitHubRegistryTest()
    {
        var root = @"SOFTWARE\MIGA\Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            var seedPath = root + @"\Machine\Seed";
            const string ownerOrigin = "https://owner.example.org";
            var options = new UpdateOptions { OfficialOrigin = UpdateOptions.DefaultOfficialOrigin };

            UserUpdateSourceStore OpenStore() => new(
                new RegistryUpdateSourceStore(root + @"\Machine\Selection", seedPath, RegistryHive.CurrentUser),
                new RegistryUpdateSourceStore(root + @"\User\Selection", root + @"\User\UnusedSeed", RegistryHive.CurrentUser));

            var first = OpenStore();
            first.SaveGitHubChoice(options.OfficialOrigin, false);
            Check(first.ReadSelection() == null &&
                  UpdateSourceResolver.Resolve(first, options) is { Priority: UpdateSourcePriority.Default, PreferGitHub: false },
                "the first GitHub preference does not create a site selection");

            var restarted = OpenStore();
            Check(restarted.ReadSelection() == null &&
                  UpdateSourceResolver.Resolve(restarted, options) is { Priority: UpdateSourcePriority.Default, PreferGitHub: false },
                "relaunch preserves the default site and its explicit opt-out");

            using (var seed = Registry.CurrentUser.CreateSubKey(seedPath))
                seed.SetValue("Origin", ownerOrigin);

            restarted = OpenStore();
            Check(restarted.ReadSeed() is { Kind: UpdateSourceKind.Site, Origin: ownerOrigin } &&
                  UpdateSourceResolver.Resolve(restarted, options) is
                      { Origin: ownerOrigin, Priority: UpdateSourcePriority.Seed, PreferGitHub: false },
                "a newer legacy installer seed without Kind still supplies the owner site");

            restarted.SaveSite(ownerOrigin);
            restarted.SaveGitHubChoice("https://OWNER.example.org/", true);
            restarted = OpenStore();
            Check(restarted.ReadGitHubChoice(ownerOrigin) == true, "explicit owner choice persists");
            Check(restarted.ReadGitHubChoice(options.OfficialOrigin) == false, "explicit official opt-out persists");
            Check(restarted.ReadGitHubChoice("https://another.example.org") == null, "other origin has no stored choice");

            restarted.SaveOfficial();
            Check(UpdateSourceResolver.Resolve(OpenStore(), options) is
                      { IsOfficial: true, Priority: UpdateSourcePriority.Selected, PreferGitHub: false },
                "an explicit choice of the official site still overrides the installer seed");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }

        Console.WriteLine("MIGA-56 Windows per-origin registry settings passed");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new Exception(scenario);
    }

    private static async Task ExpectFailure<T>(string code, Func<Task<T>> operation)
    {
        try { _ = await operation(); }
        catch (UpdateFailure error) when (error.WireCode == code) { return; }
        throw new Exception("expected " + code);
    }

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(location) }
    };

    private static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes)
    };

    private static HttpResponseMessage Json(object value) => Ok(JsonSerializer.SerializeToUtf8Bytes(value));

    private const string GitHubReleaseApi = "https://api.github.com/repos/Nspection/miga/releases";
    private const string GitHubReleaseWeb = "https://github.com/Nspection/miga/releases";

    private static JsonObject Release(long id, string tag, bool qa = true, bool draft = false, bool manifest = true) => new()
    {
        ["id"] = id,
        ["tag_name"] = tag,
        ["url"] = $"{GitHubReleaseApi}/{id}",
        ["html_url"] = $"{GitHubReleaseWeb}/tag/{tag}",
        ["prerelease"] = qa,
        ["draft"] = draft,
        ["assets"] = manifest
            ? new JsonArray(Asset(id * 2, tag, "manifest.json"), Asset(id * 2 + 1, tag, QaPackage))
            : new JsonArray(Asset(id * 2 + 1, tag, QaPackage))
    };

    private static JsonObject Asset(long id, string tag, string name) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["url"] = $"{GitHubReleaseApi}/assets/{id}",
        ["browser_download_url"] = $"{GitHubReleaseWeb}/download/{tag}/{name}"
    };

    private static HttpResponseMessage Body(Stream stream) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(stream)
    };

    private sealed class FailingManifestBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("injected body transport failure"));
    }

    private sealed class HangingManifestBody : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            return new ValueTask<int>(pending.Task);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) pending.TrySetResult(0);
            base.Dispose(disposing);
        }
    }

    private sealed class NonSeekableBody(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class InterruptedStream(byte[] bytes, Exception? failure = null) : MemoryStream(bytes[..8])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) :
                ValueTask.FromException<int>(failure ?? new HttpIOException(HttpRequestError.ResponseEnded));
    }

    private sealed class ProbeHandler : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Requests { get; } = new();
        private readonly Func<Uri, CancellationToken, Task<HttpResponseMessage>> send;

        public ProbeHandler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send, bool delayed) => this.send = send;
        public ProbeHandler(Func<Uri, CancellationToken, HttpResponseMessage> send) :
            this((url, token) => Task.FromResult(send(url, token)), false) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            Requests.Enqueue(url);
            Check(request.Headers.Authorization == null, "no updater authorization sent");
            if (url.Host == "release-assets.githubusercontent.com")
                Check(request.Headers.UserAgent.Count == 0 && !request.Headers.Contains("X-GitHub-Api-Version"),
                    "API headers are not forwarded to GitHub asset storage");
            return send(url, cancellationToken);
        }
    }
}
