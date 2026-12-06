using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Auth;

public sealed class UserService(AppDbContext db)
{
    /// <summary>Returns the local user id for an external identity, creating the user on first sign-in.</summary>
    public async Task<Guid> GetOrCreateAsync(
        string provider, string providerKey, string? email, string? displayName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);

        var existing = await db.Users.SingleOrDefaultAsync(u => u.Provider == provider && u.ProviderKey == providerKey, ct);
        if (existing is not null)
        {
            // Keep profile data fresh; the provider is the source of truth for name and email.
            existing.Email = email;
            existing.DisplayName = displayName;
            await db.SaveChangesAsync(ct);
            return existing.Id;
        }

        var user = new AppUser { Provider = provider, ProviderKey = providerKey, Email = email, DisplayName = displayName };
        db.Users.Add(user);

        try
        {
            await db.SaveChangesAsync(ct);
            return user.Id;
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Two first sign-ins raced (e.g. two tabs). The other request created the user, so reuse it.
            db.ChangeTracker.Clear();
            return await db.Users
                .Where(u => u.Provider == provider && u.ProviderKey == providerKey)
                .Select(u => u.Id)
                .SingleAsync(ct);
        }
    }
}
