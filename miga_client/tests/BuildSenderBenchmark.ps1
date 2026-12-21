# Run from an x64 VS Developer PowerShell. All generated files stay in Output.
param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
$build = (New-Item -ItemType Directory -Path $Output -Force).FullName
$client = (Resolve-Path "$PSScriptRoot\..").Path
$base = "$client\src\AsyncTunnelSender.cpp"
# Inject the alternative only in a private build copy. Preserve all stop and validation checks.
$source = Get-Content -LiteralPath $base -Raw
$original = '    return Send(handle, data, size, &address, 1, timing, true) && Flush();'
if ($source.Split([string[]]@($original), [StringSplitOptions]::None).Length -ne 2) {
    throw 'SendDirect changed. Review the experiment.'
}
$alternative = @"
    if (batching_.load(std::memory_order_relaxed) && batchCount_ == 0) {
        ++counters_.directSelected;
        if (!stop_ || WaitForSingleObject(stop_, 0) != WAIT_TIMEOUT) return Fail(1);
        if (size == 0 || size > 256 * 1024) return Fail(1, ERROR_INVALID_PARAMETER);
        return Submit(handle, data, size, &address, 1, 1, nullptr, {timing, timing ? size_t{1} : size_t{0}});
    }
$original
"@
$source.Replace($original, $alternative) | Set-Content "$build\ExperimentalSender.cpp" -Encoding ascii
Push-Location $build
try {
    $flags = @('/nologo','/MT','/EHsc','/std:c++20','/O2','/W4','/WX','/DWINDIVERTEXPORT=extern',
        "/I$client\include","/I$client\..\Shared")
    foreach ($id in 'A','B') {
        $cpp = if ($id -eq 'A') { $base } else { "$build\ExperimentalSender.cpp" }
        cl.exe @flags /c $cpp /FoSender.obj
        if ($LASTEXITCODE) { throw 'Sender compile failed' }
        cl.exe @flags "/DMIGA_SENDER_VARIANT='$id'" "$PSScriptRoot\SenderBenchmark.cpp" Sender.obj "/FeSender$id.exe"
        if ($LASTEXITCODE) { throw 'Benchmark compile failed' }
        cl.exe @flags "$PSScriptRoot\TunnelSendTests.cpp" "$client\..\Shared\InternetChecksum.cpp" "$client\src\TunnelDatagram.cpp" "$client\src\TunnelRouteCache.cpp" Sender.obj "/FeUnit$id.exe" /link ws2_32.lib iphlpapi.lib
        if ($LASTEXITCODE) { throw 'Unit compile failed' }
    }
} finally { Pop-Location }
