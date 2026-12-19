[CmdletBinding()]
param(
    [ValidateRange(0, 2219)][int] $SkipTop = 136,
    [ValidateRange(0, 2219)][int] $SkipBottom = 72,
    [switch] $Partial
)

$ErrorActionPreference = 'Stop'
$width, $height = 1080, 2220
$bodyHeight = $height - $SkipTop - $SkipBottom
if ($bodyHeight -le 0) { throw 'The top and bottom exclusions must leave at least one row.' }

$scenes = @('tunnel', 'servers', 'routes', 'transfer', 'invite', 'settings', 'connection',
    'diagnostics', 'update', 'admin', 'export', 'invite-text')
$themes = @('light', 'dark')
$referenceDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../verification/1.4.12/emulator'))
$actualDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../android/verification/emulator'))
$pairs = foreach ($theme in $themes) {
    foreach ($scene in $scenes) {
        $file = "$theme/$scene.png"
        $reference = Join-Path $referenceDir $file
        $actual = Join-Path $actualDir $file
        [pscustomobject]@{
            Theme = $theme; Scene = $scene; File = $file
            Reference = $reference; Actual = $actual
            HasReference = (Test-Path -LiteralPath $reference -PathType Leaf)
            HasActual = (Test-Path -LiteralPath $actual -PathType Leaf)
        }
    }
}
$missing = @($pairs | Where-Object { !$_.HasReference -or !$_.HasActual })
if ($missing.Count -and !$Partial) {
    throw "Missing $($missing.Count) pairs: $($missing.File -join ', '). Use -Partial for captures in progress."
}

Add-Type -AssemblyName System.Drawing
if (-not ('MigaAndroidRgbMetrics' -as [type])) {
    $references = @(
        [Drawing.Bitmap].Assembly.Location,
        [Drawing.Color].Assembly.Location,
        [ComponentModel.Component].Assembly.Location
    )
    $interop = Join-Path $PSHOME 'ref/System.Runtime.InteropServices.dll'
    if (Test-Path -LiteralPath $interop) { $references += $interop }
    Add-Type -ReferencedAssemblies ($references | Select-Object -Unique) -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class MigaAndroidRgbMetrics {
    public static long[] Compare(Bitmap reference, Bitmap actual, int top, int width, int height) {
        Rectangle crop = new Rectangle(0, top, width, height);
        BitmapData left = reference.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try {
            BitmapData right = actual.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                byte[] a = new byte[width * 4], b = new byte[width * 4];
                long absoluteError = 0, within8 = 0;
                for (int y = 0; y < height; y++) {
                    Marshal.Copy(IntPtr.Add(left.Scan0, y * left.Stride), a, 0, a.Length);
                    Marshal.Copy(IntPtr.Add(right.Scan0, y * right.Stride), b, 0, b.Length);
                    for (int x = 0; x < a.Length; x += 4) {
                        int blue = Math.Abs(a[x] - b[x]);
                        int green = Math.Abs(a[x + 1] - b[x + 1]);
                        int red = Math.Abs(a[x + 2] - b[x + 2]);
                        absoluteError += red + green + blue;
                        if (red <= 8 && green <= 8 && blue <= 8) within8++;
                    }
                }
                return new long[] { absoluteError, within8 };
            } finally { actual.UnlockBits(right); }
        } finally { reference.UnlockBits(left); }
    }
}
'@
}

$pixels = [long] $width * $bodyHeight
$metrics = @(
    foreach ($pair in $pairs) {
        if (!$pair.HasReference -or !$pair.HasActual) { continue }
        $reference = [Drawing.Bitmap]::new($pair.Reference)
        try {
            $actual = [Drawing.Bitmap]::new($pair.Actual)
            try {
                if ($reference.Width -ne $width -or $reference.Height -ne $height -or
                    $actual.Width -ne $width -or $actual.Height -ne $height) {
                    throw "Expected ${width}x${height} for $($pair.File). Reference $($reference.Width)x$($reference.Height), actual $($actual.Width)x$($actual.Height)."
                }
                $absoluteError, $within8 = [MigaAndroidRgbMetrics]::Compare($reference, $actual, $SkipTop, $width, $bodyHeight)
                [pscustomobject]@{
                    Theme = $pair.Theme
                    Scene = $pair.Scene
                    Pixels = $pixels
                    MaeRGB = [Math]::Round($absoluteError / ($pixels * 3.0), 6)
                    Within8Fraction = [Math]::Round($within8 / $pixels, 8)
                    Within8Percent = [Math]::Round($within8 / $pixels * 100, 4)
                }
            } finally { $actual.Dispose() }
        } finally { $reference.Dispose() }
    }
)

$report = [pscustomobject]@{
    GeneratedAtUtc = [DateTime]::UtcNow.ToString('o')
    Width = $width
    Height = $height
    SkipTop = $SkipTop
    SkipBottom = $SkipBottom
    ComparedHeight = $bodyHeight
    Threshold = 8
    ExpectedPairs = $pairs.Count
    ComparedPairs = $metrics.Count
    Complete = ($missing.Count -eq 0)
    Metrics = $metrics
    Missing = @($missing | Select-Object Theme, Scene, HasReference, HasActual)
}
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $referenceDir 'metrics.json') -Encoding utf8
$metrics | Format-Table Theme, Scene, MaeRGB, Within8Percent
"Compared $($metrics.Count)/$($pairs.Count) pairs. Missing: $($missing.Count)."
