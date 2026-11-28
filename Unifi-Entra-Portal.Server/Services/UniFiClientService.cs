using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Unifi_Entra_Portal.Server.Infrastructure;
using Unifi_Entra_Portal.Server.Services.Abstractions;

namespace Unifi_Entra_Portal.Server.Services;

/// <summary>
/// Talks to the official UniFi Network Integration API (API-key
/// authenticated) to authorize or revoke guest devices. Since the
/// Integration API identifies clients by an internal UUID rather than MAC
/// address, calls first look up that UUID by filtering the site's
/// connected-clients list on MAC — except revocation, which can use a UUID
/// persisted at sign-in instead.
/// </summary>
/// <remarks>
/// Registered as a singleton (see Program.cs) so the single <see cref="HttpClient"/>
/// built in the constructor is reused — and its underlying connections
/// pooled — for the app's lifetime, instead of paying a fresh TCP/TLS
/// handshake to the UniFi controller on every guest sign-in.
/// </remarks>
public class UniFiClientService : IUniFiClientService, IDisposable
{
    private const string AuthorizeAction = "AUTHORIZE_GUEST_ACCESS";
    private const string UnauthorizeAction = "UNAUTHORIZE_GUEST_ACCESS";
    private const string NotGuestErrorCode = "api.client.not-guest";
    private const int NotGuestMaxAttempts = 2;

    private static readonly JsonSerializerOptions ResponseJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly UniFiSettings _settings;
    private readonly ILogger<UniFiClientService> _logger;
    private readonly HttpClient _client;
    private readonly TimeSpan _retryDelay;

    /// <param name="handlerOverride">
    /// Substitutes the HTTP transport for tests. Left null in production.
    /// </param>
    /// <param name="retryDelay">
    /// Overrides the wait between lookup/action retry attempts for tests. Left null in production.
    /// </param>
    public UniFiClientService(
        IOptions<UniFiSettings> settings,
        ILogger<UniFiClientService> logger,
        HttpMessageHandler? handlerOverride = null,
        TimeSpan? retryDelay = null)
    {
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
        _settings = settings.Value;
        _logger = logger;

        _client = new HttpClient(handlerOverride ?? CreateDefaultHandler(), disposeHandler: handlerOverride is null)
        {
            BaseAddress = new Uri(BuildBaseUrl()),
        };
        _client.DefaultRequestHeaders.Add("X-API-Key", _settings.ApiKey);
    }

    /// <inheritdoc />
    public async Task<string> AuthorizeGuestAsync(string macAddress, CancellationToken cancellationToken)
    {
        var client = await FindClientByMacWithRetryAsync(macAddress, requireIpAddress: false, cancellationToken)
            ?? throw new UniFiClientNotFoundException(macAddress);

        await SendClientActionAsync(client.Id, macAddress, AuthorizeAction, _settings.AuthorizeDurationMinutes, cancellationToken);
        return client.Id;
    }

    /// <inheritdoc />
    public async Task AuthorizeGuestIfOnGuestNetworkAsync(string macAddress, int durationMinutes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.GuestNetworkCidr))
        {
            throw new InvalidOperationException(
                "UniFi:GuestNetworkCidr is not configured; refusing to authorize via the anonymous guest path without a way to verify network membership.");
        }

        var guestNetwork = IPNetwork.Parse(_settings.GuestNetworkCidr);

        // Require an IP so a device UniFi has listed but not yet seen a DHCP
        // lease for is retried, rather than rejected as off the guest network.
        var client = await FindClientByMacWithRetryAsync(macAddress, requireIpAddress: true, cancellationToken)
            ?? throw new UniFiClientNotFoundException(macAddress);

        if (client.IpAddress is null || !IPAddress.TryParse(client.IpAddress, out var clientIp) || !guestNetwork.Contains(clientIp))
        {
            _logger.LogWarning(
                "UniFi client {Mac} reported IP {Ip}, outside guest network {GuestNetworkCidr}",
                macAddress, client.IpAddress ?? "(none)", _settings.GuestNetworkCidr);
            throw new GuestNotOnGuestNetworkException(macAddress);
        }

        await SendClientActionAsync(client.Id, macAddress, AuthorizeAction, durationMinutes, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string?> FindClientIdAsync(string macAddress, CancellationToken cancellationToken)
    {
        var client = await FindClientByMacAsync(macAddress, cancellationToken);
        return client?.Id;
    }

    /// <inheritdoc />
    public async Task<RevocationMethod> UnauthorizeGuestAsync(string macAddress, string? knownClientId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(knownClientId))
        {
            try
            {
                await SendClientActionAsync(knownClientId, macAddress, UnauthorizeAction, minutes: null, cancellationToken);
                _logger.LogInformation("Revoked {Mac} using its stored UniFi client id {ClientId}", macAddress, knownClientId);
                return RevocationMethod.StoredClientId;
            }
            catch (Exception ex) when (ex is HttpRequestException or UniFiClientNotGuestException)
            {
                // Whether UniFi accepts actions on an offline client's id is
                // unverified; falling back keeps revocation no worse than a
                // lookup-only approach, and this log line answers the question.
                _logger.LogWarning(
                    ex,
                    "Revoking {Mac} by stored UniFi client id {ClientId} failed; falling back to lookup by MAC",
                    macAddress, knownClientId);
            }
        }

        var client = await FindClientByMacAsync(macAddress, cancellationToken)
            ?? throw new UniFiClientNotFoundException(macAddress);

        await SendClientActionAsync(client.Id, macAddress, UnauthorizeAction, minutes: null, cancellationToken);
        _logger.LogInformation("Revoked {Mac} after looking it up by MAC", macAddress);
        return RevocationMethod.Lookup;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Posts a client action (e.g. AUTHORIZE_GUEST_ACCESS) for the given
    /// client UUID, logging UniFi's response body on failure. An authorize
    /// rejected with <c>api.client.not-guest</c> is retried briefly, since a
    /// device that only just joined may not be classified as a guest yet;
    /// if it persists, <see cref="UniFiClientNotGuestException"/> is thrown.
    /// </summary>
    private async Task SendClientActionAsync(string clientId, string macAddress, string action, int? minutes, CancellationToken cancellationToken)
    {
        object body = minutes.HasValue
            ? new { action, timeLimitMinutes = minutes.Value }
            : new { action };

        for (var attempt = 1; ; attempt++)
        {
            using var response = await _client.PostAsJsonAsync($"v1/sites/{_settings.SiteId}/clients/{clientId}/actions", body, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("UniFi {Action} succeeded for {Mac}", action, macAddress);
                return;
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError(
                "UniFi {Action} for {Mac} failed with {Status} (attempt {Attempt}): {Body}",
                action, macAddress, (int)response.StatusCode, attempt, responseBody);

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && ReadErrorCode(responseBody) == NotGuestErrorCode)
            {
                if (action == AuthorizeAction && attempt < NotGuestMaxAttempts)
                {
                    await Task.Delay(_retryDelay, cancellationToken);
                    continue;
                }

                throw new UniFiClientNotGuestException(macAddress);
            }

            response.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Extracts the "code" field from a UniFi error response body, or null
    /// if the body isn't the expected JSON shape.
    /// </summary>
    private static string? ReadErrorCode(string responseBody)
    {
        try
        {
            return JsonSerializer.Deserialize<ErrorResponse>(responseBody, ResponseJsonOptions)?.Code;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Looks up a connected client's internal UUID (and last-known IP) by
    /// MAC address via the site's clients list, filtered server-side on the
    /// "macAddress" field. Returns null if no connected client currently
    /// has that MAC. Logs everything UniFi reported about the client, so a
    /// failed sign-in can be diagnosed from the log alone.
    /// </summary>
    private async Task<ClientSummary?> FindClientByMacAsync(string macAddress, CancellationToken cancellationToken)
    {
        var filter = Uri.EscapeDataString($"macAddress.eq('{macAddress}')");
        using var response = await _client.GetAsync($"v1/sites/{_settings.SiteId}/clients?filter={filter}", cancellationToken);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<ClientListResponse>(ResponseJsonOptions, cancellationToken);
        var client = payload?.Data?.FirstOrDefault();

        if (client is not null)
        {
            _logger.LogInformation(
                "UniFi client {Mac}: id {ClientId}, type {Type}, access {AccessType}, ip {Ip}, connected at {ConnectedAt}, uplink {UplinkDeviceId}",
                macAddress, client.Id, client.Type?.ToString(), client.Access?.ToString(), client.IpAddress, client.ConnectedAt?.ToString(), client.UplinkDeviceId?.ToString());
        }

        return client;
    }

    /// <summary>
    /// Looks up a client by MAC, retrying for up to
    /// <see cref="UniFiSettings.ClientLookupMaxAttempts"/> attempts because
    /// UniFi's clients list can lag behind a device that has only just joined
    /// the network. With <paramref name="requireIpAddress"/>, a client listed
    /// without an IP yet is treated as not-yet-ready and retried too; the last
    /// result seen is returned either way, so the caller can still decide.
    /// </summary>
    private async Task<ClientSummary?> FindClientByMacWithRetryAsync(string macAddress, bool requireIpAddress, CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, _settings.ClientLookupMaxAttempts);
        ClientSummary? found = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            found = await FindClientByMacAsync(macAddress, cancellationToken);
            if (found is not null && (!requireIpAddress || !string.IsNullOrEmpty(found.IpAddress)))
            {
                return found;
            }

            if (attempt < maxAttempts)
            {
                _logger.LogInformation(
                    "UniFi client {Mac} not ready yet (attempt {Attempt}/{MaxAttempts}, found: {Found}); retrying",
                    macAddress, attempt, maxAttempts, found is not null);
                await Task.Delay(_retryDelay, cancellationToken);
            }
        }

        return found;
    }

    /// <summary>
    /// Builds the Integration API base URL, via the cloud connector or the local controller.
    /// </summary>
    private string BuildBaseUrl() => _settings.UseCloudConnector
        ? $"https://api.ui.com/v1/connector/consoles/{_settings.ConsoleId}/proxy/network/integration/"
        : $"{_settings.ControllerUrl.TrimEnd('/')}/proxy/network/integration/";

    /// <summary>
    /// Creates the production HTTP handler, optionally accepting self-signed certificates.
    /// </summary>
    private HttpClientHandler CreateDefaultHandler()
    {
        var handler = new HttpClientHandler();
        if (_settings.AllowInsecureCertificates)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        return handler;
    }

    private record ClientListResponse(ClientSummary[]? Data);

    private record ErrorResponse(string? Code);

    /// <summary>
    /// UniFi's client object is minimal — confirmed against the live API
    /// (2026-09-25) to expose only type/id/name/connectedAt/ipAddress/
    /// macAddress/uplinkDeviceId/access.type, with no SSID/network/VLAN
    /// field. IpAddress is the only field usable to infer which network a
    /// client is actually on, hence <see cref="AuthorizeGuestIfOnGuestNetworkAsync"/>
    /// checking it against a configured subnet rather than a VLAN ID. The
    /// remaining fields are only logged, for diagnosing failed sign-ins —
    /// kept as raw JSON so an unexpected shape can never break the
    /// lookup itself.
    /// </summary>
    private record ClientSummary(
        string Id,
        string? IpAddress,
        JsonElement? Type = null,
        JsonElement? Access = null,
        JsonElement? ConnectedAt = null,
        JsonElement? UplinkDeviceId = null);
}
