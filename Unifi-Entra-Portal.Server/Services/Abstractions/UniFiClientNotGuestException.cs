namespace Unifi_Entra_Portal.Server.Services.Abstractions;

/// <summary>
/// Thrown when UniFi refuses to authorize a client with
/// <c>api.client.not-guest</c> ("Client is not a guest"), even after
/// retrying — i.e. the network the device is connected to does not have
/// UniFi's Hotspot/guest portal enabled, so there is nothing to authorize.
/// Almost always a UniFi console configuration issue rather than a portal
/// bug, hence its own exception so it can be reported as such.
/// </summary>
public class UniFiClientNotGuestException(string macAddress)
    : Exception($"UniFi does not consider client {macAddress} a guest; its network likely has no Hotspot portal enabled.")
{
    /// <summary>MAC address that UniFi rejected.</summary>
    public string MacAddress { get; } = macAddress;
}
