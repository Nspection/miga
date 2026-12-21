using MIGA_Agent.Services;

namespace MIGA_Agent;

public partial class AdminPanel
{
    // An open key window cannot fall back to a different admin account, profile or mirror.
    // Keep transport availability separate from the trust checks even between awaits.
    internal ServerAdminRequest BindRouterRequest(ServerAdministrationCard card, ServerAdminChannel source)
    {
        var fingerprint = card.Fingerprint ?? throw Changed();
        var ssh = source.Ssh;
        var binding = ssh?.AcceptedManagement;
        var grant = ssh == null ? card.Profiles.SingleOrDefault(p => p.Id == source.ProfileId &&
            "vpn:" + p.ClientId == source.Initiator && p.Fingerprint == fingerprint) ?? throw Changed() : null;
        var credential = grant?.Profile.StoredCredentialId;
        var mirror = ssh?.AdminMirrorId ?? grant?.Profile.AdminMirrorProfileId;
        var pinned = grant?.Profile.PinnedPort;
        var vpnMirror = grant?.Profile.MirrorProfileId;
        var host = grant?.Profile.ServerIp;
        var model = AdminModel;
        static ServerAdminAccessException Changed() => new("Не удалось подтвердить сервер, учётную запись или маршрут управления.");

        bool Available()
        {
            if (card.BlockedByKeyChange || directSessionsDisposed || !source.Supports("access_v1")) throw Changed();
            if (ssh != null)
            {
                if (source.Initiator != "ssh" || !card.SshRecords.Contains(ssh) || binding == null ||
                    ssh.AcceptedManagement != binding || ssh.CardFingerprint != fingerprint ||
                    ssh.AdminMirrorId != mirror) throw Changed();
                if (!ssh.CardSshManager.IsConnected) return false;
                if (!ssh.HasLiveCardBinding(fingerprint)) throw Changed();
                return true;
            }

            if (grant == null || model == null || AdminModel != model || !card.Profiles.Contains(grant) ||
                grant.Profile.StoredCredentialId != credential || grant.Profile.ProfileId != grant.Id ||
                grant.Profile.ServerIp != host || grant.Profile.PinnedPort != pinned ||
                grant.Profile.AdminMirrorProfileId != mirror || grant.Profile.MirrorProfileId != vpnMirror || grant.Profile.RequiresInvitation)
                throw Changed();
            if (source.Direct)
            {
                if (!model.DirectAdminAllowed || card.DirectProfile != null && card.DirectProfile != grant) throw Changed();
                return card.IsDirectConnected;
            }
            if (!model.CanReuseAdminVpn(grant)) throw Changed();
            return model.AdminLocalServiceRunning();
        }

        async Task<ServerAdminChannel> SelectAsync()
        {
            if (!Available()) throw new AdminTransportUnavailableException();
            if (ssh != null)
            {
                var channel = await ssh.ReadLiveCardChannelAsync(fingerprint, requireRouterAccess: true);
                if (channel == null && !Available()) throw new AdminTransportUnavailableException();
                return channel ?? throw Changed();
            }
            if (source.Direct)
            {
                var session = card.DirectSession ?? throw new AdminTransportUnavailableException();
                return await ReadDirectChannelAsync(card, session, grant!, () => Available() && card.DirectSession == session, preserveTransportError: true);
            }
            // The original delegate validates the active mirror and the bound identity on every send.
            var features = await source.Request(Guid.Empty, "client", "capabilities", null);
            return source with { Capabilities = features };
        }

        return async (id, scope, operation, fields) =>
        {
            try
            {
                var selected = await SelectAsync();
                if (scope != "access" || !selected.Supports("management") || !selected.Supports("access_v1"))
                    throw Changed();
                if (!Available()) throw new AdminTransportUnavailableException();
                return await selected.Request(id, scope, operation, fields);
            }
            finally
            {
                // A known revocation in the last reply wins over a simultaneous disconnect.
                // A local change of trust also wins over an in-flight timeout.
                _ = Available();
            }
        };
    }
}
