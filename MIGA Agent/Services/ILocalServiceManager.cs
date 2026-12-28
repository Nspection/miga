using System;
using System.Collections.Generic;
using System.ServiceProcess;
using System.Text;

namespace MIGA_Agent.Services
{
    public interface ILocalServiceManager
    {
        ServiceControllerStatus? GetStatus();
        (ServiceControllerStatus? State, bool CleanupPending) GetTunnelState() => (GetStatus(), false);
        void Start();
        void Stop();
        void RetryCleanup() => Stop();
        void ReloadConfig();
        Task<bool> HasAppliedConfigurationAsync(string configPath, string revision) => Task.FromResult(false);
        Task<string?> ReadAppliedConfigurationRevisionAsync(string configPath) => Task.FromResult<string?>(null);
        Task<string?> ReadAppliedRoutingModeAsync(string configPath) => Task.FromResult<string?>(null);
        Task ReloadAndWaitForAppliedConfigurationAsync(string configPath, string revision, CancellationToken token);
    }
}
