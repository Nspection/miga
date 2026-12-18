using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MIGA_Agent.Views.Dialogs;

internal enum OwnerLoginState
{
    Available,
    Invalid,
    Taken,
    Error,
}

/// <summary>
/// MIGA-11 §2.2: first-owner login/password rules shared by the dialog, the window and the
/// server contract. Passwords are measured in UTF-8 bytes (12–72), never in characters.
/// </summary>
internal static class SiteOwnerRules
{
    internal const string LoginHint =
        "От 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание.";

    internal const string PasswordHint =
        "От 12 до 72 байт. Пароль не попадёт в журнал, трекер и команды и не сохраняется в приложении.";

    internal static string GenerateLogin() =>
        "owner-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5));

    // 24 random bytes in Base64 = 32 ASCII characters.
    internal static string GeneratePassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    internal static int LoginCharacterCount(string? login)
    {
        if (string.IsNullOrEmpty(login)) return 0;
        var count = 0;
        foreach (var _ in login.EnumerateRunes()) count++;
        return count;
    }

    internal static bool ValidLogin(string? login)
    {
        if (string.IsNullOrEmpty(login)) return false;
        var count = 0;
        foreach (var rune in login.EnumerateRunes())
        {
            count++;
            if (count > 64) return false;
            if (!Rune.IsLetter(rune) && !Rune.IsNumber(rune) &&
                rune.Value != '_' && rune.Value != '.' && rune.Value != '-') return false;
        }
        return count is >= 3 and <= 64;
    }

    internal static int PasswordByteCount(string? password) =>
        string.IsNullOrEmpty(password) ? 0 : Encoding.UTF8.GetByteCount(password);

    internal static bool ValidPassword(string? password) =>
        PasswordByteCount(password) is >= 12 and <= 72;

    internal static string? LoginError(string? login)
    {
        var length = LoginCharacterCount(login);
        if (length is < 3 or > 64) return "Логин: от 3 до 64 символов.";
        if (!ValidLogin(login))
            return "Логин может содержать только буквы, цифры, точку, дефис и подчёркивание.";
        return null;
    }

    internal static string? PasswordError(string? password) =>
        ValidPassword(password) ? null : "Пароль: от 12 до 72 байт.";

    internal static OwnerLoginState ParseAvailability(JsonElement root)
    {
        var state = root.TryGetProperty("state", out var stateElement) &&
                    stateElement.ValueKind == JsonValueKind.String
            ? stateElement.GetString()
            : null;
        var available = root.TryGetProperty("available", out var availableElement) &&
                        availableElement.ValueKind == JsonValueKind.True;
        return state switch
        {
            "available" => OwnerLoginState.Available,
            "invalid" => OwnerLoginState.Invalid,
            "taken" => OwnerLoginState.Taken,
            _ => available ? OwnerLoginState.Available : OwnerLoginState.Error,
        };
    }

    internal static string AvailabilityError(OwnerLoginState state) => state switch
    {
        OwnerLoginState.Taken => "Этот логин уже занят. Выберите другой.",
        OwnerLoginState.Invalid =>
            "Логин может содержать только буквы, цифры, точку, дефис и подчёркивание.",
        _ => "Не удалось проверить логин. Повторите.",
    };
}
