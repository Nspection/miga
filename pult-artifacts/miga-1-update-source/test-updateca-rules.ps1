# MIGA-1: MSI custom action origin-rule contract test.
#
# Calls the exported ValidateUpdateSourceValue helper of the packaged UpdateCA.dll and checks
# that the MSI-level rules match the client's TryNormalize rules (review P2 #10). This does
# not install an MSI; it exercises the exact function the immediate CA uses.
#
# Usage: pwsh -File pult-artifacts/miga-1-update-source/test-updateca-rules.ps1 -UpdateCaDll <path>
param(
    [Parameter(Mandatory)][string]$UpdateCaDll
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!(Test-Path -LiteralPath $UpdateCaDll)) { throw "UpdateCA.dll not found: $UpdateCaDll" }

if (!('MigaUpdateCaRules' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class MigaUpdateCaRules
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int ValidateDelegate(string value, System.Text.StringBuilder reason, uint capacity);

    public static string Validate(string dll, string value)
    {
        IntPtr module = LoadLibraryW(dll);
        if (module == IntPtr.Zero) throw new InvalidOperationException("cannot load UpdateCA.dll");
        IntPtr pointer = GetProcAddress(module, "ValidateUpdateSourceValue");
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("ValidateUpdateSourceValue is missing");
        var validate = (ValidateDelegate)Marshal.GetDelegateForFunctionPointer(pointer, typeof(ValidateDelegate));
        var reason = new System.Text.StringBuilder(256);
        int accepted = validate(value, reason, 256);
        return (accepted == 1 ? "ok" : "reject") + ":" + reason;
    }
}
'@
}

$accepted = @(
    'https://vps.example.com',
    'HTTPS://VPS.Example.COM./',
    'https://vps.example.com/',
    'https://203.0.113.10',
    'https://[2606:4700:4700::1111]'
)
$rejected = @(
    '', 'vps.example.com', 'http://vps.example.com', 'ftp://vps.example.com',
    'https://user:pass@vps.example.com', 'https://vps.example.com/update',
    'https://vps.example.com?x=1', 'https://vps.example.com#frag', 'https://vps.example.com:8443',
    'https://localhost', 'https://127.0.0.1', 'https://10.0.0.5', 'https://192.168.1.5',
    'https://169.254.1.1', 'https://printer.local', 'https://host.localhost',
    'https://vps..example.com', 'https://-abc.example.com', 'https://abc-.example.com',
    'https://[::1]', 'https://[fe80::1]', 'https://[ff02::1]', 'https://0.0.0.0'
)
$failures = @()
foreach ($origin in $accepted) {
    $result = [MigaUpdateCaRules]::Validate($UpdateCaDll, $origin)
    if (!$result.StartsWith('ok')) { $failures += "expected accept: '$origin' -> $result"; Write-Host "[FAIL] accept '$origin' -> $result" }
    else { Write-Host "[PASS] accept '$origin'" }
}
foreach ($origin in $rejected) {
    $result = [MigaUpdateCaRules]::Validate($UpdateCaDll, $origin)
    if (!$result.StartsWith('reject')) { $failures += "expected reject: '$origin' -> $result"; Write-Host "[FAIL] reject '$origin' -> $result" }
    else { Write-Host "[PASS] reject '$origin'" }
}
$summary = [ordered]@{
    updateca_dll = (Resolve-Path -LiteralPath $UpdateCaDll).Path
    accepted_cases = $accepted.Count
    rejected_cases = $rejected.Count
    failures = $failures
    checks = if ($failures.Count -eq 0) { 'PASS' } else { 'FAIL' }
}
$summary | ConvertTo-Json -Depth 4
if ($failures.Count -ne 0) { exit 1 }
exit 0
