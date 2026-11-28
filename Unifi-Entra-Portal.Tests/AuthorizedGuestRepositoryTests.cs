using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Unifi_Entra_Portal.Server.DbModel;
using Unifi_Entra_Portal.Server.Repository;

namespace Unifi_Entra_Portal.Tests;

/// <summary>
/// Uses a real (in-memory) SQLite connection rather than EF Core's InMemory
/// provider, so the unique index on MacAddress and other SQLite-specific
/// behavior are actually exercised.
/// </summary>
public class AuthorizedGuestRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly PortalDbContext _context;
    private readonly AuthorizedGuestRepository _repository;

    public AuthorizedGuestRepositoryTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new PortalDbContext(options);
        _context.Database.EnsureCreated();
        _repository = new AuthorizedGuestRepository(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task UpsertAsync_WhenMacIsNew_AddsRecord()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", null, CancellationToken.None);

        var all = await _repository.GetAllAsync(CancellationToken.None);
        var record = Assert.Single(all);
        Assert.Equal("AA:BB:CC:DD:EE:FF", record.MacAddress);
        Assert.Equal("user-oid-1", record.UserObjectId);
        Assert.Equal("user@example.com", record.UserPrincipalName);
    }

    [Fact]
    public async Task UpsertAsync_WhenMacAlreadyExists_UpdatesExistingRecordInsteadOfDuplicating()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "old@example.com", null, CancellationToken.None);
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-2", "new@example.com", null, CancellationToken.None);

        var all = await _repository.GetAllAsync(CancellationToken.None);
        var record = Assert.Single(all);
        Assert.Equal("user-oid-2", record.UserObjectId);
        Assert.Equal("new@example.com", record.UserPrincipalName);
    }

    [Fact]
    public async Task DeleteAsync_RemovesRecord()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", null, CancellationToken.None);

        await _repository.DeleteAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        Assert.Empty(await _repository.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_WhenMacNotTracked_DoesNotThrow()
    {
        await _repository.DeleteAsync("00:00:00:00:00:00", CancellationToken.None);
    }

    [Fact]
    public async Task MarkValidatedAsync_SetsLastValidatedAtUtc_WithoutChangingAuthorizedAtUtc()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", null, CancellationToken.None);
        var beforeValidation = (await _repository.GetAllAsync(CancellationToken.None)).Single();
        Assert.Null(beforeValidation.LastValidatedAtUtc);

        await _repository.MarkValidatedAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);

        var afterValidation = (await _repository.GetAllAsync(CancellationToken.None)).Single();
        Assert.NotNull(afterValidation.LastValidatedAtUtc);
        Assert.Equal(beforeValidation.AuthorizedAtUtc, afterValidation.AuthorizedAtUtc);
    }

    [Fact]
    public async Task MarkValidatedAsync_WhenMacNotTracked_DoesNotThrow()
    {
        await _repository.MarkValidatedAsync("00:00:00:00:00:00", CancellationToken.None);
    }

    [Fact]
    public async Task UpsertAsync_StoresClientId_AndKeepsItWhenReauthorizedWithoutOne()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", "client-uuid-1", CancellationToken.None);
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", null, CancellationToken.None);

        var record = Assert.Single(await _repository.GetAllAsync(CancellationToken.None));
        Assert.Equal("client-uuid-1", record.ClientId);
    }

    [Fact]
    public async Task SetClientIdAsync_UpdatesTrackedRecord_AndIgnoresUntrackedMac()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", null, CancellationToken.None);

        await _repository.SetClientIdAsync("AA:BB:CC:DD:EE:FF", "client-uuid-1", CancellationToken.None);
        await _repository.SetClientIdAsync("00:00:00:00:00:00", "client-uuid-2", CancellationToken.None);

        var record = Assert.Single(await _repository.GetAllAsync(CancellationToken.None));
        Assert.Equal("client-uuid-1", record.ClientId);
    }

    [Fact]
    public async Task Migrations_WhenUpgradingAnExistingDatabase_KeepExistingRowsWithNullClientId()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<PortalDbContext>().UseSqlite(connection).Options;
        using var context = new PortalDbContext(options);
        var migrator = context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();

        // A database as deployed before ClientId existed, with a row in it.
        await migrator.MigrateAsync("InitialCreate");
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO AuthorizedGuests (MacAddress, UserObjectId, UserPrincipalName, AuthorizedAtUtc) VALUES ('aa:bb:cc:dd:ee:ff', 'user-oid-1', 'user@example.com', '2026-11-01 00:00:00+00:00')");

        await context.Database.MigrateAsync();

        var record = Assert.Single(await context.AuthorizedGuests.ToListAsync());
        Assert.Equal("aa:bb:cc:dd:ee:ff", record.MacAddress);
        Assert.Equal("user-oid-1", record.UserObjectId);
        Assert.Null(record.ClientId);
        Assert.Null(record.RevokedAtUtc);
    }

    [Fact]
    public async Task MarkRevokedAsync_FlagsRecord_AndReauthorizingClearsIt()
    {
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", "client-uuid-1", CancellationToken.None);

        await _repository.MarkRevokedAsync("AA:BB:CC:DD:EE:FF", CancellationToken.None);
        Assert.NotNull(Assert.Single(await _repository.GetAllAsync(CancellationToken.None)).RevokedAtUtc);

        // Signing in again means the user just passed gating again.
        await _repository.UpsertAsync("AA:BB:CC:DD:EE:FF", "user-oid-1", "user@example.com", "client-uuid-1", CancellationToken.None);
        Assert.Null(Assert.Single(await _repository.GetAllAsync(CancellationToken.None)).RevokedAtUtc);
    }
}
