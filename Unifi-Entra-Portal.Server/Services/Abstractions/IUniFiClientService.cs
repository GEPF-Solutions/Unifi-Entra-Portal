namespace Unifi_Entra_Portal.Server.Services.Abstractions;

/// <summary>
/// Authorizes and revokes guest devices on the UniFi Network Controller for
/// the captive portal SSID, identified by MAC address.
/// </summary>
public interface IUniFiClientService
{
    /// <summary>
    /// Authorizes a guest device to pass through the captive portal for the
    /// configured <see cref="Infrastructure.UniFiSettings.AuthorizeDurationMinutes"/>.
    /// </summary>
    /// <param name="macAddress">MAC address of the client device, as reported by the UniFi redirect.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>
    /// UniFi's internal client UUID for the device — worth persisting, since
    /// it lets the device be revoked later without it having to be connected
    /// (see <see cref="UnauthorizeGuestAsync"/>).
    /// </returns>
    /// <exception cref="UniFiClientNotFoundException">No connected client currently has that MAC.</exception>
    /// <exception cref="UniFiClientNotGuestException">UniFi says the device's network has no guest portal.</exception>
    Task<string> AuthorizeGuestAsync(string macAddress, CancellationToken cancellationToken);

    /// <summary>
    /// Authorizes an anonymous guest's device for an explicit duration —
    /// but only after verifying UniFi currently reports that MAC's IP as
    /// belonging to <see cref="Infrastructure.UniFiSettings.GuestNetworkCidr"/>.
    /// Used exclusively by the anonymous AGB-accept path, which authorizes
    /// for <see cref="Infrastructure.UniFiSettings.GuestAuthorizeDurationMinutes"/>.
    /// This check exists because UniFi's captive-portal authorization is
    /// per-MAC, not per-network — without it, a device actually connected
    /// to a different (e.g. internal) SSID could self-authorize via this
    /// anonymous path instead of signing in via Entra.
    /// </summary>
    /// <param name="macAddress">MAC address of the client device, as reported by the UniFi redirect.</param>
    /// <param name="durationMinutes">Explicit authorization duration in minutes.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="GuestNotOnGuestNetworkException">
    /// The MAC's current IP is outside the configured guest network, or
    /// couldn't be determined — refused rather than trusted.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Infrastructure.UniFiSettings.GuestNetworkCidr"/> is not configured.
    /// </exception>
    /// <exception cref="UniFiClientNotFoundException">No connected client currently has that MAC.</exception>
    /// <exception cref="UniFiClientNotGuestException">UniFi says the device's network has no guest portal.</exception>
    Task AuthorizeGuestIfOnGuestNetworkAsync(string macAddress, int durationMinutes, CancellationToken cancellationToken);

    /// <summary>
    /// Looks up UniFi's internal client UUID for a MAC address with a single
    /// call (no retry), e.g. to backfill it for devices authorized before
    /// the UUID was persisted.
    /// </summary>
    /// <param name="macAddress">MAC address of the client device.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The client UUID, or null if no connected client currently has that MAC.</returns>
    Task<string?> FindClientIdAsync(string macAddress, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes a previously authorized guest device, e.g. because the user
    /// is no longer eligible on re-validation. Tries the stored client UUID
    /// first, which may work even while the device is offline, and falls
    /// back to looking the device up by MAC (which requires it to be
    /// connected) if there is no UUID or UniFi rejects it.
    /// </summary>
    /// <param name="macAddress">MAC address of the client device to revoke.</param>
    /// <param name="knownClientId">UniFi client UUID persisted at sign-in, if any. Pass null to force a lookup by MAC.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>Which way the revoke reached the device.</returns>
    /// <exception cref="UniFiClientNotFoundException">
    /// The stored UUID was missing or rejected, and the device isn't connected right now.
    /// </exception>
    Task<RevocationMethod> UnauthorizeGuestAsync(string macAddress, string? knownClientId, CancellationToken cancellationToken);
}
