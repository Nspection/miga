param(
    [Parameter(Mandatory = $true)][string]$Reference,
    [Parameter(Mandatory = $true)][string]$Candidate,
    [ValidateRange(0, 1000)][int]$TopInset = 72,
    [ValidateRange(0, 1000)][int]$BottomInset = 72
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$a = [System.Drawing.Bitmap]::new((Resolve-Path -LiteralPath $Reference).Path)
$b = [System.Drawing.Bitmap]::new((Resolve-Path -LiteralPath $Candidate).Path)
try {
    if ($a.Width -ne $b.Width -or $a.Height -ne $b.Height) { throw 'Screenshots have different dimensions.' }
    $height = $a.Height - $TopInset - $BottomInset
    if ($height -lt 1) { throw 'Insets leave no pixels to compare.' }
    $rect = [System.Drawing.Rectangle]::new(0, $TopInset, $a.Width, $height)
    $mode = [System.Drawing.Imaging.ImageLockMode]::ReadOnly
    $format = [System.Drawing.Imaging.PixelFormat]::Format32bppArgb
    $first = $a.LockBits($rect, $mode, $format)
    try {
        $second = $b.LockBits($rect, $mode, $format)
        try {
            $rowA = [byte[]]::new($rect.Width * 4)
            $rowB = [byte[]]::new($rect.Width * 4)
            $sum = [long]0
            $within8 = 0
            $within16 = 0
            for ($y = 0; $y -lt $rect.Height; $y++) {
                $addrA = [IntPtr]::Add($first.Scan0, $y * $first.Stride)
                $addrB = [IntPtr]::Add($second.Scan0, $y * $second.Stride)
                [System.Runtime.InteropServices.Marshal]::Copy($addrA, $rowA, 0, $rowA.Length)
                [System.Runtime.InteropServices.Marshal]::Copy($addrB, $rowB, 0, $rowB.Length)
                for ($i = 0; $i -lt $rowA.Length; $i += 4) {
                    $blue = [Math]::Abs([int]$rowA[$i] - $rowB[$i])
                    $green = [Math]::Abs([int]$rowA[$i + 1] - $rowB[$i + 1])
                    $red = [Math]::Abs([int]$rowA[$i + 2] - $rowB[$i + 2])
                    $sum += $red + $green + $blue
                    $maximum = [Math]::Max($red, [Math]::Max($green, $blue))
                    if ($maximum -le 8) { $within8++ }
                    if ($maximum -le 16) { $within16++ }
                }
            }
            $count = $rect.Width * $rect.Height
            [ordered]@{
                width = $a.Width
                height = $a.Height
                topInset = $TopInset
                bottomInset = $BottomInset
                comparedPixels = $count
                meanAbsoluteRgbError = [Math]::Round($sum / (3 * $count), 4)
                pixelsWithin8 = [Math]::Round(100 * $within8 / $count, 4)
                pixelsWithin16 = [Math]::Round(100 * $within16 / $count, 4)
            } | ConvertTo-Json
        } finally { $b.UnlockBits($second) }
    } finally { $a.UnlockBits($first) }
} finally { $a.Dispose(); $b.Dispose() }
