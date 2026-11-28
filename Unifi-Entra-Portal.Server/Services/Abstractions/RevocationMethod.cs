namespace Unifi_Entra_Portal.Server.Services.Abstractions;

/// <summary>
/// How <see cref="IUniFiClientService.UnauthorizeGuestAsync"/> reached the
/// device. Callers need to know because only a revoke via
/// <see cref="Lookup"/> is known to have hit a device UniFi currently lists;
/// one via <see cref="StoredClientId"/> may have targeted an offline device,
/// and whether UniFi actually honours that is unverified.
/// </summary>
public enum RevocationMethod
{
    /// <summary>Sent directly to the UniFi client UUID stored at sign-in.</summary>
    StoredClientId,

    /// <summary>Sent after finding the device in UniFi's connected-clients list by MAC.</summary>
    Lookup,
}
