using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;

namespace DocIntel.Api.Auth;

public static class AuthEndpoints
{
    public sealed record MeResponse(Guid Id, string? Name, string? Email);

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app, IHostEnvironment env)
    {
        var group = app.MapGroup("/auth").WithTags("Auth");

        group.MapGet("/login/{provider}", LoginAsync).AllowAnonymous();
        // Cast: a handler taking only HttpContext binds as RequestDelegate, which silently drops the returned IResult.
        group.MapPost("/logout", (Delegate)LogoutAsync).RequireAuthorization();
        group.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(new MeResponse(
                user.GetUserId(),
                user.FindFirst(ClaimTypes.Name)?.Value,
                user.FindFirst(ClaimTypes.Email)?.Value)))
            .RequireAuthorization();

        // Lets you try the API locally and run integration tests without registering OAuth apps.
        // Mapped only outside Production, so the route does not exist in a deployed build.
        if (env.IsDevelopment() || env.IsEnvironment("Testing"))
        {
            group.MapPost("/dev-login", DevLoginAsync).AllowAnonymous();
        }

        return app;
    }

    private static async Task<IResult> LoginAsync(string provider, string? returnUrl, IAuthenticationSchemeProvider schemes)
    {
        var scheme = provider.ToLowerInvariant() switch
        {
            AuthSetup.GoogleProvider => GoogleDefaults.AuthenticationScheme,
            AuthSetup.MicrosoftProvider => MicrosoftAccountDefaults.AuthenticationScheme,
            _ => null
        };

        if (scheme is null || await schemes.GetSchemeAsync(scheme) is null)
        {
            return Results.Problem($"Login provider '{provider}' is not configured.", statusCode: StatusCodes.Status404NotFound);
        }

        var properties = new AuthenticationProperties { RedirectUri = IsLocalUrl(returnUrl) ? returnUrl : "/auth/me" };
        return Results.Challenge(properties, [scheme]);
    }

    private static async Task<IResult> LogoutAsync(HttpContext http)
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    private static async Task<IResult> DevLoginAsync(string? user, UserService users, HttpContext http, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(user) ? "dev" : user.Trim();
        if (name.Length > 64)
        {
            return Results.Problem("User name must be 64 characters or fewer.", statusCode: StatusCodes.Status400BadRequest);
        }

        var userId = await users.GetOrCreateAsync("dev", name, $"{name}@localhost", name, ct);
        var identity = new ClaimsIdentity(
            [
                new Claim(AuthSetup.UserIdClaim, userId.ToString()),
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Email, $"{name}@localhost")
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);

        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.NoContent();
    }

    // Blocks open redirects: only same-site absolute paths, no "//host" or "/\host" tricks.
    private static bool IsLocalUrl(string? url) =>
        !string.IsNullOrEmpty(url)
        && url[0] == '/'
        && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'));
}
