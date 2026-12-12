# MIGA-2 — материалы приёмки интерфейса

Снимки исторического прогона 12 декабря 2026 года. Ссылка на отчёт проверки UI в трекере: `a5223194-8d2a-4d97-8a78-5fea6e9d9c76`.

- W0 — до MIGA-2, Windows MSI 1.3.36 по экрану. Точный SHA установленного пакета этой конкретной записи не подтверждён. Окно вырезано из кадра, фон рабочего стола исключён.
- W1 — Windows 11 build 26100, Agent 1.3.5.0, self-contained .NET publish из `674c853c4e34f0c8cc6d05e3c81aba106325f6ed`. SHA-256 `MIGA.exe` — `5a63145edda5865b38787ef24b9e4f04b00678af51f890a04a08172e367854fc` по исходному отчёту.
- A1 — Android 1.3.40-qa-qa, vc29, debug, исходники `674c853c4e34f0c8cc6d05e3c81aba106325f6ed`. SHA-256 APK — `c3fdf5ab02ee2494a5cb3c6fc516ca5f73508128d6a948c9233543d4ffa51387` по исходному отчёту. Плотность Android в архиве отдельно не зафиксирована.
- P1 — локальный HTML статической страницы из `674c853c4e34f0c8cc6d05e3c81aba106325f6ed`, три состояния на тестовых данных.

На 150 % системное значение `LogPixels=144`, окно 840×636 px. Отдельное поле `dpi` в UIA-дампе отражает контекст процесса, поэтому шкалу экрана берём из системного замера. На 200 % нижние 14 px окна перекрыты панелью задач. Кнопка «Закрыть» видна без прокрутки.

Снимки Android «до», вывод `dumpsys package` и кадр `win/flow/win-42-check-result.png` в предоставленном архиве отсутствуют. D2/D4 до изменения представлены в историческом макете: [design/index.html](../design/index.html).

| Пункт | Файл | Сборка и состояние | Разрешение/DPI | Инструмент |
| --- | --- | --- | --- | --- |
| D1 | [D1-before-update-window-crop.png](windows/D1-before-update-window-crop.png) | W0, до | 1366×768, 100 %, обрезано до окна | VirtualBox screenshot |
| D1/D2/D4 | [D1D2D4-100-02-update-window-crop.png](windows/D1D2D4-100-02-update-window-crop.png) | W1, после | 1366×768, 100 %, окно 560×567 | VirtualBox screenshot |
| D2/D4 | [ui-D1D2D4-100.json](windows/ui-D1D2D4-100.json) | W1, после | 1366×768, 100 %, окно 560×567 | UI Automation, экранные координаты |
| D1/D2/D4 | [D1D2D4-150-02-update-window-crop.png](windows/D1D2D4-150-02-update-window-crop.png) | W1, после | 1366×768, 150 %, окно 840×636 | VirtualBox screenshot |
| D2/D4 | [ui-D1D2D4-150.json](windows/ui-D1D2D4-150.json) | W1, после | 1366×768, 150 %, окно 840×636 | UI Automation, экранные координаты |
| D1/D2/D4 | [D1D2D4-200-02-update-window-crop.png](windows/D1D2D4-200-02-update-window-crop.png) | W1, после | 1366×768, 200 %, окно 1120×640 | VirtualBox screenshot |
| D2/D4 | [ui-D1D2D4-200.json](windows/ui-D1D2D4-200.json) | W1, после | 1366×768, 200 %, окно 1120×640 | UI Automation, экранные координаты |
| D2 | [D2-200-source-03-source-crop.png](windows/D2-200-source-03-source-crop.png) | W1, после | 1366×768, 200 %, окно 1040×640 | VirtualBox screenshot |
| D2 | [ui-D2-200-source.json](windows/ui-D2-200-source.json) | W1, после | 1366×768, 200 %, окно 1040×640 | UI Automation |
| D2 | [dpi.log](windows/dpi.log) | W1, после | 1366×768, 150 % | Get-ItemProperty LogPixels и метрики окна |
| D4 | [D1D2D4-100-05-source-checked-crop.png](windows/D1D2D4-100-05-source-checked-crop.png) | W1, после | 1366×768, 100 %, окно 520×391 | VirtualBox screenshot |
| D12 | [D12-progress.png](android/D12-progress.png) | A1, после | 1080×2340, Android API 34 x86_64 | ADB screencap |
| D13 | [D13-404.png](android/D13-404.png) | A1, после | 1080×2340, Android API 34 x86_64 | ADB screencap |
| D15 | [D15-today.png](android/D15-today.png) | A1, после | 1080×2340, Android API 34 x86_64 | ADB screencap |
| D15 | [D15-other-date.png](android/D15-other-date.png) | A1, после | 1080×2340, Android API 34 x86_64 | ADB screencap |
| D16 | [D16-empty.png](android/D16-empty.png) | A1, после | 1080×2340, Android API 34 x86_64 | ADB screencap |
| D16 | [D16-inline-error.png](android/D16-inline-error.png) | A1, после | 1080×2340, Android API 34 x86_64 | ADB screencap |
| D12/D16 | [04-source-empty.xml](android/04-source-empty.xml) | A1, после | 1080×2340, Android API 34 x86_64 | ADB uiautomator dump |
| D16 | [05-source-inline-error.xml](android/05-source-inline-error.xml) | A1, после | 1080×2340, Android API 34 x86_64 | ADB uiautomator dump |
| D12 | [07-source-checking.xml](android/07-source-checking.xml) | A1, после | 1080×2340, Android API 34 x86_64 | ADB uiautomator dump |
| D13 | [08-source-404.xml](android/08-source-404.xml) | A1, после | 1080×2340, Android API 34 x86_64 | ADB uiautomator dump |
| D15 | [09-updates-date.xml](android/09-updates-date.xml) | A1, после | 1080×2340, Android API 34 x86_64 | ADB uiautomator dump |
| D15 | [10-updates-date-other.xml](android/10-updates-date-other.xml) | A1, после | 1080×2340, Android API 34 x86_64 | ADB uiautomator dump |
| D19 | [D19-disabled-desktop-1440x900.png](page/D19-disabled-desktop-1440x900.png) | P1, после | 1440×900 | Chromium, локальный HTML |
| D19 | [D19-disabled-mobile-360x800.png](page/D19-disabled-mobile-360x800.png) | P1, после | 360×800 | Chromium, локальный HTML |
| D19 | [D19-norelease-desktop-1440x900.png](page/D19-norelease-desktop-1440x900.png) | P1, после | 1440×900 | Chromium, локальный HTML |
| D19 | [D19-norelease-mobile-360x800.png](page/D19-norelease-mobile-360x800.png) | P1, после | 360×800 | Chromium, локальный HTML |
| D19 | [D19-published-desktop-1440x900.png](page/D19-published-desktop-1440x900.png) | P1, после | 1440×900 | Chromium, локальный HTML |
| D19 | [D19-published-mobile-360x800.png](page/D19-published-mobile-360x800.png) | P1, после | 360×800 | Chromium, локальный HTML |

SHA-256 каждого файла — в [SHA256SUMS](SHA256SUMS).
