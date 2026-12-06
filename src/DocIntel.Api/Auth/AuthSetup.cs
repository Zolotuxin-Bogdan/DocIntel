using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace DocIntel.Api.Auth;

public static class AuthSetup
{
    public const string UserIdClaim = "app_user_id";
    public const string GoogleProvider = "google";
    public const string MicrosoftProvider = "microsoft";

    public static IServiceCollection AddAppAuthentication(this IServiceCollection services, IConfiguration config)
    {
        services.AddScoped<UserService>();

        var auth = services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "docintel.auth";
                o.Cookie.HttpOnly = true;
                // Lax keeps the cookie off cross-site POST/DELETE requests. That is the CSRF protection
                // for this API, which is why the upload endpoint can opt out of antiforgery tokens.
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.ExpireTimeSpan = TimeSpan.FromDays(7);
                o.SlidingExpiration = true;

                // An API must answer 401/403, not redirect to a login page.
                o.Events.OnRedirectToLogin = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                o.Events.OnRedirectToAccessDenied = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            });

        // Each provider is optional, so the app runs locally with only the dev login and no OAuth apps registered.
        var google = config.GetSection("Authentication:Google");
        if (!string.IsNullOrWhiteSpace(google["ClientId"]))
        {
            auth.AddGoogle(o =>
            {
                o.ClientId = google["ClientId"]!;
                o.ClientSecret = Required(google, "ClientSecret", "Google");
                o.Events.OnCreatingTicket = ctx => ProvisionUserAsync(ctx, GoogleProvider);
            });
        }

        var microsoft = config.GetSection("Authentication:Microsoft");
        if (!string.IsNullOrWhiteSpace(microsoft["ClientId"]))
        {
            auth.AddMicrosoftAccount(o =>
            {
                o.ClientId = microsoft["ClientId"]!;
                o.ClientSecret = Required(microsoft, "ClientSecret", "Microsoft");
                o.Events.OnCreatingTicket = ctx => ProvisionUserAsync(ctx, MicrosoftProvider);
            });
        }

        services.AddAuthorization();
        return services;
    }

    public static Guid GetUserId(this ClaimsPrincipal principal)
    {
        var value = principal.FindFirst(UserIdClaim)?.Value;
        return Guid.TryParse(value, out var id)
            ? id
            : throw new InvalidOperationException($"Authenticated principal has no valid '{UserIdClaim}' claim.");
    }

    private static string Required(IConfigurationSection section, string key, string provider) =>
        section[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Authentication:{provider}:{key} is required when ClientId is set.");

    /// <summary>
    /// Maps the external identity to a local user and stores the local id in the auth cookie,
    /// so every request can scope data by owner without another database lookup.
    /// </summary>
    private static async Task ProvisionUserAsync(OAuthCreatingTicketContext ctx, string provider)
    {
        var identity = ctx.Identity ?? throw new InvalidOperationException("External login returned no identity.");
        var providerKey = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? throw new InvalidOperationException($"{provider} login returned no NameIdentifier claim.");

        var users = ctx.HttpContext.RequestServices.GetRequiredService<UserService>();
        var userId = await users.GetOrCreateAsync(
            provider,
            providerKey,
            identity.FindFirst(ClaimTypes.Email)?.Value,
            identity.FindFirst(ClaimTypes.Name)?.Value,
            ctx.HttpContext.RequestAborted);

        identity.AddClaim(new Claim(UserIdClaim, userId.ToString()));
    }
}
