namespace Unifi_Entra_Portal.Server.Services.Abstractions;

/// <summary>
/// Thrown when UniFi's connected-clients list has no entry for a MAC address,
/// even after retrying — typically a device that only just joined (UniFi's
/// list lags behind association), one that has since disconnected, or a
/// stale portal link carrying an old (e.g. rotated private) MAC. Kept
/// distinct from a generic UniFi failure so callers can tell the visitor to
/// retry instead of reporting an outage.
/// </summary>
public class UniFiClientNotFoundException(string macAddress)
    : Exception($"No connected UniFi client found with MAC address {macAddress}.")
{
    /// <summary>MAC address that could not be found.</summary>
    public string MacAddress { get; } = macAddress;
}
