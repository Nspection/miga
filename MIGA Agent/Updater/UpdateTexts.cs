using System;
using System.Globalization;
using Miga.UpdateManifest;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// A fail-closed update error with a stable wire code (journal) and a Russian
    /// user-facing text from DESIGNER-UX.md §5.1.
    /// </summary>
    public sealed class UpdateFailure : Exception
    {
        public UpdateFailure(string wireCode, string userText, string? detail = null, Exception? inner = null)
            : base(detail ?? userText, inner)
        {
            WireCode = wireCode;
            UserText = userText;
        }

        public string WireCode { get; }

        public string UserText { get; }

        public static UpdateFailure FromManifest(UpdateErrorCode code, string detail) =>
            new(code.ToWire(), UpdateTexts.ForCode(code), detail);

        public static UpdateFailure FromCode(string wireCode, string userText, string? detail = null) =>
            new(wireCode, userText, detail);
    }

    /// <summary>Russian strings and state texts from DESIGNER-UX.md (W-T01…W-T33).</summary>
    public static class UpdateTexts
    {
        private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

        public static string CardDetail(string? releaseVersion) =>
            $"{(string.IsNullOrEmpty(releaseVersion) ? "Версия неизвестна" : releaseVersion)} · проверка и установка";

        public static string InstalledVersion(string? releaseVersion) =>
            string.IsNullOrEmpty(releaseVersion) ? "Версия неизвестна" : $"Установлена версия {releaseVersion}";

        public static string BuildLine(string? exeVersion, string channel) =>
            $"Сборка приложения {exeVersion ?? "неизвестна"} · канал {channel.ToUpperInvariant()}";

        public static string CheckedAt(DateTimeOffset? checkedAt)
        {
            if (checkedAt is not { } value) return "Проверка ещё не выполнялась";
            var local = value.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            return local.Date == today
                ? $"Проверено сегодня в {local:HH:mm}"
                : $"Проверено {local:d MMMM yyyy} в {local:HH:mm}";
        }

        public const string Checking = "Проверяем обновления…";
        public const string Verifying = "Проверяем файл…";
        public const string RetryingCached = "Повторяем установку проверенного пакета…";
        public const string RetryCancelled = "Повтор отменён. Установка не начата.";
        public const string Installing = "Устанавливаем. MIGA закроется на 1–2 минуты и вернётся сама.";
        public const string DoNotCloseInstaller = "Не закрывайте окно установки.";
        public const string ImportantUpdate = "Важное обновление";
        public const string CloseBanner = "Закрыть";
        public const string CheckButton = "Проверить обновления";
        public const string CheckAgainButton = "Проверить снова";
        public const string DetailsButton = "Подробнее";
        public const string CancelButton = "Отмена";
        public const string CancelDownloadButton = "Отменить загрузку";
        public const string RetryButton = "Повторить";
        public const string RetryUpdateButton = "Повторить обновление";
        public const string OpenLogButton = "Открыть журнал";
        public const string UnderstoodButton = "Понятно";
        public const string ApplyChangesButton = "Применить изменения";
        public const string LaterButton = "Позже";
        public const string RebootNowButton = "Перезагрузить сейчас";
        public const string ConnectTunnelButton = "Подключить туннель";

        public static string UpToDate(string? releaseVersion) =>
            $"Обновлений нет. Установлена последняя версия {releaseVersion ?? "MIGA"}.";

        public static string Available(string version) => $"Доступна версия {version}";

        public static string Meta(long sizeBytes, DateTimeOffset manifestDate) =>
            $"{FormatSize(sizeBytes)} · {manifestDate.ToLocalTime().ToString("d MMMM yyyy", Ru)}";

        public static string UpdateButton(string version) => $"Обновить до {version}";

        public static string ConfirmTitle(string version) => $"Обновить MIGA до {version}?";

        public static string ConfirmMessage(long sizeBytes, bool tunnelActive, bool pendingReboot)
        {
            var text = $"Скачается {FormatSize(sizeBytes)}.\n" +
                       "MIGA закроется на 1–2 минуты.\n";
            if (tunnelActive) text += "Туннель прервётся.\n";
            text += "Настройки, приглашения и маршруты сохранятся.";
            if (pendingReboot)
                text += "\nWindows ожидает перезагрузки — после установки может потребоваться ещё одна.";
            return text;
        }

        public const string ConfirmAccept = "Скачать и установить";

        public static string Downloading(long received, long total) =>
            $"Скачиваем {FormatSize(received).Replace(" МБ", "")} из {FormatSize(total)}…";

        public const string TunnelKeepsRunning = "Туннель продолжает работать.";

        public const string SecondSession = "MIGA уже открыта в другом сеансе Windows. Закройте её там и повторите обновление.";
        public const string UnsavedChanges = "Есть неприменённые изменения. Примените их — во время обновления MIGA закроется.";

        public static string NotEnoughSpace(long required, long available) =>
            $"Недостаточно места. Нужно {FormatSize(required)}, свободно {FormatSize(available)}.";

        public static string Success(string version) => $"MIGA обновлена до {version}";
        public const string TunnelWasOff = "Туннель был отключён на время обновления.";
        public const string RebootRequired = "Обновление установлено. Для работы туннеля нужна перезагрузка.";
        public const string NotAvailableUntilReboot = "Доступно после перезагрузки";

        public static string InstallFailed(string? fromVersion = null) =>
            string.IsNullOrEmpty(fromVersion)
                ? "Установка не завершилась. MIGA осталась прежней версии. Нажмите «Повторить обновление» или откройте журнал."
                : $"Установка не завершилась. MIGA осталась прежней версии {fromVersion}. Нажмите «Повторить обновление» или откройте журнал.";

        public static string Cancelled(string? fromVersion) =>
            $"Установка отменена. MIGA работает в прежней версии {fromVersion ?? ""}. Можно повторить.".Replace("  ", " ").Replace(" .", ".");

        public const string GuiTimeout = "Установка не началась: MIGA не закрылась вовремя. Закройте MIGA и повторите.";
        public const string Busy = "Windows занята другой установкой. Установка не начата — дождитесь завершения и нажмите «Повторить обновление».";
        public const string LogMissing = "Журнал обновления не найден. Откройте журнал приложения в разделе «Диагностика».";
        public const string DefenderRemoved = "Windows Defender удалил файл обновления. Установка не начата.";
        public const string FilesMismatch = "Файлы установленной версии не совпадают с пакетом. Откройте журнал и запустите полный MSI этой версии для восстановления.";

        public static string NoCompatiblePackage(string? releaseVersion) =>
            $"Для версии {releaseVersion ?? "MIGA"} нет подходящего пакета обновления. Установите полный пакет с сайта MIGA.";

        public const string Network = "Не удалось проверить обновления: нет связи с сервером. Проверьте подключение к интернету.";
        public const string Tls = "Не удалось установить защищённое соединение с сервером обновлений. Повторите позже.";
        public const string Authenticity = "Подлинность данных об обновлении не подтверждена. Установка не начата.";
        public const string Stale = "Данные об обновлении устарели. Проверьте обновления ещё раз.";
        public const string SequenceConflict =
            "Манифест изменён без увеличения версии. Обновление отменено по требованию безопасности.";
        public const string DirectoryUntrusted =
            "Каталог обновлений имеет небезопасные права доступа. Обновление отключено до устранения причины.";
        public const string ServiceNotStarted =
            "Файлы обновления установлены, но служба MIGA не запустилась. Перезагрузите Windows и проверьте состояние службы.";
        public const string RollbackServiceNotStarted =
            "Служба MIGA не запустилась после прерванного обновления. Откройте журнал обновления для диагностики.";
        public const string ReleaseRevokedOffered =
            "Предлагаемая версия обновления отозвана. Установка не начата. Установите исправленную версию с сайта MIGA.";
        public const string ReleaseRevokedBoth =
            "И установленная, и предлагаемая версии отозваны. Обновление недоступно, обратитесь в поддержку.";
        public const string ContradictoryRevocation =
            "Данные обновления противоречивы: отзыв вместе с предложением релиза. Установка отменена.";
        public const string InstalledRevoked =
            "Установленная версия отозвана. Исправленная версия пока недоступна. Обратитесь в поддержку.";
        public const string Paused = "Выпуск обновлений временно приостановлен.";
        public const string InstalledReleaseRevokedNote =
            "Установленная версия отозвана. Доступно исправленное обновление.";
        public const string RevokedSigningKey =
            "Подпись обновления отозвана. Установка не начата. Проверьте обновления ещё раз.";
        public const string RecoveryUnavailable =
            "Не удалось запустить восстановление после установки. Установка отменена, MIGA остаётся открытой.";
        public const string RecoveryPrepare =
            "Не удалось подготовить восстановление после установки. Установка отменена, MIGA остаётся открытой.";
        public const string RecoveryAccess =
            "Нет доступа к процессу установки для контроля завершения. Установка отменена, MIGA остаётся открытой.";
        public const string RecoveryPid =
            "Процесс установки не найден для контроля завершения. Установка отменена, MIGA остаётся открытой.";
        public const string RecoveryWait =
            "Не удалось дождаться завершения установки. Установка отменена, MIGA остаётся открытой.";
        public const string RecoveryReadyTimeout =
            "Восстановление не подтвердило готовность вовремя. Установка отменена, MIGA остаётся открытой.";
        public const string RecoveryResultFailed =
            "Восстановление после установки не завершилось. Проверьте состояние службы MIGA.";
        public const string RecoveryWaitTimeout =
            "Установка не завершилась за отведённое время. Проверьте состояние службы MIGA и повторите обновление.";
        public const string ServiceMissing =
            "Служба MIGA не найдена после установки. Выполните ремонт установщика (msiexec /fa) и повторите обновление.";
        public const string Corrupt = "Файл обновления повреждён: проверка целостности не прошла. Файл удалён, установка не начата.";
        public const string WrongPackage = "Файл обновления не подходит для этой версии MIGA. Установка не начата.";
        public const string StateDivergence = "Не удалось проверить состояние обновлений. Повторите попытку.";
        public const string FileWriteFailed =
            "Не удалось сохранить файл обновления. Проверьте свободное место и права на каталог обновлений.";

        public static string ForCode(UpdateErrorCode code) => code switch
        {
            UpdateErrorCode.UpdTls => Tls,
            UpdateErrorCode.UpdFetch => Network,
            UpdateErrorCode.UpdEnvelope => Authenticity,
            UpdateErrorCode.UpdBase64 => Authenticity,
            UpdateErrorCode.UpdKeyUnknown => Authenticity,
            UpdateErrorCode.UpdKeyInvalid => Authenticity,
            UpdateErrorCode.UpdSigInvalid => Authenticity,
            UpdateErrorCode.UpdCanonical => Authenticity,
            UpdateErrorCode.UpdSchema => Authenticity,
            UpdateErrorCode.UpdChannel => Stale,
            UpdateErrorCode.UpdSequence => Stale,
            UpdateErrorCode.UpdNotYet => Stale,
            UpdateErrorCode.UpdExpired => Stale,
            UpdateErrorCode.UpdRevoked => Stale,
            UpdateErrorCode.UpdKeyRevoked => Stale,
            UpdateErrorCode.UpdPlatform => NoCompatiblePackageText,
            UpdateErrorCode.UpdApplicability => NoCompatiblePackageText,
            UpdateErrorCode.UpdDowngrade => NoCompatiblePackageText,
            UpdateErrorCode.UpdUrl => Authenticity,
            UpdateErrorCode.UpdSize => Corrupt,
            UpdateErrorCode.UpdHash => Corrupt,
            UpdateErrorCode.UpdInstallBusy => Busy,
            UpdateErrorCode.UpdState => StateDivergence,
            _ => Authenticity
        };

        private const string NoCompatiblePackageText = "Для этой версии MIGA нет подходящего пакета обновления. Установите полный пакет с сайта MIGA.";

        public static string FormatSize(long bytes)
        {
            if (bytes < 0) bytes = 0;
            var megabytes = bytes / (1024.0 * 1024.0);
            return megabytes >= 10
                ? string.Format(Ru, "{0:0} МБ", megabytes)
                : string.Format(Ru, "{0:0.0} МБ", megabytes);
        }

        public static string FormatGigabytes(long bytes) =>
            string.Format(Ru, "{0:0.0} ГБ", bytes / (1024.0 * 1024.0 * 1024.0));
    }
}
