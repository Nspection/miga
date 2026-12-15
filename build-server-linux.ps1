param(
    [string]$Image = 'gcc:12-bullseye',
    [string]$OpenSslPrefix = 'Build/openssl-linux',
    [string]$Output = 'Build/miga_server-linux'
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker is required to build the Linux server.' }
if (-not (& docker version --format '{{.Server.Version}}' 2>$null)) { throw 'Docker daemon is not reachable.' }

$script = @'
set -eu
if [ ! -f "$2/lib/libcrypto.a" ]; then
    prefix=$(realpath -m "$2")
    work=$(mktemp -d)
    (
        cd "$work"
        curl -fsSL https://github.com/openssl/openssl/releases/download/openssl-3.5.9/openssl-3.5.9.tar.gz -o source.tar.gz
        echo '603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a  source.tar.gz' | sha256sum -c -
        tar -xzf source.tar.gz
        cd openssl-3.5.9
        ./Configure linux-x86_64 no-shared no-tests no-apps --prefix="$prefix" --libdir=lib
        make -j2 build_libs
        make install_dev
    )
fi
python3 -B miga_server/build-portable.py "$1" --openssl-prefix "$2"
'@
$script = $script.Replace("`r", "")

& docker run --rm --platform linux/amd64 -v "${root}:/src" -w /src $Image bash -c $script -- $Output $OpenSslPrefix
if ($LASTEXITCODE -ne 0) { throw 'Linux server build failed.' }
Write-Host "Built $Output"
