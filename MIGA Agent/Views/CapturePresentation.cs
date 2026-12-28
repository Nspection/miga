using MIGA_Agent.Services;

namespace MIGA_Agent.Views;

internal sealed record CapturePresentation(CaptureSnapshot Snapshot, bool Empty)
{
    internal const string Unknown = "Служба не подтвердила результат. Обновите статус перед повторной попыткой.";
    internal string Actual => Snapshot.State == "active" ? Snapshot.Actual switch
    {
        "windivert" => "WinDivert",
        "winpkfilter" => "WinpkFilter",
        _ => ""
    } : "";

    internal bool Connected => Actual.Length > 0 && Snapshot.Captured && Snapshot.Applied;
    internal bool CanChooseFilter => Snapshot is { Ready: true, State: "off" or "active" } && !Empty
        && (Snapshot.Reason is "" or "ready" || Snapshot.Held && Snapshot.Reason == "fallback");
    internal bool CanInstall => Snapshot is { Ready: false, Reason: "missing", State: "off" or "active" } && !Empty;
    internal bool OptionalMissing => CanInstall && !Snapshot.Held && Snapshot.Preference != "winpkfilter";
    internal string Next => Snapshot.Held || Snapshot.Preference != "winpkfilter" || Snapshot.State == "legacy"
        ? "WinDivert" : "WinpkFilter";

    internal string Current => Connected ? Actual : Snapshot.State switch
    {
        "off" => "VPN выключен",
        "network" => "Ожидание сети",
        "lost" => "Захват потерян",
        "cleanup" => "Идёт очистка",
        "active" or "pending" => "Проверяем перехват",
        "service" => "Служба не запущена",
        _ => "Статус неизвестен"
    };
    internal string Status => Describe(Snapshot.State);
    private static string Describe(string state) => state switch
    {
        "network" => "Нет сети. Проверьте подключение к интернету.",
        "lost" => "Захват потерян. Проверьте состояние службы.",
        "cleanup" => "Служба ещё не освободила перехват. Подключение приостановлено до завершения очистки.",
        "service" => "Служба MigaClient не запущена. Для возврата на WinDivert нужны права администратора. Для подключения включите службу в настройках.",
        "legacy" => "Эта версия службы поддерживает только WinDivert. Для выбора перехвата обновите MIGA.",
        "pending" or "active" or "off" => "",
        _ => Unknown
    };
    internal string Reason => Snapshot.Reason switch
    {
        "missing" => "Драйвер WinpkFilter не установлен.",
        "incompatible" => "Версия WinpkFilter несовместима с MIGA. Обновите драйвер вручную.",
        "busy" => "WinpkFilter занят другой программой. Закройте её и повторите проверку.",
        "reboot" => "Чтобы завершить настройку WinpkFilter, перезагрузите компьютер.",
        "isolation" => "Не удалось подтвердить изоляцию трафика. Оставьте WinDivert до устранения конфликта.",
        "mtu" => "WinpkFilter недоступен при MTU выше 1500. Проверьте параметры сетевого адаптера.",
        "empty" => "Нет профилей. Для подключения добавьте сервер.",
        "network" or "cleanup" or "lost" or "unknown" => Describe(Snapshot.Reason),
        "fallback" or "ready" or "" => "",
        _ => "Совместимость WinpkFilter не подтверждена. Повторите проверку."
    };
    internal string Warning => string.Join(" ", new[] {
        Status, OptionalMissing || Status == Reason ? "" : Reason,
        Empty && Snapshot.Reason != "empty" ? "Нет профилей. Для подключения добавьте сервер." : "",
        Snapshot.Held ? (Connected && Actual == "WinDivert" ? "MIGA вернулась на WinDivert. " : "Повтор WinpkFilter приостановлен. ")
            + "Для новой попытки проверьте WinpkFilter и подтвердите выбор." : ""
    }.Where(s => s.Length > 0));

    internal string Hint => Snapshot.State == "pending" || Snapshot.State == "active" && !Connected
        ? "Ждём подтверждения перехвата и применения правил."
        : CanChooseFilter && !Snapshot.Held ? "WinpkFilter готов к работе." : "";

    internal (string Label, string Value)[] Diagnostics =>
    [
        ("VPN", Connected ? "Подключён" : Current),
        ("Источник данных", Actual.Length > 0 ? Actual : "Нет подтверждения"),
        ("Захват пакетов", Snapshot.State == "lost" ? "Потерян" : Actual.Length > 0 && Snapshot.Captured ? "Подтверждён" : "Нет данных"),
        ("Выход пакетов", Actual.Length > 0 && Snapshot.Sent ? "Подтверждён" : "Нет данных"),
        ("Пакет получен приложением", Actual.Length > 0 && Snapshot.Delivered ? "Да" : "Нет данных"),
        ("Правила маршрутизации", Actual.Length > 0 && Snapshot.Applied ? "Применены" : "Нет данных")
    ];
}
