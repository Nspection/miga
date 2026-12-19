# PowerShell 7. Compile inside an ephemeral offline container. The only writable
# host mount is the scratch directory containing the test executable.
param([string]$CompilerImage = 'gcc:12-bullseye')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$lab = (Resolve-Path "$PSScriptRoot/lab").Path
$out = (New-Item -ItemType Directory -Force "$root/Build/mirror-test").FullName
docker build --pull=false -t miga33-isolated:local $lab
$build = @"
set -eu
cd /tmp
mkdir work
cd work
cp -r /src/dependencies .
mkdir -p Build
python3 dependencies/build-linux.py
g++ -std=c++17 -O0 -pthread -static-libstdc++ -static-libgcc -I/src/Shared -I/src/miga_server/include -IBuild/protocol-v2/linux/include \
    /src/miga_server/src/{V2Server,V3Admission,V3Channel,V2ServerAdmin,V2ServerData,ClientStore,DiagnosticControl,DiagnosticLoadSocket,DiagnosticNetworkStats,InterfaceIpCache}.cpp \
    /src/Shared/{ProtocolV3,ProtocolV2,ProtocolV2Packets,InternetChecksum,DiagnosticLoad,Logger,LogFormat,LogTime}.cpp \
    /src/miga_client/src/{ProtocolV2Session,ProtocolV3Session}.cpp /src/tests/MirrorSsh/lab/StreamProbe.cpp \
    Build/protocol-v2/linux/lib/{libnoiseprotocol,libsodium,libsqlite3}.a -Wl,-Bstatic -lssl -lcrypto -Wl,-Bdynamic -ldl -lm -o stream-probe
cp stream-probe /out/
"@
docker run --network none --pull never --rm --mount "type=bind,source=$root,target=/src,readonly" --mount "type=bind,source=$out,target=/out" $CompilerImage bash -ec ($build.Replace("`r",""))
docker run --network none --pull never --rm --mount "type=bind,source=$out/stream-probe,target=/stream-probe,readonly" miga33-isolated:local
