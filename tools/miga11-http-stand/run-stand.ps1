[CmdletBinding()]
param(
    [string]$LogPath = '',
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$work = Join-Path $root 'Build\miga11-http-stand'
$site = Join-Path $work 'site'
if (-not $LogPath) { $LogPath = Join-Path $work 'http-check.log' }
$logFull = [IO.Path]::GetFullPath($LogPath)
New-Item -ItemType Directory -Force (Split-Path $logFull -Parent) | Out-Null
New-Item -ItemType Directory -Force $work | Out-Null

function New-RandomHex([int]$bytes) {
    $buffer = [byte[]]::new($bytes)
    [Security.Cryptography.RandomNumberGenerator]::Fill($buffer)
    return ([Convert]::ToHexString($buffer)).ToLowerInvariant()
}

function Get-FreePort {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { return ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port }
    finally { $listener.Stop() }
}

function Assert-Docker([string]$what) {
    if ($LASTEXITCODE -ne 0) { throw "docker failed: $what (exit $LASTEXITCODE)" }
}

$runtime = Get-Content -Raw (Join-Path $root 'miga_server\miga_runtime.py')
$phpImage = [regex]::Match($runtime, 'PHP = "([^"]+)"').Groups[1].Value
$dbImage = [regex]::Match($runtime, 'DB = "([^"]+)"').Groups[1].Value
if (-not $phpImage -or -not $dbImage) { throw 'Pinned stand images were not found in miga_runtime.py' }

$testImage = 'miga11-http-php:local'
$dbContainer = 'miga11-http-db'
$webContainer = 'miga11-http-web'
$dbName = 'miga_web'
$dbRoot = New-RandomHex 16
$dbUserPass = New-RandomHex 16
$siteKey = New-RandomHex 32
$dbPort = Get-FreePort
$webPort = Get-FreePort
$bobId = ''
$bobSeed = ''
$webStarted = $false

& docker image inspect $testImage *> $null
if ($LASTEXITCODE -ne 0) {
    & docker run -d --name miga11-http-build $phpImage sleep infinity *> $null
    Assert-Docker 'start PHP build container'
    try {
        & docker exec miga11-http-build sh -ec 'docker-php-ext-install pdo_mysql' *> $null
        Assert-Docker 'build pdo_mysql'
        & docker commit miga11-http-build $testImage *> $null
        Assert-Docker 'commit PHP test image'
    } finally {
        & docker rm -f miga11-http-build *> $null
    }
}

try {
    & docker rm -f $webContainer $dbContainer *> $null
    & docker run -d --name $dbContainer -e "MARIADB_ROOT_PASSWORD=$dbRoot" -e 'MARIADB_ROOT_HOST=%' `
        -p "127.0.0.1:${dbPort}:3306" $dbImage *> $null
    Assert-Docker 'start MariaDB'
    $ready = $false
    for ($i = 0; $i -lt 60; $i++) {
        & docker exec -e "MYSQL_PWD=$dbRoot" $dbContainer mariadb --protocol=socket -uroot `
            -NBe 'SELECT VERSION()' *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'MariaDB did not become ready' }
    $sql = "DROP DATABASE IF EXISTS $dbName; CREATE DATABASE $dbName CHARACTER SET utf8mb4; " +
           "CREATE USER IF NOT EXISTS 'webuser'@'%' IDENTIFIED BY '$dbUserPass'; " +
           "GRANT ALL PRIVILEGES ON $dbName.* TO 'webuser'@'%'; FLUSH PRIVILEGES;"
    & docker exec -e "MYSQL_PWD=$dbRoot" $dbContainer mariadb --protocol=socket -uroot -e $sql *> $null
    Assert-Docker 'create test database'

    if (Test-Path -LiteralPath $site) { Remove-Item -LiteralPath $site -Recurse -Force }
    New-Item -ItemType Directory -Force (Join-Path $site 'src') | Out-Null
    foreach ($name in 'index.php', 'api.php', 'style.css', 'favicon.ico') {
        Copy-Item -LiteralPath (Join-Path $root "miga_rules\public\$name") -Destination (Join-Path $site $name)
    }
    Copy-Item -Path (Join-Path $root 'miga_rules\src\*.php') -Destination (Join-Path $site 'src')
    $config = "<?php`r`nif (!defined('SCHEMA')) { http_response_code(404); exit; }`r`nreturn array(`r`n" +
        "    'host' => 'host.docker.internal',`r`n    'port' => $dbPort,`r`n" +
        "    'database' => '$dbName',`r`n    'user' => 'webuser',`r`n" +
        "    'password' => '$dbUserPass',`r`n    'prefix' => 'miga_',`r`n" +
        "    'site_key' => '$siteKey',`r`n);`r`n"
    [IO.File]::WriteAllText((Join-Path $site 'config.php'), $config, [Text.UTF8Encoding]::new($false))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'init.php') -Destination (Join-Path $site 'init.php')

    $init = & docker run --rm --entrypoint php --add-host=host.docker.internal:host-gateway `
        -v "${site}:/site" -w /site $testImage init.php
    Assert-Docker 'initialize portal'
    $initText = ($init -join "`n")
    if ($initText -notmatch 'bob_id=(\d+) seed=([a-f0-9]+)') { throw "init failed: $initText" }
    $bobId = $Matches[1]
    $bobSeed = $Matches[2]
    Remove-Item -LiteralPath (Join-Path $site 'init.php') -Force

    & docker run -d --name $webContainer --add-host=host.docker.internal:host-gateway `
        -p "127.0.0.1:${webPort}:18080" -v "${site}:/site" -w /site --entrypoint php `
        $testImage -S 0.0.0.0:18080 -t . *> $null
    Assert-Docker 'start PHP web server'
    $webStarted = $true
    $available = $false
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $response = Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$webPort/?p=login" -TimeoutSec 3
            if ($response.StatusCode -eq 200) { $available = $true; break }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    if (-not $available) { throw 'PHP web server did not answer' }

    $env:MIGA_HTTP_BASE = "http://127.0.0.1:$webPort"
    $env:MIGA_HTTP_SITE_KEY = $siteKey
    $env:MIGA_HTTP_DB_CONTAINER = $dbContainer
    $env:MIGA_HTTP_DB_ROOT_PASSWORD = $dbRoot
    $env:MIGA_HTTP_DB_NAME = $dbName
    $lines = & python (Join-Path $PSScriptRoot 'webcheck.py') $bobId $bobSeed 2>&1
    $code = $LASTEXITCODE
    $lines | Set-Content -LiteralPath $logFull -Encoding utf8
    "exit=$code" | Add-Content -LiteralPath $logFull
    $lines | Select-Object -Last 5
    if ($code -ne 0) { throw "HTTP checks failed (exit $code), see $logFull" }
} finally {
    & docker rm -f $webContainer 2>$null *> $null
    & docker rm -f $dbContainer 2>$null *> $null
    if (-not $Keep -and (Test-Path -LiteralPath $site)) { Remove-Item -LiteralPath $site -Recurse -Force }
}
