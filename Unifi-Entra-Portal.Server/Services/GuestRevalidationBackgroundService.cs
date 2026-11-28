using Microsoft.Extensions.Options;
using Unifi_Entra_Portal.Server.Infrastructure;
using Unifi_Entra_Portal.Server.Models;
using Unifi_Entra_Portal.Server.Repository.Abstractions;
using Unifi_Entra_Portal.Server.Services.Abstractions;

namespace Unifi_Entra_Portal.Server.Services;

/// <summary>
/// Periodically re-validates every currently authorized guest device against
/// Entra ID (account enabled + group membership), revoking UniFi
/// authorization for anyone no longer eligible. This is the actual
/// offboarding mechanism — UniFi's own authorization only tracks MAC +
/// duration, not identity, so a long expiry alone would leave departed
/// members connected until it lapses.
/// </summary>
public class GuestRevalidationBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RevalidationSettings _settings;
    private readonly ILogger<GuestRevalidationBackgroundService> _logger;

    public GuestRevalidationBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<RevalidationSettings> settings,
        ILogger<GuestRevalidationBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromHours(_settings.IntervalHours);
        if (_settings.IntervalHours <= 0)
        {
            _logger.LogWarning(
                "Revalidation:IntervalHours was {ConfiguredValue}, which is invalid; defaulting to 24 hours instead of crashing on startup",
                _settings.IntervalHours);
            interval = TimeSpan.FromHours(24);
        }

        using var timer = new PeriodicTimer(interval);

        do
        {
            // ASP.NET Core's default hosted-service behavior is to stop the
            // entire application if a BackgroundService's ExecuteAsync
            // throws — an unhandled failure here (DB unreachable, a bad
            // AzureAd secret breaking Graph token acquisition, etc.) would
            // otherwise take down guest sign-in along with revalidation.
            // RevalidateOneAsync already isolates per-guest failures; this
            // isolates whole-cycle failures the same way.
            try
            {
                await RevalidateAllAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Revalidation pass failed; will retry next cycle");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// Runs one re-validation pass over every currently tracked authorized
    /// guest device. Public (rather than only reachable via
    /// <see cref="ExecuteAsync"/>) so it can be invoked directly in tests
    /// without driving the timer loop. Scoped services are resolved from a
    /// freshly created scope, since this class itself is registered as a
    /// singleton hosted service.
    /// </summary>
    public async Task RevalidateAllAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IAuthorizedGuestRepository>();
        var eligibilityService = scope.ServiceProvider.GetRequiredService<IGuestEligibilityService>();
        var uniFiClient = scope.ServiceProvider.GetRequiredService<IUniFiClientService>();

        var guests = await repository.GetAllAsync(cancellationToken);

        // A user with multiple devices produces one AuthorizedGuest row per
        // device, all sharing the same UserObjectId. Their eligibility
        // (account enabled + group membership) doesn't vary by device, so
        // cache the check per user for this pass — a member with 3 devices
        // costs one Graph lookup here instead of three identical ones.
        // Caching the Task itself (not just its result) means a failure is
        // shared too: every device is correctly treated as "couldn't
        // re-validate this cycle" rather than only the first one checked.
        var eligibilityByUser = new Dictionary<string, Task<bool>>();

        foreach (var guest in guests)
        {
            // Already revoked by stored client id, awaiting confirmation —
            // the owner's eligibility no longer matters (signing in again
            // clears the flag), so skip the Graph lookup entirely.
            if (guest.RevokedAtUtc is not null)
            {
                await ConfirmRevocationAsync(guest, repository, uniFiClient, cancellationToken);
                continue;
            }

            if (!eligibilityByUser.TryGetValue(guest.UserObjectId, out var eligibilityTask))
            {
                eligibilityTask = eligibilityService.IsEligibleAsync(guest.UserObjectId, cancellationToken);
                eligibilityByUser[guest.UserObjectId] = eligibilityTask;
            }

            await RevalidateOneAsync(guest, eligibilityTask, repository, uniFiClient, cancellationToken);
        }
    }

    /// <summary>
    /// Re-validates a single guest device against an already-started (and
    /// possibly shared, see <see cref="RevalidateAllAsync"/>) eligibility
    /// check, swallowing (and logging) any failure so one problematic
    /// lookup — e.g. Graph throttling — doesn't stop the rest of the batch
    /// from being processed this cycle.
    /// </summary>
    private async Task RevalidateOneAsync(
        AuthorizedGuest guest,
        Task<bool> eligibilityTask,
        IAuthorizedGuestRepository repository,
        IUniFiClientService uniFiClient,
        CancellationToken cancellationToken)
    {
        try
        {
            var isEligible = await eligibilityTask;
            if (isEligible)
            {
                await repository.MarkValidatedAsync(guest.MacAddress, cancellationToken);
                await BackfillClientIdAsync(guest, repository, uniFiClient, cancellationToken);
                return;
            }

            _logger.LogInformation("Revoking UniFi authorization for {Mac}: user no longer eligible", guest.MacAddress);
            var method = await uniFiClient.UnauthorizeGuestAsync(guest.MacAddress, guest.ClientId, cancellationToken);
            if (method == RevocationMethod.Lookup)
            {
                await repository.DeleteAsync(guest.MacAddress, cancellationToken);
                return;
            }

            // UniFi accepted the stored id, but the device may have been
            // offline and it's unverified that UniFi honours that — keep
            // the row until a lookup-based revoke confirms it.
            await repository.MarkRevokedAsync(guest.MacAddress, cancellationToken);
            _logger.LogInformation("Revoked {Mac} by stored client id; keeping it tracked until it's seen connected and revoked again", guest.MacAddress);
        }
        catch (UniFiClientNotFoundException)
        {
            // Expected for an offline device with no stored client id, every
            // cycle until it reconnects — not worth an error each hour.
            _logger.LogWarning("Couldn't revoke {Mac}: it's offline and has no stored UniFi client id; will retry next cycle", guest.MacAddress);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to re-validate guest {Mac}; leaving their access unchanged this cycle", guest.MacAddress);
        }
    }

    /// <summary>
    /// For a device revoked by stored client id: once it shows up in UniFi's
    /// connected-clients list again, revokes it via that lookup (harmless if
    /// the first revoke worked, essential if it didn't) and only then stops
    /// tracking it. Swallows failures like <see cref="RevalidateOneAsync"/>.
    /// </summary>
    private async Task ConfirmRevocationAsync(
        AuthorizedGuest guest,
        IAuthorizedGuestRepository repository,
        IUniFiClientService uniFiClient,
        CancellationToken cancellationToken)
    {
        try
        {
            await uniFiClient.UnauthorizeGuestAsync(guest.MacAddress, knownClientId: null, cancellationToken);
            await repository.DeleteAsync(guest.MacAddress, cancellationToken);
            _logger.LogInformation("Confirmed revocation of {Mac} (revoked {RevokedAtUtc}); no longer tracking it", guest.MacAddress, guest.RevokedAtUtc);
        }
        catch (UniFiClientNotFoundException)
        {
            // Still offline — the normal state for a revoked device; check again next cycle.
            _logger.LogDebug("Revoked device {Mac} still offline; confirmation pending", guest.MacAddress);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Couldn't confirm revocation of {Mac}; will retry next cycle", guest.MacAddress);
        }
    }

    /// <summary>
    /// Stores the UniFi client UUID for a device tracked before UUIDs were
    /// persisted at sign-in, if the device happens to be connected right now.
    /// Best-effort: a failure here only means trying again next cycle, so
    /// it's logged as a warning rather than failing the device's revalidation.
    /// </summary>
    private async Task BackfillClientIdAsync(
        AuthorizedGuest guest,
        IAuthorizedGuestRepository repository,
        IUniFiClientService uniFiClient,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(guest.ClientId))
        {
            return;
        }

        try
        {
            var clientId = await uniFiClient.FindClientIdAsync(guest.MacAddress, cancellationToken);
            if (clientId is null)
            {
                return;
            }

            await repository.SetClientIdAsync(guest.MacAddress, clientId, cancellationToken);
            _logger.LogInformation("Stored UniFi client id {ClientId} for {Mac}", clientId, guest.MacAddress);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Couldn't backfill the UniFi client id for {Mac}; will retry next cycle", guest.MacAddress);
        }
    }
}
