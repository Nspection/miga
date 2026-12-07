$ErrorActionPreference='Stop'
$root=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$win=Get-Content (Join-Path $root 'MIGA Agent\Updater\UpdateOptions.cs') -Raw
$android=Get-Content (Join-Path $root 'miga_android\app\src\main\kotlin\org\miga\android\update\UpdateTrust.kt') -Raw
$a='c2f6bad3bc70de167766c05e68bb50a8b626069e9b06bf782e6e259776b7357a'
$b='251c8989b20daf4b2abd1ab80fb731b6de72818232b31c23510facad0366374b'
foreach($sha in @($a,$b)){ if(($win -notmatch $sha) -or ($android -notmatch $sha)){ throw "trust mismatch for $sha" } }
if(Test-Path (Join-Path $root 'Build\update-dev-keys')){ throw 'Build/update-dev-keys must not be shipped' }
Push-Location $root
try {
  & git grep -n -E 'private_key_pkcs8|BEGIN PRIVATE KEY' -- . ':(exclude)tools/update-manifest/check-trust.ps1' 2>$null | Out-Null
  if($LASTEXITCODE -eq 0){ throw 'private key material found in tracked files' }
} finally { Pop-Location }
'TRUST CHECK PASS: Windows and Android pins match; no private key material in tracked files and no Build/update-dev-keys'