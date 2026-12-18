import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { spawnSync } from 'node:child_process';
import '../src/win1412/invitation-qr.js';

const { svg } = globalThis.MigaDesign.invitationQR;
const invitation = 'MIGA-INVITE:{"name":"Тестовый сервер","host":"203.0.113.91","admin":true}';

function rasterize(value) {
  const symbol = svg(value);
  const n = Number(symbol.match(/viewBox="0 0 (\d+) \d+"/)?.[1]);
  const runs = Array.from(symbol.matchAll(/M(\d+) (\d+)h(\d+)v1H\d+z/g));
  assert.ok(n >= 29 && runs.length);
  const scale = 5;
  const side = n * scale;
  const pixels = Buffer.alloc(side * side, 255);
  for (const [, rawX, rawY, rawWidth] of runs) {
    const x = Number(rawX);
    const y = Number(rawY);
    const width = Number(rawWidth);
    assert.ok(x >= 4 && x + width <= n - 4 && y >= 4 && y < n - 4);
    for (let i = 0; i < scale; i++) {
      const offset = (y * scale + i) * side + x * scale;
      pixels.fill(0, offset, offset + width * scale);
    }
  }
  return { side, pixels: pixels.toString('base64') };
}

function cachedReader() {
  const base = path.join(process.env.NUGET_PACKAGES || path.join(os.homedir(), '.nuget', 'packages'), 'zxing.net');
  if (!fs.existsSync(base)) return null;
  return fs.readdirSync(base).sort((a, b) => b.localeCompare(a, undefined, { numeric: true }))
    .map((version) => path.join(base, version, 'lib', 'netstandard2.0', 'zxing.dll'))
    .find((candidate) => fs.existsSync(candidate));
}

test('Матрица имеет четырёхмодульное белое поле и QR не содержит открытый текст', () => {
  rasterize(invitation);
  assert.equal(svg(invitation).includes(invitation), false);
});

test('Лимит считается в байтах UTF-8, пустые и слишком длинные значения отклоняются', () => {
  rasterize('я'.repeat(256));
  assert.equal(svg('я'.repeat(257)), '');
  assert.equal(svg('a'.repeat(513)), '');
  assert.equal(svg(''), '');
  assert.equal(svg(null), '');
});

test('ZXing.Net декодирует все размеры и UTF-8 из SVG', (context) => {
  const library = cachedReader();
  if (process.platform !== 'win32' || !library) {
    context.skip('Для независимого декодирования нужен локальный кеш ZXing.Net и PowerShell.');
    return;
  }
  const script = String.raw`
$inputData = [Console]::In.ReadToEnd() | ConvertFrom-Json
$ErrorActionPreference = 'Stop'
Add-Type -Path $inputData.library
$reader = [ZXing.BarcodeReaderGeneric]::new()
foreach ($image in $inputData.images) {
    $luminance = [ZXing.RGBLuminanceSource]::new([Convert]::FromBase64String($image.pixels), $image.side, $image.side, [ZXing.RGBLuminanceSource+BitmapFormat]::Gray8)
    $result = $reader.Decode($luminance)
    if ($null -eq $result) { throw "QR Code could not be decoded" }
    [Console]::WriteLine([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($result.Text)))
}
`;
  const values = [invitation, 'Доступ · テスト · 🌐', ...[1, 18, 34, 57, 77, 100, 122, 153, 191, 230, 275, 323, 370, 429, 512].map((n) => 'x'.repeat(n))];
  const input = JSON.stringify({ library, images: values.map(rasterize) });
  const args = ['-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(script, 'utf16le').toString('base64')];
  const result = spawnSync('powershell.exe', args, { encoding: 'utf8', input, timeout: 20000 });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stderr);
  const decoded = result.stdout.trim().split(/\r?\n/).map((line) => Buffer.from(line, 'base64').toString('utf8'));
  assert.deepEqual(decoded, values);
});
