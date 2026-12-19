# Сверка Android-макета с эмулятором

В качестве оригинала использован APK MIGA Android 1.4.12 (43), установленный на Pixel 5 с Android 14 (API 34). Размер кадра составляет 1080×2220 физических пикселей, плотность 480 dpi, размер макета 360×740 dp, масштаб шрифта 1.0. В эмуляторе проверены светлая и тёмная системные темы. Состояние интерфейса соответствует чистому запуску без VPN-профилей. Проверки обновлений показаны в состоянии отказа; HTML не обращается к источнику.

[Сравнить 24 пары с помощью ползунка](../../ANDROID_COMPARISON.html). Средняя доля пикселей в пределах ±8 составила 94,09%. Диапазон от 88,00% в тёмной диагностике до 97,05% в светлом туннеле. На результат влияют переносы текста, высота строк, сглаживание шрифтов и время проверки источника. Эти числа не измеряют полноту функций.

Исходный APK 1.4.12-qa, versionCode 43, имеет SHA-256 `C2B4936C8E292756C9F7DDCA957D9B8359DEDE3BF6B540943DBB932A516EF2F6`. Контрольная сумма сверена с ведомостью выпуска. Временный AVD работал без подключения к сети. После снятия кадров он удалён.

## Что изменилось в макете

- Цвета фона, заголовков, линий и панелей подстроены по образцам пикселей в обеих темах. Roboto Regular, Medium и Bold встроены в автономный HTML.
- Положение заголовка и нижней навигации учитывает верхнюю выемку эмулятора. На пустом «Туннеле» восстановлены положение кнопки, кегль и левое выравнивание подсказки.
- На «Маршрутизации» приведены к исходнику размеры поиска, положение пустого состояния, кнопки добавления и фильтров. На «Импорте / Экспорте» действия импорта складываются вертикально, а индикатор активной вкладки совпадает с шириной её текста.
- В настройках источник правил показан с плавающей меткой. «Сохранить» и сброс источника выведены отдельными строками, выбранная тема стоит под заголовком. Адрес штатного источника взят из исходников приложения, сетевой запрос из HTML не выполняется.
- В списке серверов высота шапки согласована с размером нативной кнопки настроек. Экран импорта приглашения использует отступы группы действий оригинала.

## Кадры и проверка

| Экран | Оригинал | HTML |
|---|---|---|
| Туннель | [Светлый](../../verification/1.4.12/emulator/light/tunnel.png), [тёмный](../../verification/1.4.12/emulator/dark/tunnel.png) | [Светлый](../verification/emulator/light/tunnel.png), [тёмный](../verification/emulator/dark/tunnel.png) |
| Серверы | [Светлый](../../verification/1.4.12/emulator/light/servers.png), [тёмный](../../verification/1.4.12/emulator/dark/servers.png) | [Светлый](../verification/emulator/light/servers.png), [тёмный](../verification/emulator/dark/servers.png) |
| Маршрутизация | [Светлый](../../verification/1.4.12/emulator/light/routes.png), [тёмный](../../verification/1.4.12/emulator/dark/routes.png) | [Светлый](../verification/emulator/light/routes.png), [тёмный](../verification/emulator/dark/routes.png) |
| Импорт и экспорт | [Светлый](../../verification/1.4.12/emulator/light/transfer.png), [тёмный](../../verification/1.4.12/emulator/dark/transfer.png) | [Светлый](../verification/emulator/light/transfer.png), [тёмный](../verification/emulator/dark/transfer.png) |
| Настройки | [Светлый](../../verification/1.4.12/emulator/light/settings.png), [тёмный](../../verification/1.4.12/emulator/dark/settings.png) | [Светлый](../verification/emulator/light/settings.png), [тёмный](../verification/emulator/dark/settings.png) |
| Импорт приглашения | [Светлый](../../verification/1.4.12/emulator/light/invite.png), [тёмный](../../verification/1.4.12/emulator/dark/invite.png) | [Светлый](../verification/emulator/light/invite.png), [тёмный](../verification/emulator/dark/invite.png) |
| Ввод приглашения | [Светлый](../../verification/1.4.12/emulator/light/invite-text.png), [тёмный](../../verification/1.4.12/emulator/dark/invite-text.png) | [Светлый](../verification/emulator/light/invite-text.png), [тёмный](../verification/emulator/dark/invite-text.png) |
| Экспорт | [Светлый](../../verification/1.4.12/emulator/light/export.png), [тёмный](../../verification/1.4.12/emulator/dark/export.png) | [Светлый](../verification/emulator/light/export.png), [тёмный](../verification/emulator/dark/export.png) |
| Параметры подключения | [Светлый](../../verification/1.4.12/emulator/light/connection.png), [тёмный](../../verification/1.4.12/emulator/dark/connection.png) | [Светлый](../verification/emulator/light/connection.png), [тёмный](../verification/emulator/dark/connection.png) |
| Диагностика | [Светлый](../../verification/1.4.12/emulator/light/diagnostics.png), [тёмный](../../verification/1.4.12/emulator/dark/diagnostics.png) | [Светлый](../verification/emulator/light/diagnostics.png), [тёмный](../verification/emulator/dark/diagnostics.png) |
| Обновления | [Светлый](../../verification/1.4.12/emulator/light/update.png), [тёмный](../../verification/1.4.12/emulator/dark/update.png) | [Светлый](../verification/emulator/light/update.png), [тёмный](../verification/emulator/dark/update.png) |
| Администрирование | [Светлый](../../verification/1.4.12/emulator/light/admin.png), [тёмный](../../verification/1.4.12/emulator/dark/admin.png) | [Светлый](../verification/emulator/light/admin.png), [тёмный](../verification/emulator/dark/admin.png) |

Для снимков HTML используется скрипт Chrome с заданными шириной, высотой, плотностью и системными отступами. Для каждой из 24 пар измерены средняя абсолютная ошибка по RGB и доля пикселей, у которых отклонение по каждому каналу не превышает 8 из 255. Из сравнения исключены 136 верхних и 72 нижних пикселя системных полос. [Результаты](../../verification/1.4.12/emulator/metrics.json) · [Скрипт съёмки](../tests/capture-emulator.mjs) · [Скрипт сравнения](../../review/compare-android.ps1).

Эта сверка относится к указанному эмулятору, его палитре и снятым состояниям. Системные значки, текущие часы, рендеринг шрифтов браузером и вариант динамической палитры на другом Android могут отличаться. Реальные камера, VPN, установка и обновление остаются вне возможностей локальной HTML-копии.

## Повторная съёмка макета

Из корня проекта в PowerShell после упаковки Android выполните

```powershell
foreach ($t in @("DARK","LIGHT")){node design/android/tests/capture-emulator.mjs --width=1080 --height=2220 --density=3 --status=45.333 --navigation=27 --system=1 --theme=$t --pages=tunnel,servers,routes,transfer,invite,settings,connection,diagnostics,update,admin,export,invite-text; if ($LASTEXITCODE) {exit $LASTEXITCODE}}
& design/review/compare-android.ps1
node design/review/android-gallery.mjs
node design/review/check-gallery.mjs
```
