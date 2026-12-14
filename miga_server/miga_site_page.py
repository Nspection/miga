"""Download page generator for the MIGA mirror site (MIGA-1, D6/D7).

Generates a static, JS-free HTML page from the published state. The page is NOT a trust
anchor: it only lists versions, sizes and SHA-256 values; installation decisions are made
by the signed manifest and the package identity. Exact texts follow the designer report
(DESIGNER §11). No external CSS/CDN/fonts/analytics/forms are used.
"""

from __future__ import annotations

import html
import json
from datetime import datetime, timezone

OFFICIAL_SITE_URL = "https://45.90.16.221/"

CSS = """
:root { color-scheme: light dark; }
body { font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; margin: 0;
       padding: 24px; line-height: 1.5; color: #101828; background: #ffffff; }
main { max-width: 720px; margin: 0 auto; }
h1 { font-size: 28px; margin: 0 0 4px; }
h2 { font-size: 18px; margin: 28px 0 8px; }
.muted { color: #53617b; }
.release { border: 1px solid #d0d7e2; border-radius: 10px; padding: 16px; margin: 16px 0; }
.button { display: inline-block; padding: 10px 16px; border-radius: 8px; background: #4338ba;
          color: #ffffff; text-decoration: none; font-weight: 600; }
.button[aria-disabled="true"] { background: #aab2c2; }
.sha { font-family: ui-monospace, Consolas, monospace; font-size: 12px; word-break: break-all; }
details { margin: 8px 0; }
.warning { border-left: 3px solid #b07a00; padding-left: 10px; margin: 10px 0; }
footer { margin-top: 32px; }
@media (prefers-color-scheme: dark) {
  body { color: #e6e9ef; background: #12151c; }
  .muted { color: #a7b0c0; }
  .release { border-color: #2a3040; }
  .sha { color: #c8cfdb; }
}
"""


def format_size(size: int) -> str:
    """Same shape as the client text: '82 МБ' / '23 МБ'."""
    megabytes = size / (1024.0 * 1024.0)
    return f"{megabytes:.0f} МБ" if megabytes >= 10 else f"{megabytes:.1f} МБ"


def format_date(value: str) -> str:
    try:
        parsed = datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
    except (TypeError, ValueError):
        return ""
    months = ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа",
              "сентября", "октября", "ноября", "декабря"]
    return f"{parsed.day} {months[parsed.month - 1]} {parsed.year}"


def _installer(state: dict, platform: str) -> dict | None:
    for installer in state.get("installers", []):
        if installer.get("platform") == platform:
            return installer
    return None


def _download_block(installer: dict | None, title: str, label: str, extension: str) -> str:
    if installer is None:
        return ""
    return f"""
<h2>{html.escape(title)}</h2>
<div class="release">
  <div><strong>MIGA {html.escape(str(installer["release"]))}</strong> · {html.escape(extension)} · {format_size(installer["size"])}</div>
  <p><a class="button" href="{html.escape(installer["url"], quote=True)}" download>{html.escape(label)}</a></p>
</div>"""


def _sha_block(state: dict) -> str:
    rows = []
    for installer in state.get("installers", []):
        rows.append(f'  <div class="sha">{html.escape(installer["name"])}  {html.escape(installer["sha256"])}</div>')
    if not rows:
        return ""
    return """
<details>
  <summary>SHA-256 файлов (раскрывается)</summary>
""" + "\n".join(rows) + """
</details>"""


def _instructions(state: dict) -> str:
    mode = state.get("mode", "push")
    if mode == "push" or state.get("site_asset"):
        step3 = ("Откройте MIGA. Источник обновлений уже настроен на этот сайт — вводить адрес "
                 "вручную не нужно.")
        note = ('<p class="muted">Каталог правил также настроен на этот сайт. '
                'Ваш выбор в настройках сохранится.</p>' if state.get("full_portal") else "")
    else:
        host = html.escape(state.get("host", ""))
        step3 = (f"Откройте MIGA → «Настройки» → «Обновления» → «Изменить источник…» и укажите "
                 f"адрес https://{host}. Вводить адрес нужно один раз.")
        note = ('<p class="muted">Установщики на этой странице не настраивают источник обновлений '
                'автоматически.</p>')
    return f"""
<h2>Как установить</h2>
<ol>
  <li>Скачайте установщик для своей системы.</li>
  <li>Установите MIGA.</li>
  <li>{step3}</li>
  <li>Нажмите «Проверить сейчас» в разделе «Обновления».</li>
</ol>
{note}
<div class="warning">Windows может показать предупреждение SmartScreen: файл не подписан сертификатом
издателя. Это ожидаемо; сверьте SHA-256 с указанным на странице.</div>
<div class="warning">Android может предупредить об установке из неизвестного источника. Разрешите
установку для браузера и подтвердите.</div>"""


def render(state: dict) -> str:
    """Renders the whole page. `state` is the mirror state.json plus derived installer URLs."""
    title = "MIGA — скачать"
    enabled = state.get("enabled", False)
    release = state.get("release")
    notes = state.get("notes_ru") or ""
    previous = state.get("previous_release")
    origin = (state.get("origin") or "").rstrip("/")
    installers = []
    for installer in state.get("installers", []):
        item = dict(installer)
        if not item.get("url"):
            item["url"] = origin + item["path"]
        installers.append(item)
    windows = _installer({"installers": installers}, "windows")
    android = _installer({"installers": installers}, "android")
    state = dict(state, installers=installers)

    body: list[str] = []
    body.append('<header>')
    body.append('<h1>MIGA — скачать</h1>')
    body.append('<p class="muted">Обновления MIGA проверяются по подписи издателя.</p>')
    body.append('</header>')

    if not enabled:
        body.append("""
<section class="release">
  <h2>Сайт отключён</h2>
  <p>Сайт отключён владельцем. Обновления с этого сайта не проверяются. VPN продолжает работать.</p>
  <p>Если MIGA уже установлена, верните официальный источник в «Настройках → Обновления».</p>
  <p>Скачать MIGA можно на официальном сайте.</p>
  <p><a class="button" href="%s">Официальный сайт MIGA</a></p>
</section>""" % html.escape(OFFICIAL_SITE_URL, quote=True))
    elif not release:
        body.append("""
<section class="release">
  <h2>Сайт включён, но выпуск ещё не опубликован.</h2>
  <p>Скачать MIGA можно на официальном сайте.</p>
  <p><a class="button" href="%s">Официальный сайт MIGA</a></p>
</section>""" % html.escape(OFFICIAL_SITE_URL, quote=True))
    else:
        channel = html.escape(str(state.get("channel", "")).upper())
        body.append(
            f'<p><strong>Версия {html.escape(str(release))}</strong> · канал {channel} · '
            f'{format_date(state.get("generated_at", ""))}</p>')
        if notes:
            paragraphs = "".join(f"<p>{html.escape(paragraph)}</p>" for paragraph in notes.split("\n") if paragraph.strip())
            body.append("<h2>Что нового</h2>")
            body.append(paragraphs)
        body.append(_download_block(windows, "Windows", "Скачать для Windows", "MSI"))
        body.append(_download_block(android, "Android", "Скачать для Android", "APK"))
        body.append(_instructions(state))
        body.append(_sha_block(state))

    body.append("""
<p class="muted">Обновления проверяются по подписи MIGA. Сайт не может подменить файл: MIGA проверяет
подпись издателя, SHA-256, канал и номер выпуска.</p>""")
    # D19: the previous release is only meaningful next to a published release. In the
    # disabled and «nothing published» states the page must not print a stale release block.
    if enabled and release and previous:
        body.append(f"""
<p class="muted">Предыдущая версия {html.escape(str(previous))} сохранена только для ручной установки.
Старые сборки без механизма обновлений не обновляются автоматически — их нужно устанавливать вручную.</p>""")
    body.append(f"""
<footer>
  <p class="muted">Официальный сайт MIGA: <a href="{html.escape(OFFICIAL_SITE_URL, quote=True)}">{html.escape(OFFICIAL_SITE_URL)}</a></p>
  <p class="muted">Эта страница не запрашивает пароли, ключи и данные VPN.</p>
</footer>""")

    return f"""<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{html.escape(title)}</title>
<style>{CSS}</style>
</head>
<body>
<main>
{chr(10).join(body)}
</main>
</body>
</html>
"""


def derive_installers(state: dict) -> list[dict]:
    """Adds absolute URLs to the installer entries of the state."""
    origin = state["origin"].rstrip("/")
    result = []
    for installer in state.get("installers", []):
        item = dict(installer)
        item.setdefault("release", state.get("release"))
        item["url"] = f"{origin}{installer['path']}"
        result.append(item)
    return result


if __name__ == "__main__":
    import sys

    print(render(json.loads(sys.stdin.read())))
