# Common signer for the original site layout and the per-origin GitHub ZIP.
function New-MigaSiteBundle {
    param(
        [string]$Cli, [string]$KeyFile, [string]$KeyId, [string]$Out,
        [string]$Channel, [long]$Sequence, [string]$Release, [string]$SiteOrigin,
        [string]$ManifestSha256, [array]$Installers
    )
    $bundle = [ordered]@{
        schema = 1
        purpose = 'miga-site-bundle-v1'
        product = 'miga'
        channel = $Channel
        # B6: one release counter. The site-bundle sequence is the signed manifest
        # sequence; miga-mirror rejects a mismatch instead of accepting a second counter.
        sequence = $Sequence
        release = $Release
        origin = $SiteOrigin
        update_manifest_sha256 = $ManifestSha256
        installers = $installers
        generated_at = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
        not_before = ([DateTimeOffset]::UtcNow.AddMinutes(-5)).ToString('yyyy-MM-ddTHH:mm:ssZ')
        not_after = ([DateTimeOffset]::UtcNow.AddDays(30)).ToString('yyyy-MM-ddTHH:mm:ssZ')
        key_id = $KeyId
    }
    $bundlePath = Join-Path $out 'site-bundle.json'
    $bundlePayload = Join-Path $out '.site-bundle-payload.json'
    $bundle | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $bundlePayload -Encoding utf8
    & $Cli sign-generic --key $KeyFile --in $bundlePayload --out $bundlePath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'site-bundle signing failed' }
    Remove-Item -LiteralPath $bundlePayload -Force
    return $bundlePath
}
