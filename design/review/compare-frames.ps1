# Supply eight Windows screenshots in reference order, then the invitation screenshot.
# No personal reference images or file paths are copied to the workspace.
param([Parameter(Mandatory)][ValidateCount(9,9)][string[]] $References)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
if (-not ('MigaFrameMetrics' -as [type])) {
Add-Type -ReferencedAssemblies ([Drawing.Bitmap].Assembly.Location),([Drawing.Color].Assembly.Location),([System.Drawing.Image].Assembly.Location),([System.ComponentModel.Component].Assembly.Location) -TypeDefinition @'
using System;
using System.Drawing;
public class MigaFrameMetrics {
  public static double[] Compare(Bitmap actual, Bitmap reference, int x0, int y0, int w, int h) {
    if (reference.Width<x0+w || reference.Height<y0+h) throw new ArgumentException("Reference crop is outside image");
    long total=0, close=0;
    for(int y=0;y<h;y++) for(int x=0;x<w;x++) {
      Color a = x<actual.Width && y<actual.Height ? actual.GetPixel(x,y) : Color.White;
      Color b = reference.GetPixel(x+x0,y+y0);
      int r=Math.Abs(a.R-b.R),g=Math.Abs(a.G-b.G),bl=Math.Abs(a.B-b.B);
      total+=r+g+bl;
      if(r<=8 && g<=8 && bl<=8) close++;
    }
    return new double[]{Math.Round(total/(3.0*w*h),3), Math.Round(close*100.0/(w*h),2)};
  }
}
'@
}
$dir = Join-Path $PSScriptRoot '../verification/1.4.12/visual'
$metrics = foreach ($n in 1..9) {
  $x,$y,$w,$h = 23,281,984,562
  if ($n -eq 7) { $x,$y,$w,$h = 54,176,922,772 }
  if ($n -eq 8) { $x,$y,$w,$h = 0,0,1920,1032 }
  if ($n -eq 9) { $x,$y = 522,368 }
  $actual = [Drawing.Bitmap]::new((Join-Path $dir "$n.png"))
  $ref = [Drawing.Bitmap]::new($References[$n-1])
  try {
    $mae,$close = [MigaFrameMetrics]::Compare($actual,$ref,$x,$y,$w,$h)
    [pscustomobject]@{ Reference=$n; Expected="${w}x${h}"; Actual="$($actual.Width)x$($actual.Height)"; MAE=$mae; Within8Percent=$close }
  } finally { $actual.Dispose(); $ref.Dispose() }
}
$metrics | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dir 'measurements.json') -Encoding utf8
$metrics | Format-Table
