using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Api.Authorization;

public sealed class CurrentAppUser : ICurrentAppUser
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly VocabulaDbContext _dbContext;
    private Guid? _userId;

    public CurrentAppUser(IHttpContextAccessor httpContextAccessor, VocabulaDbContext dbContext)
    {
        _httpContextAccessor = httpContextAccessor;
        _dbContext = dbContext;
    }

    public async Task<Guid> GetUserIdAsync()
    {
        if (_userId.HasValue)
        {
            return _userId.Value;
        }

        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext == null)
        {
            throw new InvalidOperationException("HTTP context is not available.");
        }

        var user = httpContext.User;
        if (user == null || !user.Identity!.IsAuthenticated)
        {
            throw new InvalidOperationException("User is not authenticated.");
        }

        var identityProvider = user.FindFirstValue("iss");
        var externalSubject = user.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(identityProvider) || string.IsNullOrWhiteSpace(externalSubject))
        {
            throw new InvalidOperationException("Missing iss or sub claim.");
        }

        // Atomic upsert in a single round trip: the partial unique index
        // ix_app_users_identity_provider_external_subject is the backstop, so
        // two concurrent first requests can never both insert. The loser's
        // ON CONFLICT DO NOTHING returns no row, and it reads the winner's row
        // instead of failing with 23505 on a later SaveChanges (the old
        // select-then-insert left the duplicate tracked as Added, which the
        // next SaveChanges in the same request re-inserted).
        // INSERT ... RETURNING is not composable, so enumerate instead of
        // composing FirstOrDefaultAsync over it; it returns at most one row.
        var inserted = await _dbContext.Database
            .SqlQueryRaw<Guid>(
                "INSERT INTO app_users (id, identity_provider, external_subject, created_at) " +
                "VALUES ({0}, {1}, {2}, {3}) " +
                "ON CONFLICT (identity_provider, external_subject) " +
                "WHERE identity_provider IS NOT NULL AND external_subject IS NOT NULL " +
                "DO NOTHING RETURNING id",
                Guid.NewGuid(), identityProvider, externalSubject, DateTimeOffset.UtcNow)
            .ToListAsync();
        var insertedId = inserted.FirstOrDefault();

        Guid userId;
        if (insertedId != Guid.Empty)
        {
            userId = insertedId;
        }
        else
        {
            var existingUser = await _dbContext.AppUsers
                .FirstOrDefaultAsync(u => u.IdentityProvider == identityProvider && u.ExternalSubject == externalSubject);
            if (existingUser == null)
            {
                throw new InvalidOperationException("Failed to create or find the app user.");
            }
            userId = existingUser.Id;
        }

        // Backfill the email from the Cognito token: older rows were created
        // with only iss/sub, and features like the quota whitelist key on
        // normalized_email. Updates only while empty so a user-initiated
        // email change is never overwritten by the token.
        var email = user.FindFirstValue("email");
        if (!string.IsNullOrWhiteSpace(email))
        {
            await _dbContext.Database.ExecuteSqlAsync(
                "UPDATE app_users SET email = {0}, normalized_email = {1} " +
                "WHERE id = {2} AND normalized_email IS NULL",
                email, email.Trim().ToLowerInvariant(), userId);
        }

        _userId = userId;
        return _userId.Value;
    }
}
