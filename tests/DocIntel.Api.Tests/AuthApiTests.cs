using System.Net;
using DocIntel.Api.Tests.Infrastructure;

namespace DocIntel.Api.Tests;

public sealed class AuthApiTests(DocIntelApiFactory factory) : IClassFixture<DocIntelApiFactory>
{
    [Fact]
    public async Task Logout_returns_204_and_ends_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.CreateSignedInClientAsync("bob");

        var logout = await client.PostAsync("/auth/logout", content: null, ct);
        var me = await client.GetAsync("/auth/me", ct);

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }
}
