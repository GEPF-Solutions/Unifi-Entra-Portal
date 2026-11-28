using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Unifi_Entra_Portal.Server.Infrastructure;
using Unifi_Entra_Portal.Server.Services;
using Unifi_Entra_Portal.Server.Services.Abstractions;

namespace Unifi_Entra_Portal.Tests;

public class UniFiClientServiceTests
{
    private static UniFiSettings DefaultSettings() => new()
    {
        ApiKey = "test-api-key",
        UseCloudConnector = true,
        ConsoleId = "console-1",
        SiteId = "11111111-1111-1111-1111-111111111111",
        AuthorizeDurationMinutes = 1000000,
        GuestNetworkCidr = "10.10.60.0/24",
        ClientLookupMaxAttempts = 3,
    };

    private static UniFiClientService CreateNoDelayService(UniFiSettings settings, FakeHttpMessageHandler handler) =>
        new(Options.Create(settings), NullLogger<UniFiClientService>.Instance, handler, retryDelay: TimeSpan.Zero);

    private static HttpResponseMessage ClientListResponse(string clientId, string? ipAddress = null) => new(HttpStatusCode.OK)
    {
        Content = System.Net.Http.Json.JsonContent.Create(new { data = new[] { new { id = clientId, ipAddress } } }),
    };

    private static HttpResponseMessage EmptyClientListResponse() => new(HttpStatusCode.OK)
    {
        Content = System.Net.Http.Json.JsonContent.Create(new { data = Array.Empty<object>() }),
    };

    // Body copied from a real UniFi rejection.
    private static HttpResponseMessage NotGuestResponse() => new(HttpStatusCode.UnprocessableEntity)
    {
        Content = System.Net.Http.Json.JsonContent.Create(new
        {
            statusCode = 422,
            statusName = "UNPROCESSABLE_ENTITY",
            code = "api.client.not-guest",
            message = "Client is not a guest",
        }),
    };

    [Fact]
    public async Task AuthorizeGuestAsync_LooksUpClientByMacThenSendsAuthorizeAction()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = new UniFiClientService(Options.Create(DefaultSettings()), NullLogger<UniFiClientService>.Instance, handler);

        await service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);

        var lookup = handler.Requests[0];
        Assert.Equal(HttpMethod.Get, lookup.Method);
        Assert.Contains("/v1/sites/11111111-1111-1111-1111-111111111111/clients?filter=", lookup.Path);
        Assert.Contains("macAddress.eq", Uri.UnescapeDataString(lookup.Path ?? string.Empty));

        var action = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, action.Method);
        Assert.EndsWith("/v1/sites/11111111-1111-1111-1111-111111111111/clients/client-uuid-1/actions", action.Path);
        Assert.Contains("\"action\":\"AUTHORIZE_GUEST_ACCESS\"", action.Body);
        Assert.Contains("\"timeLimitMinutes\":1000000", action.Body);
    }

    [Fact]
    public async Task AuthorizeGuestIfOnGuestNetworkAsync_WhenClientIpIsInsideConfiguredCidr_SendsAuthorizeActionWithExplicitDuration()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1", ipAddress: "10.10.60.42"), new HttpResponseMessage(HttpStatusCode.OK));
        var settings = DefaultSettings();
        settings.AuthorizeDurationMinutes = 43200;
        var service = new UniFiClientService(Options.Create(settings), NullLogger<UniFiClientService>.Instance, handler);

        await service.AuthorizeGuestIfOnGuestNetworkAsync("AA:BB:CC:DD:EE:FF", 1440, CancellationToken.None);

        var action = handler.Requests[1];
        Assert.Contains("\"action\":\"AUTHORIZE_GUEST_ACCESS\"", action.Body);
        // Explicit duration used, not the (deliberately different) configured AuthorizeDurationMinutes.
        Assert.Contains("\"timeLimitMinutes\":1440", action.Body);
    }

    [Fact]
    public async Task AuthorizeGuestIfOnGuestNetworkAsync_WhenClientIpIsOutsideConfiguredCidr_ThrowsAndDoesNotSendAction()
    {
        // e.g. a device actually connected to the internal SSID's subnet.
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1", ipAddress: "192.168.12.86"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = new UniFiClientService(Options.Create(DefaultSettings()), NullLogger<UniFiClientService>.Instance, handler);

        await Assert.ThrowsAsync<GuestNotOnGuestNetworkException>(
            () => service.AuthorizeGuestIfOnGuestNetworkAsync("AA:BB:CC:DD:EE:FF", 1440, CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AuthorizeGuestIfOnGuestNetworkAsync_WhenClientHasNoIpAddress_ThrowsAndDoesNotSendAction()
    {
        var handler = new FakeHttpMessageHandler(
            ClientListResponse("client-uuid-1", ipAddress: null),
            ClientListResponse("client-uuid-1", ipAddress: null),
            ClientListResponse("client-uuid-1", ipAddress: null));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await Assert.ThrowsAsync<GuestNotOnGuestNetworkException>(
            () => service.AuthorizeGuestIfOnGuestNetworkAsync("AA:BB:CC:DD:EE:FF", 1440, CancellationToken.None));

        // Every attempt was a lookup; no action was sent.
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task AuthorizeGuestIfOnGuestNetworkAsync_WhenIpAppearsOnLaterLookup_RetriesThenSendsAction()
    {
        // UniFi lists a freshly-associated device before it reports its DHCP lease.
        var handler = new FakeHttpMessageHandler(
            ClientListResponse("client-uuid-1", ipAddress: null),
            ClientListResponse("client-uuid-1", ipAddress: "10.10.60.42"),
            new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await service.AuthorizeGuestIfOnGuestNetworkAsync("AA:BB:CC:DD:EE:FF", 1440, CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[2].Method);
    }

    [Fact]
    public async Task AuthorizeGuestIfOnGuestNetworkAsync_WhenGuestNetworkCidrIsNotConfigured_ThrowsAndMakesNoRequests()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1", ipAddress: "10.10.60.42"), new HttpResponseMessage(HttpStatusCode.OK));
        var settings = DefaultSettings();
        settings.GuestNetworkCidr = string.Empty;
        var service = new UniFiClientService(Options.Create(settings), NullLogger<UniFiClientService>.Instance, handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.AuthorizeGuestIfOnGuestNetworkAsync("AA:BB:CC:DD:EE:FF", 1440, CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UnauthorizeGuestAsync_SendsActionWithoutTimeLimit()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = new UniFiClientService(Options.Create(DefaultSettings()), NullLogger<UniFiClientService>.Instance, handler);

        await service.UnauthorizeGuestAsync("AA:BB:CC:DD:EE:FF", null, CancellationToken.None);

        var action = handler.Requests[1];
        Assert.Contains("\"action\":\"UNAUTHORIZE_GUEST_ACCESS\"", action.Body);
        Assert.DoesNotContain("timeLimitMinutes", action.Body);
    }

    [Fact]
    public async Task AuthorizeGuestAsync_SetsApiKeyHeaderOnBothRequests()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = new UniFiClientService(Options.Create(DefaultSettings()), NullLogger<UniFiClientService>.Instance, handler);

        await service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.All(handler.Requests, r => Assert.Equal("test-api-key", r.ApiKeyHeader));
    }

    [Fact]
    public async Task AuthorizeGuestAsync_UsesCloudConnectorBaseUrl_WhenUseCloudConnectorIsTrue()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = new UniFiClientService(Options.Create(DefaultSettings()), NullLogger<UniFiClientService>.Instance, handler);

        await service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.All(handler.Requests, r => Assert.Equal("api.ui.com", r.Host));
    }

    [Fact]
    public async Task AuthorizeGuestAsync_WhenNoConnectedClientHasThatMac_ThrowsAndDoesNotSendAction()
    {
        var handler = new FakeHttpMessageHandler(EmptyClientListResponse(), EmptyClientListResponse(), EmptyClientListResponse());
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await Assert.ThrowsAsync<UniFiClientNotFoundException>(() => service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None));

        // Every attempt was a lookup; no action was sent.
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task AuthorizeGuestAsync_WhenClientAppearsOnLaterLookup_RetriesThenSendsAction()
    {
        var handler = new FakeHttpMessageHandler(EmptyClientListResponse(), ClientListResponse("client-uuid-1"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.EndsWith("/clients/client-uuid-1/actions", handler.Requests[2].Path);
    }

    [Fact]
    public async Task AuthorizeGuestAsync_WhenLookupFails_ThrowsAndDoesNotSendAction()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var service = new UniFiClientService(Options.Create(DefaultSettings()), NullLogger<UniFiClientService>.Instance, handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AuthorizeGuestAsync_ReturnsTheClientIdItAuthorized()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        var clientId = await service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.Equal("client-uuid-1", clientId);
    }

    [Fact]
    public async Task AuthorizeGuestAsync_WhenClientRecordHasExtraFields_StillParsesIt()
    {
        // The shape the live API returns — the extra fields are only logged,
        // and must never break the lookup whatever their exact JSON type.
        var listResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = System.Net.Http.Json.JsonContent.Create(new
            {
                data = new[]
                {
                    new
                    {
                        id = "client-uuid-1",
                        ipAddress = "10.10.60.42",
                        type = "WIRELESS",
                        access = new { type = "GUEST" },
                        connectedAt = "2026-11-16T16:55:00Z",
                        uplinkDeviceId = "ap-uuid-1",
                        macAddress = "aa:bb:cc:dd:ee:ff",
                        name = "Some Phone",
                    },
                },
            }),
        };
        var handler = new FakeHttpMessageHandler(listResponse, new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        var clientId = await service.AuthorizeGuestAsync("aa:bb:cc:dd:ee:ff", CancellationToken.None);

        Assert.Equal("client-uuid-1", clientId);
    }

    [Fact]
    public async Task AuthorizeGuestAsync_WhenUniFiBrieflySaysNotGuest_RetriesTheActionThenSucceeds()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), NotGuestResponse(), new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[2].Method);
    }

    [Fact]
    public async Task AuthorizeGuestAsync_WhenUniFiKeepsSayingNotGuest_ThrowsNotGuest()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), NotGuestResponse(), NotGuestResponse());
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await Assert.ThrowsAsync<UniFiClientNotGuestException>(() => service.AuthorizeGuestAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None));

        // One lookup, then two authorize attempts.
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task UnauthorizeGuestAsync_WithKnownClientId_SendsActionWithoutLookup()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        var method = await service.UnauthorizeGuestAsync("AA:BB:CC:DD:EE:FF", "stored-uuid", CancellationToken.None);

        Assert.Equal(RevocationMethod.StoredClientId, method);
        var action = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, action.Method);
        Assert.EndsWith("/clients/stored-uuid/actions", action.Path);
        Assert.Contains("\"action\":\"UNAUTHORIZE_GUEST_ACCESS\"", action.Body);
    }

    [Fact]
    public async Task UnauthorizeGuestAsync_WhenKnownClientIdIsRejected_FallsBackToLookupByMac()
    {
        var handler = new FakeHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.NotFound),
            ClientListResponse("current-uuid"),
            new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        var method = await service.UnauthorizeGuestAsync("AA:BB:CC:DD:EE:FF", "stale-uuid", CancellationToken.None);

        Assert.Equal(RevocationMethod.Lookup, method);
        Assert.Equal(3, handler.Requests.Count);
        Assert.EndsWith("/clients/stale-uuid/actions", handler.Requests[0].Path);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.EndsWith("/clients/current-uuid/actions", handler.Requests[2].Path);
    }

    [Fact]
    public async Task UnauthorizeGuestAsync_WhenKnownClientIdIsNotGuest_FallsBackWithoutRetrying()
    {
        var handler = new FakeHttpMessageHandler(NotGuestResponse(), ClientListResponse("current-uuid"), new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await service.UnauthorizeGuestAsync("AA:BB:CC:DD:EE:FF", "stored-uuid", CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.EndsWith("/clients/current-uuid/actions", handler.Requests[2].Path);
    }

    [Fact]
    public async Task UnauthorizeGuestAsync_WithoutClientIdWhenDeviceIsOffline_ThrowsNotFound()
    {
        var handler = new FakeHttpMessageHandler(EmptyClientListResponse());
        var service = CreateNoDelayService(DefaultSettings(), handler);

        await Assert.ThrowsAsync<UniFiClientNotFoundException>(
            () => service.UnauthorizeGuestAsync("AA:BB:CC:DD:EE:FF", null, CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task FindClientIdAsync_ReturnsIdOrNull()
    {
        var handler = new FakeHttpMessageHandler(ClientListResponse("client-uuid-1"), EmptyClientListResponse());
        var service = CreateNoDelayService(DefaultSettings(), handler);

        Assert.Equal("client-uuid-1", await service.FindClientIdAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None));
        Assert.Null(await service.FindClientIdAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None));
        Assert.Equal(2, handler.Requests.Count);
    }
}
