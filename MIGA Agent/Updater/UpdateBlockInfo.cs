using System;

namespace MIGA_Agent.Updater
{
    internal enum UpdateBlockCode
    {
        VpsBusy,
        VpsSshPassword,
        VpsDirty,
        VpsPending,
        VpnBusy,
        VpnDirty,
        SecondSession,
        LowSpace,
        ServiceBlock,
        UacCancelled,
        ElevatedFailed,
        OperationInProgress,
        OfferChanged
    }

    /// <summary>
    /// Structured diagnosis of why an update cannot start or close MIGA right now.
    /// Safe for both UI callouts and updater.log (never carries secrets or passwords).
    /// </summary>
    internal sealed record UpdateBlockInfo(
        UpdateBlockCode Code,
        string Title,
        string Reason,
        string Step,
        string? TargetCardKey = null,
        string? TargetDisplayName = null,
        string? TargetHost = null,
        string? NavLabel = null,
        bool NavigateToVps = false,
        bool NavigateToMainPanel = false,
        bool OpenLogAction = false)
    {
        public string WireCode => Code switch
        {
            UpdateBlockCode.VpsBusy => "vps-busy",
            UpdateBlockCode.VpsSshPassword => "vps-ssh-password",
            UpdateBlockCode.VpsDirty => "vps-dirty",
            UpdateBlockCode.VpsPending => "vps-pending",
            UpdateBlockCode.VpnBusy => "vpn-busy",
            UpdateBlockCode.VpnDirty => "vpn-dirty",
            UpdateBlockCode.SecondSession => "second-session",
            UpdateBlockCode.LowSpace => "low-space",
            UpdateBlockCode.ServiceBlock => "service-block",
            UpdateBlockCode.UacCancelled => "uac-cancel",
            UpdateBlockCode.ElevatedFailed => "elevated-failed",
            UpdateBlockCode.OperationInProgress => "operation-in-progress",
            UpdateBlockCode.OfferChanged => "offer-changed",
            _ => "unknown"
        };

        public string LogSummary =>
            $"code={WireCode}" +
            (TargetDisplayName != null ? $" server=\"{TargetDisplayName}\"" : "") +
            (TargetHost != null ? $" host={TargetHost}" : "") +
            $" reason=\"{Reason}\"";

        public static string UpdateActionText(string? targetVersion) =>
            string.IsNullOrWhiteSpace(targetVersion)
                ? "Обновить"
                : UpdateTexts.UpdateButton(targetVersion);

        public static string ServerLabel(string? name, string? host)
        {
            var hasName = !string.IsNullOrWhiteSpace(name);
            var hasHost = !string.IsNullOrWhiteSpace(host);
            if (hasName && hasHost && !string.Equals(name, host, StringComparison.OrdinalIgnoreCase))
                return $"«{name}» ({host})";
            if (hasName) return $"«{name}»";
            if (hasHost) return $"«{host}»";
            return "VPS";
        }

        public static UpdateBlockInfo VpnBusy(string? targetVersion) => new(
            UpdateBlockCode.VpnBusy,
            "Обновление временно заблокировано",
            "Сейчас выполняется изменение конфигурации или состояния службы VPN.",
            $"Дождитесь завершения текущей операции и нажмите «{UpdateActionText(targetVersion)}» снова.");

        public static UpdateBlockInfo VpnDirty(string? targetVersion) => new(
            UpdateBlockCode.VpnDirty,
            "Обновление временно заблокировано",
            "Есть несохранённые изменения конфигурации VPN (туннель, маршруты или параметры подключения).",
            $"Нажмите «Применить изменения» или «Отменить изменения» в левой панели, затем нажмите «{UpdateActionText(targetVersion)}» снова.",
            NavLabel: "Закрыть окно и перейти к панели",
            NavigateToMainPanel: true);

        public static UpdateBlockInfo SecondSession(string? user, string? targetVersion) => new(
            UpdateBlockCode.SecondSession,
            "Обновление временно заблокировано",
            string.IsNullOrWhiteSpace(user)
                ? "MIGA уже открыта в другом сеансе Windows."
                : $"MIGA уже открыта в другом сеансе Windows ({user}).",
            $"Закройте MIGA в другом сеансе Windows и нажмите «{UpdateActionText(targetVersion)}» снова.");

        public static UpdateBlockInfo LowSpace(long required, long available, string? targetVersion) => new(
            UpdateBlockCode.LowSpace,
            "Недостаточно места на диске",
            $"Для установки обновления недостаточно свободного места на системном диске: нужно {UpdateTexts.FormatSize(required)}, свободно {UpdateTexts.FormatSize(available)}.",
            $"Освободите место на системном диске и нажмите «{UpdateActionText(targetVersion)}» снова.");

        public static UpdateBlockInfo ServiceBlock(string reason) => new(
            UpdateBlockCode.ServiceBlock,
            "Обновление временно заблокировано",
            reason,
            "Выполните указанное требование (при необходимости перезагрузите Windows) и повторите обновление.");

        public static UpdateBlockInfo UacCancelled(string? installedVersion, string? targetVersion) => new(
            UpdateBlockCode.UacCancelled,
            "Установка отменена",
            $"Запрос прав администратора (UAC) отменён. Установка не начата, текущая версия {installedVersion ?? "MIGA"} и подключение сохранены.",
            $"Нажмите «{UpdateActionText(targetVersion)}» снова и подтвердите запрос прав администратора.");

        public static UpdateBlockInfo ElevatedFailed(string? installedVersion, string? targetVersion, string? detail = null) => new(
            UpdateBlockCode.ElevatedFailed,
            "Установка не подтверждена",
            string.IsNullOrWhiteSpace(detail)
                ? $"Помощник установки не подтвердил запуск установщика. Текущая версия {installedVersion ?? "MIGA"} сохранена."
                : detail,
            $"Проверьте журнал обновления и нажмите «{UpdateActionText(targetVersion)}» снова.",
            OpenLogAction: true);

        public static UpdateBlockInfo OperationInProgress(string? targetVersion) => new(
            UpdateBlockCode.OperationInProgress,
            "Обновление уже выполняется",
            UpdateTexts.OperationInProgress,
            $"Дождитесь завершения или отмены текущей операции и при необходимости нажмите «{UpdateActionText(targetVersion)}» снова.");
    }
}
