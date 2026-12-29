using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Infrastructure.Persistence;
using UmbracoPrism.Core.Persistence;

namespace UmbracoPrism.Core.IntegrationTests;

/// <summary>
/// Two members of one tenant set up biometric sign-in on the same phone. The app keeps one device
/// id per install, so both registrations carry the same id. This needs the real database: the
/// table's unique index decides the outcome, and a mocked database has none.
/// </summary>
[Collection(BootedTestSite.Name)]
public sealed class SharedDeviceTests(TestSiteFactory factory)
{
    private const string Authority = "https://idp.example.com/realms/shared-device";
    private const string ClientId = "client-shared-device";
    private const string BiometricPath = "/umbraco/prism/mobile/biometric";

    [Fact]
    public async Task A_second_member_can_register_on_the_same_phone_and_the_first_keeps_theirs()
    {
        var host = SeedTenant();
        var deviceId = Guid.NewGuid().ToString();

        (await SendAsync(host, "member-1", HttpMethod.Post, "register", deviceId)).Should().Be(HttpStatusCode.OK);
        (await SendAsync(host, "member-2", HttpMethod.Post, "register", deviceId)).Should().Be(HttpStatusCode.OK,
            "a phone another member already registered must not stop this one");
        (await SendAsync(host, "member-2", HttpMethod.Post, "register", deviceId)).Should().Be(HttpStatusCode.OK);

        CredentialsOn(deviceId).Select(c => (c.UserId, Revoked: c.RevokedAt is not null))
            .Should().BeEquivalentTo([("member-1", false), ("member-2", false)],
                "each member has one credential, and registering again replaces only their own");

        (await SendAsync(host, "member-2", HttpMethod.Delete, $"unenrol/{deviceId}")).Should().Be(HttpStatusCode.NoContent);

        CredentialsOn(deviceId).Select(c => (c.UserId, Revoked: c.RevokedAt is not null))
            .Should().BeEquivalentTo([("member-1", false), ("member-2", true)]);
    }

    private string SeedTenant()
    {
        MemberSessionCookie.WaitForPrismTables(factory.Services);
        var host = $"shared-{Guid.NewGuid():N}.example.com";
        using var db = factory.Services.GetRequiredService<IUmbracoDatabaseFactory>().CreateDatabase();
        db.Insert(new PrismTenantSchema
        {
            Name = host,
            Hostname = host,
            OidcAuthority = Authority,
            OidcClientId = ClientId,
            AllowBiometricLogin = true,
        });
        return host;
    }

    private List<PrismDeviceCredentialSchema> CredentialsOn(string deviceId)
    {
        using var db = factory.Services.GetRequiredService<IUmbracoDatabaseFactory>().CreateDatabase();
        return db.Fetch<PrismDeviceCredentialSchema>("WHERE DeviceId = @0", deviceId);
    }

    private async Task<HttpStatusCode> SendAsync(string host, string member, HttpMethod method, string path, string? registerDeviceId = null)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("iss", Authority),
            new Claim("aud", ClientId),
            new Claim("sub", member),
            new Claim("oid", member),
        ], "PrismMemberCookie"));
        var session = await MemberSessionCookie.IssueAsync(
            factory.Services, principal, DateTimeOffset.UtcNow.AddHours(1), refreshToken: $"refresh-{member}");

        using var client = factory.CreateClient(new()
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri($"https://{host}"),
        });
        using var request = new HttpRequestMessage(method, $"{BiometricPath}/{path}");
        request.Headers.Add("Cookie", session.Cookie);
        if (registerDeviceId is not null)
        {
            request.Content = JsonContent.Create(new { deviceId = registerDeviceId, platform = "ios" });
        }

        return (await client.SendAsync(request)).StatusCode;
    }
}
