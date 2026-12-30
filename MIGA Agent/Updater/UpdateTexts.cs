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
        public UpdateFailure(string wireCode, string userText, string? detail = null, Exception? inner = null, int? httpStatus = null)
            : base(detail ?? userText, inner)
        {
            WireCode = wireCode;
            UserText = userText;
            HttpStatus = httpStatus;
        }

        public int? HttpStatus { get; }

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

        public static string FoundAt(UpdateDeliverySource source) =>
            source == UpdateDeliverySource.GitHub ? "Найдено на GitHub" : "Найдено на выбранном сайте";

        public static string DownloadedFrom(UpdateDeliverySource source) => source switch
        {
            UpdateDeliverySource.GitHub => "Файл скачан с GitHub.",
            UpdateDeliverySource.Site => "Файл скачан с выбранного сайта.",
            _ => "Файл взят из кэша. Источник прежней загрузки неизвестен."
        };

        public static string CardDetail(string? releaseVersion) =>
            $"{(string.IsNullOrEmpty(releaseVersion) ? "Версия неизвестна" : releaseVersion)} · проверка и установка";

        public static string InstalledVersion(string? releaseVersion) =>
            string.IsNullOrEmpty(releaseVersion) ? "Версия неизвестна" : $"Установлена версия {releaseVersion}";

        /// <summary>D1: the channel is shown once, in the source block; the build line has no channel.</summary>
        public static string BuildLine(string? exeVersion) =>
            $"Сборка приложения {exeVersion ?? "неизвестна"}";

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
        public const string OfferChanged = "Условия обновления изменились. Установка не начата. Проверьте обновления ещё раз.";
        public const string OperationInProgress = "Обновление уже выполняется. Дождитесь его завершения или отмены.";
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

        // DESIGNER §3.4 / UI_ACCEPTANCE: the up-to-date line starts with «У вас последняя версия».
        public static string UpToDate(string? releaseVersion) =>
            $"У вас последняя версия {releaseVersion ?? "MIGA"}.";

        public static string Available(string version) => $"Доступна версия {version}";

        public static string Meta(long sizeBytes, DateTimeOffset manifestDate) =>
            $"{FormatSize(sizeBytes)} · {manifestDate.ToLocalTime().ToString("d MMMM yyyy", Ru)}";

        public static string UpdateButton(string version) => $"Обновить до {version}";

        public static string ConfirmTitle(string version) => $"Обновить MIGA до {version}?";

        /// <summary>
        /// The install confirmation message. When the exact verified package is already in
        /// the cache the v2 text says so instead of promising a download. The warnings are
        /// identical in both branches.
        /// </summary>
        public static string ConfirmMessage(long sizeBytes, bool pendingReboot, bool packageCached = false)
        {
            var text = (packageCached ? PackageAlreadyDownloaded : $"Скачается {FormatSize(sizeBytes)}.") + "\n" +
                       "MIGA закроется на 1–2 минуты.\n" +
                       VpnUpdateWarning + "\n" +
                       "Настройки, приглашения и маршруты сохранятся.";
            if (pendingReboot)
                text += "\nWindows ожидает перезагрузки — после установки может потребоваться ещё одна.";
            return text;
        }

        public const string PackageAlreadyDownloaded = "Пакет уже скачан.";
        public const string VpnUpdateWarning = "Во время обновления VPN может временно отключиться.";
        public const string ConfirmAccept = "Скачать и установить";
        public const string ConfirmAcceptCached = "Установить";

        /// <summary>Explicit action label for the confirmation: install only vs download and install.</summary>
        public static string ConfirmAcceptFor(bool packageCached) => packageCached ? ConfirmAcceptCached : ConfirmAccept;

        /// <summary>Shown when the cached package disappeared after a consent to install only.</summary>
        public const string PackageCacheLost =
            "Пакет обновления больше не найден в кэше. Загрузка не начата — подтвердите её ещё раз.";

        public static string Downloading(long received, long total) =>
            $"Скачиваем {FormatSize(received).Replace(" МБ", "")} из {FormatSize(total)}…";

        public const string TunnelKeepsRunning = "Туннель продолжает работать.";

        public const string SecondSession = "MIGA уже открыта в другом сеансе Windows. Закройте её там и повторите обновление.";
        public const string UnsavedChanges = "Есть неприменённые изменения. Примените их — во время обновления MIGA закроется.";

        public static string NotEnoughSpace(long required, long available) =>
            $"Недостаточно места. Нужно {FormatSize(required)}, свободно {FormatSize(available)}.";

        public static string Success(string version) => $"MIGA обновлена до {version}";
        public const string TunnelWasOff = "Туннель был отключён на время обновления.";
        public const string TunnelRestored = "Настройки и маршруты сохранены. Туннель восстановлен.";
        public const string WaitForTunnelBeforeInstall = "Не удалось определить состояние туннеля. Проверьте его на главном экране и повторите обновление.";
        public const string TunnelChangedBeforeInstall = "Состояние VPN изменилось. Установка отменена. Проверьте подключение и повторите обновление.";
        public const string RebootRequired = "Обновление установлено. Для работы туннеля нужна перезагрузка.";
        public const string RebootInitiated = "Установщик уже инициировал перезагрузку Windows.";
        public const string RestartServiceButton = "Перезапустить службу";
        public const string RestartServiceFromUpdates = "В окне обновления нажмите «Перезапустить службу». Windows запросит права администратора.";
        public const string RestartServiceBeforeReboot = "Установщик запросил перезагрузку. Сейчас можно попробовать перезапустить службу с правами администратора. Запрос перезагрузки Windows сохранится.";
        public const string ServiceRestartedRebootPending = "Служба перезапущена. Запрос перезагрузки Windows сохранён.";
        public const string NotAvailableUntilReboot = "Доступно после перезагрузки";

        public static string InstallFailed(string? fromVersion = null) =>
            string.IsNullOrEmpty(fromVersion)
                ? "Установка не завершилась. MIGA осталась прежней версии. Нажмите «Повторить обновление» или откройте журнал."
                : $"Установка не завершилась. MIGA осталась прежней версии {fromVersion}. Нажмите «Повторить обновление» или откройте журнал.";

        public static string Cancelled(string? fromVersion) =>
            $"Установка отменена. MIGA работает в прежней версии {fromVersion ?? ""}. Можно повторить.".Replace("  ", " ").Replace(" .", ".");

        public const string GuiTimeout = "Установка не началась: MIGA не закрылась вовремя. Закройте MIGA и повторите.";
        public const string InstallerHandshakeTimeout = "Установщик MSI не подтвердил готовность вовремя. Повторите обновление.";
        public const string InstallerGuardUnavailable = "Не удалось проверить состояние предыдущего запуска MSI. Откройте журнал обновления.";
        public const string PreviousInstallerRunning = "Предыдущий запуск установщика ещё не завершился. Дождитесь завершения и повторите обновление.";
        public const string Busy = "Windows занята другой установкой. Установка не начата — дождитесь завершения и нажмите «Повторить обновление».";
        public const string LogMissing = "Журнал обновления не найден. Откройте журнал приложения в разделе «Диагностика».";
        public const string DefenderRemoved = "Windows Defender удалил файл обновления. Установка не начата.";
        public const string FilesMismatch = "Файлы установленной версии не совпадают с пакетом. Откройте журнал и запустите полный MSI этой версии для восстановления.";

        public static string NoCompatiblePackage(string? releaseVersion) =>
            $"Для версии {releaseVersion ?? "MIGA"} нет подходящего пакета обновления. Установите полный пакет с сайта MIGA.";

        public const string Network = "Не удалось проверить обновления: нет связи с сервером. Проверьте подключение к интернету.";
        public const string Tls = "Не удалось установить защищённое соединение с сервером обновлений. Повторите позже.";

        // ---- MIGA-1: update source (D3/D9/D10, 04-UX §3.2/§3.6) --------------------
        /// <summary>UPD_SOURCE_UNREACHABLE: the site the user (or installer) chose does not answer.</summary>
        public const string SourceUnreachable =
            "Сайт источника недоступен. Проверьте подключение к интернету или верните источник по умолчанию.";
        /// <summary>UPD_NO_MANIFEST: HTTP 404/410/empty body at the fixed manifest path.</summary>
        public const string NoManifest =
            "На сайте нет данных об обновлениях MIGA. Проверьте адрес или верните источник по умолчанию.";
        public const string SourceTls =
            "Не удалось установить защищённое соединение с сайтом источника. Повторите позже.";
        public const string SourceBusy = "Сайт обновлений временно перегружен. Повторите проверку позже.";
        public const string SourceRetryButton = "Повторить";
        public const string SourceRedirect = "Сайт перенаправляет на другой адрес. Такой источник не принимается.";
        public const string SourceSignature = "Подпись данных об обновлении не подтверждена.";
        public const string SourceStale = "Данные на сайте устарели: на нём выпуск старше уже проверенного.";
        public const string SourceChannel = "Сайт отдаёт обновления другого канала.";
        public const string SourceWindow = "Данные на сайте недействительны по сроку. Повторите позже.";
        public const string SourceRevoked = "Обновление отозвано издателем. Установка не начнётся.";
        public const string SourceNoPlatform = "На сайте нет обновлений для этой платформы.";
        public const string SourceArtifact = "Файл обновления на сайте не подходит или повреждён.";
        public const string SourceNotChanged = "Источник не изменён.";
        public const string SourceCheckFailed = "Не удалось проверить обновления. Повторите попытку.";
        public const string SourceCheckCancelled = "Проверка отменена.";
        public const string SourceOfficialName = "Сайт обновлений";
        public static string SourceOwnerName(string host) => $"Сайт владельца: {host}";
        public const string SourceChannelLine = "Канал {0} (из сборки приложения)";
        public const string SourceKindSeed = "Источник задан установщиком этого сайта. Его можно изменить.";
        public const string SourceKindSelected = "Источник выбран вручную.";
        public const string SourceKindSelectedOfficial =
            "Выбран вручную. Источник из установщика больше не используется.";
        public const string SourceKindDefault = "Источник по умолчанию.";
        public const string SourceKindSavedOverSeed =
            "Сохранён выбранный источник. Предложение установщика не применяется.";
        public const string DailyHint =
            "MIGA проверяет обновления при запуске и раз в сутки, пока открыта. Скачивание начинается только после вашего согласия.";
        public const string ChangeSourceButton = "Изменить…";
        public const string ResetSourceButton = "Вернуть по умолчанию";
        public const string CheckNowButton = "Проверить сейчас";
        public const string SourceTitle = "Источник обновлений";
        public const string SourceAlreadySelected = "Этот источник уже используется. Изменения не требуются";
        public const string SourceIsOfficial = "Источник по умолчанию выбирается кнопкой «Вернуть по умолчанию».";
        public const string SourceSaved = "Источник обновлений сохранён.";
        public const string SourceChecked = "Источник проверен. Можно сохранить.";
        public const string SourceCheckNotRun = "Проверка ещё не выполнялась.";
        public const string SourceCheckRunning = "Проверяем источник…";
        public const string SourceResetTitle = "Вернуть источник по умолчанию?";
        public const string SourceResetMessage =
            "Для проверки обновлений будет использоваться «Сайт обновлений». Сайт владельца будет забыт. Выбор сохранится после перезапуска.";
        public const string SourceResetAccept = "Вернуть";
        public const string SourceRestoreTitle = "Изменить источник обновлений";
        public const string SourceIntro =
            "Введите адрес сайта с обновлениями MIGA. MIGA проверит HTTPS, подпись и версию, прежде чем сохранить источник.";
        public const string SourceAddressLabel = "Адрес сайта";
        public const string SourceAddressHint = "Только адрес сайта: без пути, параметров и пароля. Если порт не указан, используется 443.";
        public const string SourceCheckSectionTitle = "Проверка источника";
        public const string SourceCheckButton = "Проверить";
        public const string SourceCancelCheckButton = "Отменить проверку";
        public const string SourceSaveButton = "Сохранить";
        public const string SourceIpWarning =
            "Для IP-адреса сертификат обычно действует недолго. Попросите владельца настроить домен.";

        // Origin input validation (04-UX §3.6; the client rules are shared with the Android client).
        public const string OriginEmpty = "Введите адрес сайта.";
        public const string OriginSchemeRequired = "Адрес должен начинаться с https://.";
        public const string OriginHttpNotAllowed = "Обновления принимаются только по HTTPS. Замените http:// на https://.";
        public const string OriginUserInfo = "В адресе не должно быть имени пользователя и пароля.";
        public const string OriginPathNotAllowed = "Укажите только адрес сайта — без пути, параметров и #.";
        public const string OriginPort = "Укажите стандартный порт 443 или не указывайте порт.";
        public const string OriginLocal = "Укажите адрес сайта в интернете, а не локальный или служебный адрес.";
        public const string OriginTooLong = "Адрес слишком длинный.";
        public const string OriginMalformed = "Адрес сайта указан неверно.";

        // Preflight steps and errors (04-UX §3.3/§3.6).
        public const string PreflightTlsStep = "Защищённое соединение (HTTPS)";
        public const string PreflightManifestStep = "Манифест обновлений";
        public const string PreflightSignatureStep = "Подпись обновления";
        public const string PreflightWindowStep = "Канал и время публикации";
        public const string PreflightArtifactStep = "Файл обновления";
        public const string PreflightWaiting = "ожидание";
        public const string PreflightRunning = "проверяем…";
        public const string PreflightDone = "готово";
        public const string PreflightFailedStatus = "ошибка";
        public const string PreflightSkipped = "пропущено";
        public const string PreflightUnreachable = "Сайт не отвечает. Проверьте адрес и подключение к интернету.";
        public const string PreflightTls = "Сертификат сайта недействителен, истёк или не является доверенным.";
        public const string PreflightRedirect = "Сайт перенаправляет на другой адрес. Такой источник не принимается.";
        public const string PreflightNoManifest = "По этому адресу нет данных об обновлениях MIGA.";
        public const string PreflightBadManifest = "Сайт вернул файл, который не является манифестом обновлений MIGA.";
        public const string PreflightSignature = "Подпись данных об обновлении не подтверждена. Источник не сохранён.";
        public const string PreflightChannel = "Сайт публикует другой канал обновлений.";
        public const string PreflightExpired = "Данные на сайте недействительны по сроку.";
        public const string PreflightStale = "Данные на сайте устарели: на нём выпуск старше уже проверенного.";
        public const string PreflightSequenceConflict =
            "Манифест на сайте изменён без увеличения номера выпуска. Источник не сохранён.";
        public const string PreflightRevoked = "Обновление или ключ подписи отозваны издателем. Источник не сохранён.";
        public const string PreflightNoPlatform = "На сайте нет обновлений для этой платформы (Windows).";
        public const string PreflightArtifact = "Файл обновления на сайте недоступен или не совпадает с подписанным манифестом.";

        // Settings entry (DESIGNER §6.1, D5 priority).
        public static string EntryAvailable(string version) => $"Доступна версия {version}";
        public const string GitHubWindowNoUpdate = "В проверенных выпусках GitHub обновлений нет.";

        public static string EntryUpToDate(DateTimeOffset? checkedAt) =>
            checkedAt is { } value ? $"Обновлений нет · проверено сегодня в {value.ToLocalTime():HH:mm}" : "Обновлений нет";
        public const string EntryFailed = "Проверка не удалась · источник не изменён";
        public const string EntryNever = "Проверка ещё не выполнялась";
        public const string EntryChecking = "Проверяем обновления…";
        public const string EntryRebootRequired = "Требуется перезагрузка";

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
        public const string TunnelNotRestored =
            "Служба MIGA не подтвердила состояние туннеля и применение настроек. Для диагностики откройте журнал обновления и проверьте состояние туннеля на главном экране.";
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
            UpdateErrorCode.UpdSourceUnreachable => SourceUnreachable,
            UpdateErrorCode.UpdNoManifest => NoManifest,
            _ => Authenticity
        };

        /// <summary>Wire-code → user text for checks performed by the client itself (not the codec).</summary>
        public static string ForWireCode(string? wireCode) => wireCode switch
        {
            null or "OK" => "",
            "UPD_SOURCE_UNREACHABLE" => SourceUnreachable,
            "UPD_NO_MANIFEST" => NoManifest,
            "UPD_TLS" => SourceTls,
            "UPD_URL" => SourceRedirect,
            "UPD_ENVELOPE" or "UPD_BASE64" or "UPD_KEY_UNKNOWN" or "UPD_KEY_INVALID" or "UPD_SIG_INVALID"
                or "UPD_CANONICAL" or "UPD_SCHEMA" => SourceSignature,
            "UPD_SEQUENCE" or "UPD_SEQUENCE_CONFLICT" => SourceStale,
            "UPD_CHANNEL" => SourceChannel,
            "UPD_NOT_YET" or "UPD_EXPIRED" => SourceWindow,
            "UPD_REVOKED" or "UPD_KEY_REVOKED" or "UPD_REVOKED_OFFERED" => SourceRevoked,
            "UPD_PLATFORM" or "UPD_APPLICABILITY" or "UPD_DOWNGRADE" => SourceNoPlatform,
            "UPD_SIZE" or "UPD_HASH" => SourceArtifact,
            "UPD_CACHE_LOST" => PackageCacheLost,
            _ => SourceCheckFailed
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
