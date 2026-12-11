namespace Miga.UpdateManifest;

/// <summary>Stable wire codes from ARCH-A-SECURITY §6 and the test matrix §11.</summary>
public enum UpdateErrorCode
{
    None = 0,
    UpdTls,
    UpdFetch,
    UpdEnvelope,
    UpdBase64,
    UpdKeyUnknown,
    UpdKeyInvalid,
    UpdSigInvalid,
    UpdCanonical,
    UpdSchema,
    UpdChannel,
    UpdSequence,
    UpdNotYet,
    UpdExpired,
    UpdRevoked,
    UpdKeyRevoked,
    UpdPlatform,
    UpdApplicability,
    UpdDowngrade,
    UpdUrl,
    UpdSize,
    UpdHash,
    UpdInstallBusy,
    UpdState,
    IoError,
    /// <summary>MIGA-1: DNS/TCP/TLS/timeout to the configured source site (404/410 is UpdNoManifest).</summary>
    UpdSourceUnreachable,
    /// <summary>MIGA-1: HTTP 404/410/empty body at the fixed v2 manifest path.</summary>
    UpdNoManifest
}

public static class UpdateErrorCodeExtensions
{
    public static string ToWire(this UpdateErrorCode code) => code switch
    {
        UpdateErrorCode.None => "OK",
        UpdateErrorCode.UpdTls => "UPD_TLS",
        UpdateErrorCode.UpdFetch => "UPD_FETCH",
        UpdateErrorCode.UpdEnvelope => "UPD_ENVELOPE",
        UpdateErrorCode.UpdBase64 => "UPD_BASE64",
        UpdateErrorCode.UpdKeyUnknown => "UPD_KEY_UNKNOWN",
        UpdateErrorCode.UpdKeyInvalid => "UPD_KEY_INVALID",
        UpdateErrorCode.UpdSigInvalid => "UPD_SIG_INVALID",
        UpdateErrorCode.UpdCanonical => "UPD_CANONICAL",
        UpdateErrorCode.UpdSchema => "UPD_SCHEMA",
        UpdateErrorCode.UpdChannel => "UPD_CHANNEL",
        UpdateErrorCode.UpdSequence => "UPD_SEQUENCE",
        UpdateErrorCode.UpdNotYet => "UPD_NOT_YET",
        UpdateErrorCode.UpdExpired => "UPD_EXPIRED",
        UpdateErrorCode.UpdRevoked => "UPD_REVOKED",
        UpdateErrorCode.UpdKeyRevoked => "UPD_KEY_REVOKED",
        UpdateErrorCode.UpdPlatform => "UPD_PLATFORM",
        UpdateErrorCode.UpdApplicability => "UPD_APPLICABILITY",
        UpdateErrorCode.UpdDowngrade => "UPD_DOWNGRADE",
        UpdateErrorCode.UpdUrl => "UPD_URL",
        UpdateErrorCode.UpdSize => "UPD_SIZE",
        UpdateErrorCode.UpdHash => "UPD_HASH",
        UpdateErrorCode.UpdInstallBusy => "UPD_INSTALL_BUSY",
        UpdateErrorCode.UpdState => "UPD_STATE",
        UpdateErrorCode.IoError => "UPD_IO",
        UpdateErrorCode.UpdSourceUnreachable => "UPD_SOURCE_UNREACHABLE",
        UpdateErrorCode.UpdNoManifest => "UPD_NO_MANIFEST",
        _ => "UPD_INTERNAL"
    };
}

public sealed class UpdateManifestException : Exception
{
    public UpdateManifestException(UpdateErrorCode code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;

    public UpdateErrorCode Code { get; }
}
