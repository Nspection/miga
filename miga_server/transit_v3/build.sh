#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/../.."
deps=$(python3 dependencies/build-linux.py | tail -n 1)
common=(Shared/ProtocolV2.cpp Shared/ProtocolV3.cpp)
flags=(-std=c++17 -O2 -Wall -Wextra -Wpedantic -Werror -IShared -I"$deps/include")
libraries=("$deps/lib/libnoiseprotocol.a" "$deps/lib/libsodium.a" -static-libstdc++ -static-libgcc -pthread)
"${CXX:-g++}" "${flags[@]}" miga_server/transit_v3/{main,Responder}.cpp \
    miga_client/src/ProtocolV3Session.cpp "${common[@]}" "${libraries[@]}" -o "$1"
if [[ ${2:-} == --test ]]; then
    "${CXX:-g++}" "${flags[@]}" Shared/tests/ProtocolV3Tests.cpp "${common[@]}" "${libraries[@]}" -o "$1-vectors"
    "$1-vectors" Shared/tests/ProtocolV3Vectors.txt
    PYTHONPATH=miga_server python3 -B miga_server/transit_v3/test_adapter.py "$1"
fi
