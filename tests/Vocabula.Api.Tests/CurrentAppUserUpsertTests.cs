using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Vocabula.Api.Authorization;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Api.Tests;

/// <summary>
/// Upsert-path tests against SQLite, which enforces the partial unique index
/// ix_app_users_identity_provider_external_subject (the InMemory provider used
/// in CurrentAppUserTests does not), so the concurrent-first-request race is
/// exercised for real.
/// </summary>
public sealed class CurrentAppUserUpsertTests : IDisposable
{
    private const string IdentityProvider = "https://cognito-idp.test.amazonaws.com/test";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<VocabulaDbContext> _options;

    public CurrentAppUserUpsertTests()
    {
        // One shared in-memory database behind two contexts: both contexts
        // see the same data, like two concurrent requests on the same DB.
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<VocabulaDbContext>()
            .UseSqlite(_connection)
            .Options;
        using var db = new VocabulaDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task GetUserIdAsync_ConcurrentFirstRequests_ShareSingleRow()
    {
        const string sub = "race-user";
        await using var db1 = new VocabulaDbContext(_options);
        await using var db2 = new VocabulaDbContext(_options);
        var user1 = new CurrentAppUser(Accessor(IdentityProvider, sub), db1);
        var user2 = new CurrentAppUser(Accessor(IdentityProvider, sub), db2);

        var ids = await Task.WhenAll(user1.GetUserIdAsync(), user2.GetUserIdAsync());

        Assert.Equal(ids[0], ids[1]);
        await using var check = new VocabulaDbContext(_options);
        Assert.Equal(1, await check.AppUsers.CountAsync(
            u => u.IdentityProvider == IdentityProvider && u.ExternalSubject == sub));
    }

    [Fact]
    public async Task GetUserIdAsync_ExistingUser_AdoptsRowWithoutInserting()
    {
        const string sub = "existing-user";
        await using (var seed = new VocabulaDbContext(_options))
        {
            seed.AppUsers.Add(new Core.Domain.AppUser
            {
                Id = Guid.NewGuid(),
                IdentityProvider = IdentityProvider,
                ExternalSubject = sub,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new VocabulaDbContext(_options);
        var user = new CurrentAppUser(Accessor(IdentityProvider, sub), db);

        var userId = await user.GetUserIdAsync();

        Assert.NotEqual(Guid.Empty, userId);
        await using var check = new VocabulaDbContext(_options);
        Assert.Equal(1, await check.AppUsers.CountAsync(
            u => u.IdentityProvider == IdentityProvider && u.ExternalSubject == sub));
        Assert.Equal(userId, (await check.AppUsers.SingleAsync(
            u => u.IdentityProvider == IdentityProvider && u.ExternalSubject == sub)).Id);
    }

    private static IHttpContextAccessor Accessor(string iss, string sub)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("iss", iss),
            new Claim("sub", sub)
        }, "Test"));
        var httpContext = new DefaultHttpContext { User = principal };
        var mock = new Mock<IHttpContextAccessor>();
        mock.SetupGet(x => x.HttpContext).Returns(httpContext);
        return mock.Object;
    }
}
