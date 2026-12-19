$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$net = "miga33-" + [guid]::NewGuid().ToString("N")
$image = "miga-vps-menu-qa:20261128"
$env:MIGA33_TARGET = [guid]::NewGuid().ToString("N")
$env:MIGA33_JUMP = [guid]::NewGuid().ToString("N")
$init = 'set -eu; mkdir -p /run/sshd; ssh-keygen -q -t ed25519 -N "" -f /tmp/host; echo "root:$PASSWORD" | chpasswd; unset PASSWORD; exec /usr/sbin/sshd -D -e -f /dev/null -h /tmp/host -o PermitRootLogin=yes -o PasswordAuthentication=yes -o AllowTcpForwarding=local -o PermitOpen=target.invalid:22 -o "Subsystem=sftp internal-sftp"'
dotnet build $PSScriptRoot -p:NuGetAudit=false
docker network create --internal $net
try {
    $target = docker run -d --rm --network $net --network-alias target.invalid --hostname miga33-target --env "PASSWORD=$env:MIGA33_TARGET" --entrypoint sh $image -c $init
    $jump = docker run -d --rm -p 127.0.0.1::22 --env "PASSWORD=$env:MIGA33_JUMP" --entrypoint sh $image -c $init
    docker network connect $net $jump
    $port = (docker port $jump 22/tcp).Split(":")[-1]
    $a = (docker exec $jump cat /tmp/host.pub).Split(" ")[1]
    $b = (docker exec $target cat /tmp/host.pub).Split(" ")[1]
    docker exec $target ssh -V
    dotnet run --project $PSScriptRoot --no-build -- $port $a $b
} finally {
    $env:MIGA33_TARGET = $env:MIGA33_JUMP = $null
    if ($jump) { docker rm -f $jump }
    if ($target) { docker rm -f $target }
    docker network rm $net
}
