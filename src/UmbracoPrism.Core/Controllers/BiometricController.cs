using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Umbraco.Cms.Infrastructure.Persistence;
using UmbracoPrism.Core.Controllers.Models;
using UmbracoPrism.Core.Logging;
using UmbracoPrism.Core.Models;
using UmbracoPrism.Core.Persistence;
using UmbracoPrism.Core.Services;

namespace UmbracoPrism.Core.Controllers;

/// <summary>
/// Handles biometric device registration and token exchange for mobile app users.
/// Registration requires an authenticated PrismMemberCookie session; exchange is
/// unauthenticated — the BiometricToken JWT is the sole credential.
///
/// SEC-PT2-009 ANTIFORGERY POLICY: This controller is a Capacitor mobile app API.
/// [IgnoreAntiforgeryToken] is deliberate — mobile native apps cannot obtain or
/// forward the ASP.NET Core antiforgery cookie+header pair. CSRF protection is
/// provided by: (1) cookie auth with SameSite=Lax, (2) JSON-only Content-Type
/// requirement (blocks simple form POSTs from cross-origin), (3) Capacitor origin
/// check (IsCapacitorOrigin) on the unauthenticated Exchange endpoint.
/// Any new browser-facing form-POST endpoint MUST use [ValidateAntiForgeryToken].
/// </summary>
[Route("umbraco/prism/mobile/biometric")]
[Authorize(AuthenticationSchemes = "PrismMemberCookie")]
[IgnoreAntiforgeryToken]
public class BiometricController(
    IUmbracoDatabaseFactory databaseFactory,
    IBiometricTokenService biometricTokenService,
    IRefreshTokenEncryptionService encryptionService,
    IPrismContext prismContext,
    IPrismTokenRefreshService tokenRefreshService,
    ISecretVaultService vault,
    IOptions<PrismBiometricOptions> biometricOptions,
    IExchangeRateLimitService exchangeRateLimitService,
    IWebHostEnvironment environment,
    ILogger<BiometricController> logger) : Controller
{
    /// <summary>
    /// Registers a biometric credential for the authenticated user's device.
    /// Issues a signed BiometricToken JWT, encrypts the active Entra refresh token,
    /// and persists the credential record. Upserts if this member already has a record for
    /// this tenant + device combination; another member's record on the same device is untouched.
    /// </summary>
    /// <remarks>
    /// Explicit <c>PrismStrictIsolation</c> on top of the class-level cookie requirement:
    /// this is a JSON API a device credential gets registered under, so a mismatched-tenant
    /// principal should get a hard 403, not fall through to whatever anonymous behavior a
    /// browser-facing page might reasonably have. Redundant with the automatic
    /// OnValidatePrincipal check on the PrismMemberCookie scheme for the normal case — kept
    /// here as an explicit, self-documenting backstop.
    /// </remarks>
    [HttpPost("register")]
    [Authorize(Policy = "PrismStrictIsolation")]
    public async Task<IActionResult> Register([FromBody] BiometricRegistrationRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // 1. Verify tenant context
        var tenant = prismContext.CurrentTenant;
        if (tenant == null)
        {
            logger.LogWarning("Biometric register: no tenant context resolved");
            return BadRequest(new { error = "No tenant context available." });
        }

        // Check if biometric login is enabled for this tenant
        if (!tenant.AllowBiometricLogin)
        {
            logger.LogInformation("Biometric {Action}: disabled for tenant {TenantId}", "Register", tenant.Id);
            return StatusCode(403, new { error = "Biometric login is not enabled for this tenant." });
        }

        // 2. Extract user OID from cookie claims
        var userOid = User.FindFirst("oid")?.Value
            ?? User.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;

        if (string.IsNullOrWhiteSpace(userOid))
        {
            logger.LogWarning("Biometric register: user OID claim not found in principal");
            return Unauthorized(new { error = "User identity could not be determined." });
        }

        // 3. Extract the Entra refresh token from the active session
        var authResult = await HttpContext.AuthenticateAsync("PrismMemberCookie");
        if (!authResult.Succeeded || authResult.Properties == null)
        {
            logger.LogWarning("Biometric register: authentication result unavailable");
            return Unauthorized(new { error = "Session authentication failed." });
        }

        var tokens = authResult.Properties.GetTokens();
        var refreshToken = tokens?.FirstOrDefault(t => t.Name == "refresh_token")?.Value;

        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            logger.LogWarning("Biometric register: no refresh token in session for user {UserOid}", userOid);
            return BadRequest(new { error = "No refresh token available in current session." });
        }

        // 4. Issue the BiometricToken JWT
        var lifetime = TimeSpan.FromDays(biometricOptions.Value.TokenLifetimeDays);
        var tenantId = tenant.Id.ToString(CultureInfo.InvariantCulture);
        var jwt = biometricTokenService.IssueToken(request.DeviceId, tenantId, userOid, lifetime);

        // 5. Hash the JWT (never store the raw token server-side)
        var tokenHash = biometricTokenService.HashToken(jwt);

        // 6. Encrypt the refresh token (AES-256-GCM)
        var refreshTokenEnc = encryptionService.Encrypt(refreshToken, BiometricCredentialContext.For(tenantId, userOid, request.DeviceId));

        // 7. Persist (upsert by TenantId + UserId + DeviceId)
        var expiresAt = DateTime.UtcNow.Add(lifetime);

        using var db = databaseFactory.CreateDatabase();

        var existing = db.FirstOrDefault<PrismDeviceCredentialSchema>(
            "WHERE TenantId = @0 AND DeviceId = @1 AND UserId = @2", tenantId, request.DeviceId, userOid);

        if (existing != null)
        {
            existing.TokenHash = tokenHash;
            existing.RefreshTokenEnc = refreshTokenEnc;
            existing.ExpiresAt = expiresAt;
            existing.RegisteredAt = DateTime.UtcNow;
            existing.RevokedAt = null;
            existing.FailedAttempts = 0;
            existing.LockedUntil = null;
            existing.LastUsedAt = null;
            existing.DeviceName = request.DeviceName;
            existing.Platform = request.Platform;
            db.Update(existing);

            logger.LogInformation(
                "Biometric register: upserted credential for device {DeviceId} tenant {TenantId}",
                LogScrub.Line(request.DeviceId), tenantId);
        }
        else
        {
            var record = new PrismDeviceCredentialSchema
            {
                DeviceId = request.DeviceId,
                TenantId = tenantId,
                UserId = userOid,
                DeviceName = request.DeviceName,
                TokenHash = tokenHash,
                RefreshTokenEnc = refreshTokenEnc,
                FailedAttempts = 0,
                RegisteredAt = DateTime.UtcNow,
                ExpiresAt = expiresAt,
                Platform = request.Platform,
            };
            db.Insert(record);

            logger.LogInformation(
                "Biometric register: created credential for device {DeviceId} tenant {TenantId}",
                LogScrub.Line(request.DeviceId), tenantId);
        }

        // 8. Return the token to the client (stored in device Keychain/Keystore)
        return Ok(new BiometricRegistrationResponse
        {
            BiometricToken = jwt,
            ExpiresAt = expiresAt,
        });
    }

    /// <summary>
    /// Exchanges a BiometricToken JWT for a PrismMemberCookie session.
    /// This endpoint is unauthenticated — the biometric token IS the credential.
    /// Performs rolling refresh token rotation on every successful exchange.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("exchange")]
    public async Task<IActionResult> Exchange([FromBody] BiometricExchangeRequest request)
    {
        if (!ModelState.IsValid)
        {
            LogExchangeAudit("Failure", "token_invalid", tokenId: null, tenantId: null);
            return BadRequest(ModelState);
        }

        // Allow Capacitor app origins (iOS: capacitor://localhost, Android: http://localhost)
        // so the www/index.html startup shell can call this endpoint cross-origin.
        var requestOrigin = Request.Headers.Origin.ToString();
        if (IsCapacitorOrigin(requestOrigin))
        {
            Response.Headers.Append("Access-Control-Allow-Origin", requestOrigin);
            Response.Headers.Append("Access-Control-Allow-Credentials", "true");
        }

        // ── Rate limit checks (fail fast, before expensive validation) ──

        var clientIp = GetClientIp();
        var (ipLimited, ipRetry) = exchangeRateLimitService.CheckIpLimit(clientIp);
        if (ipLimited)
        {
            LogExchangeAudit("Failure", "rate_limited", tokenId: null, tenantId: null);
            Response.Headers.Append("Retry-After", ipRetry.ToString(CultureInfo.InvariantCulture));
            return StatusCode(429, new { error = "rate_limited" });
        }

        var tokenHash = biometricTokenService.HashToken(request.BiometricToken);

        var (tokenLimited, tokenRetry) = exchangeRateLimitService.CheckTokenLimit(tokenHash);
        if (tokenLimited)
        {
            LogExchangeAudit("Failure", "rate_limited", tokenId: null, tenantId: null);
            Response.Headers.Append("Retry-After", tokenRetry.ToString(CultureInfo.InvariantCulture));
            return StatusCode(429, new { error = "rate_limited" });
        }

        // ── Standard exchange flow ──
        // Wrapped whole: this is a public, unauthenticated, attacker-reachable endpoint — the
        // biometric token IS the credential — so any unexpected exception anywhere below (a cold
        // DB connection, a transient vault/Entra call, anything not already covered by a narrower
        // catch) must degrade to a generic rejected-exchange response, never an unhandled 500
        // that could leak internals. Found live: a real (if not locally reproducible from any
        // payload shape tried — this is defense-in-depth, not a fix for a pinned root cause) 500
        // on a cold host near a request with no token.
        try
        {
            return await ExecuteExchangeAsync(request, tokenHash);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Biometric exchange: unexpected failure");
            LogExchangeAudit("Failure", "internal_error", tokenId: null, tenantId: null);
            return StatusCode(400, new { error = "exchange_failed" });
        }
    }

    private async Task<IActionResult> ExecuteExchangeAsync(BiometricExchangeRequest request, string tokenHash)
    {
        // 1. Verify tenant context
        var tenant = prismContext.CurrentTenant;
        if (tenant == null)
        {
            logger.LogWarning("Biometric exchange: no tenant context resolved");
            LogExchangeAudit("Failure", "token_invalid", tokenId: null, tenantId: null);
            return BadRequest(new { error = "No tenant context available." });
        }

        // Check if biometric login is enabled for this tenant
        if (!tenant.AllowBiometricLogin)
        {
            logger.LogInformation("Biometric {Action}: disabled for tenant {TenantId}", "Exchange", tenant.Id);
            LogExchangeAudit("Failure", "biometric_disabled", tokenId: null, tenantId: tenant.Id.ToString(CultureInfo.InvariantCulture));
            return StatusCode(403, new { error = "Biometric login is not enabled for this tenant." });
        }

        // 2. Validate biometric token JWT (signature, lifetime, claims)
        var tenantId = tenant.Id.ToString(CultureInfo.InvariantCulture);
        BiometricTokenClaims claims;
        try
        {
            claims = biometricTokenService.ValidateToken(request.BiometricToken);
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            logger.LogWarning("Biometric exchange: token validation failed — {Reason}", ex.Message);
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "token_invalid", tokenId: null, tenantId: tenantId);
            return Unauthorized(new { error = "biometric_token_invalid" });
        }

        // 3. Defence-in-depth: assert JWT tenantId matches the current request tenant.
        //    Even though JWT signature validation covers this, an explicit check ensures
        //    a misconfigured signing key can never leak across tenant boundaries.
        if (!string.Equals(claims.TenantId, tenantId, StringComparison.Ordinal))
        {
            logger.LogWarning("Biometric exchange: tenant mismatch (token={TokenTid}, request={RequestTid})",
                claims.TenantId, tenantId);
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "tenant_mismatch", tokenId: null, tenantId: tenantId);
            return Unauthorized(new { error = "tenant_mismatch" });
        }

        // 4. Look up the credential row (tokenHash already computed above)
        using var db = databaseFactory.CreateDatabase();
        var credential = db.FirstOrDefault<PrismDeviceCredentialSchema>(
            "WHERE TokenHash = @0 AND TenantId = @1 AND UserId = @2",
            tokenHash, claims.TenantId, claims.UserOid);

        if (credential == null)
        {
            logger.LogWarning("Biometric exchange: no credential found for token hash");
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "token_invalid", tokenId: null, tenantId: tenantId);
            return Unauthorized(new { error = "biometric_token_invalid" });
        }

        // 5. Assert not revoked and not expired
        if (credential.RevokedAt != null)
        {
            logger.LogWarning("Biometric exchange: credential has been revoked");
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "token_invalid", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "biometric_token_invalid" });
        }

        if (credential.ExpiresAt <= DateTime.UtcNow)
        {
            logger.LogWarning("Biometric exchange: credential has expired");
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "token_invalid", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "biometric_token_invalid" });
        }

        // 6. DeviceId binding check — JWT deviceId must match DB row
        if (!string.Equals(credential.DeviceId, claims.DeviceId, StringComparison.Ordinal))
        {
            logger.LogWarning("Biometric exchange: device mismatch (token={TokenDev}, db={DbDev})",
                claims.DeviceId, credential.DeviceId);
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "device_mismatch", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "device_mismatch" });
        }

        // 7. UserId binding check — prevent cross-user token substitution
        if (!string.Equals(credential.UserId, claims.UserOid, StringComparison.Ordinal))
        {
            logger.LogWarning("Biometric exchange: userId mismatch (token={TokenUid}, db={DbUid})",
                claims.UserOid, credential.UserId);
            exchangeRateLimitService.RecordTokenFailure(tokenHash);
            LogExchangeAudit("Failure", "token_invalid", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "biometric_token_invalid" });
        }

        // 8. Decrypt the stored Entra refresh token
        string refreshToken;
        try
        {
            refreshToken = encryptionService.Decrypt(credential.RefreshTokenEnc, BiometricCredentialContext.For(credential.TenantId, credential.UserId, credential.DeviceId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Biometric exchange: failed to decrypt refresh token for device {DeviceId}", credential.DeviceId);
            LogExchangeAudit("Failure", "credential_refresh_failed", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "credential_refresh_failed" });
        }

        // 9. Call Entra /token endpoint with the decrypted refresh_token
        if (string.IsNullOrWhiteSpace(tenant.EntraTenantId) ||
            string.IsNullOrWhiteSpace(tenant.EntraClientId) ||
            string.IsNullOrWhiteSpace(tenant.SecretKeyName))
        {
            logger.LogWarning("Biometric exchange: tenant missing Entra configuration");
            LogExchangeAudit("Failure", "credential_refresh_failed", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "credential_refresh_failed" });
        }

        var clientSecret = await vault.GetSecretAsync(tenant.SecretKeyName);
        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            logger.LogWarning("Biometric exchange: client secret could not be resolved from vault");
            LogExchangeAudit("Failure", "credential_refresh_failed", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "credential_refresh_failed" });
        }

        var tokenEndpoint = $"https://{tenant.EntraTenantId}.ciamlogin.com/{tenant.EntraTenantId}/oauth2/v2.0/token";
        var formParameters = new Dictionary<string, string>
        {
            { "client_id", tenant.EntraClientId },
            { "client_secret", clientSecret },
            { "grant_type", "refresh_token" },
            { "refresh_token", refreshToken },
            { "scope", $"openid profile offline_access {tenant.EntraClientId}/.default" }
        };

        var tokenResult = await tokenRefreshService.RefreshAsync(
            tokenEndpoint, formParameters, HttpContext.RequestAborted);

        if (!tokenResult.Success || tokenResult.AccessToken == null)
        {
            logger.LogWarning("Biometric exchange: Entra token refresh failed for device {DeviceId}", credential.DeviceId);
            LogExchangeAudit("Failure", "credential_refresh_failed", tokenId: credential.Id, tenantId: tenantId);
            return Unauthorized(new { error = "credential_refresh_failed" });
        }

        // 10. Rolling rotation — re-encrypt and store the new refresh token
        var newRefreshToken = tokenResult.RefreshToken ?? refreshToken;
        credential.RefreshTokenEnc = encryptionService.Encrypt(newRefreshToken, BiometricCredentialContext.For(credential.TenantId, credential.UserId, credential.DeviceId));
        credential.LastUsedAt = DateTime.UtcNow;
        db.Update(credential);

        // 11. Success — reset rate-limit counter for this token
        exchangeRateLimitService.ResetTokenFailures(tokenHash);

        logger.LogInformation(
            "Biometric exchange: successful for device {DeviceId} tenant {TenantId}",
            credential.DeviceId, tenantId);
        LogExchangeAudit("Success", failureReason: null, tokenId: credential.Id, tenantId: tenantId);

        // 12. Build ClaimsPrincipal and issue PrismMemberCookie
        var identity = new ClaimsIdentity("PrismMemberCookie");
        identity.AddClaim(new Claim("oid", claims.UserOid));
        identity.AddClaim(new Claim("tid", tenant.EntraTenantId));
        // Marks this session as established via the backchannel refresh_token grant above, never
        // through "PrismEntraID"'s own interactive OIDC challenge — so Entra has no browser-side
        // SSO session cookie for this WebView at all. AccountController.Logout() reads this claim
        // to skip signing out of "PrismEntraID" for exactly this session (nothing there for Entra
        // to unambiguously end — with no id_token_hint to give it, Entra's own end-session
        // endpoint falls back to an interactive account-chooser instead of a clean redirect).
        identity.AddClaim(new Claim("prism_auth_method", "biometric"));
        AddDisplayClaimsFromIdToken(identity, tokenResult.IdToken);

        var principal = new ClaimsPrincipal(identity);

        var expiresAt = DateTimeOffset.UtcNow
            .AddSeconds(tokenResult.ExpiresIn ?? 3600)
            .ToString("o");

        var authProps = new AuthenticationProperties();
        authProps.StoreTokens([
            new AuthenticationToken { Name = "access_token", Value = tokenResult.AccessToken },
            new AuthenticationToken { Name = "refresh_token", Value = newRefreshToken },
            new AuthenticationToken { Name = "expires_at", Value = expiresAt },
        ]);

        await HttpContext.SignInAsync("PrismMemberCookie", principal, authProps);

        return Ok();
    }

    /// <summary>
    /// Revokes biometric credentials for the authenticated user on the current tenant.
    /// If a deviceId query parameter is provided, only that device's credential is revoked;
    /// otherwise all active credentials for this user on the tenant are revoked (e.g. on logout).
    /// Soft-deletes by setting RevokedAt; idempotent — returns 204 even if no active record exists.
    /// </summary>
    [HttpDelete("revoke")]
    public IActionResult Revoke([FromQuery] string? deviceId = null)
    {
        // 1. Verify tenant context
        var tenant = prismContext.CurrentTenant;
        if (tenant == null)
        {
            logger.LogWarning("Biometric revoke: no tenant context resolved");
            return BadRequest(new { error = "No tenant context available." });
        }

        // 2. Extract user OID from cookie claims
        var userOid = User.FindFirst("oid")?.Value
            ?? User.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;

        if (string.IsNullOrWhiteSpace(userOid))
        {
            logger.LogWarning("Biometric revoke: user OID claim not found in principal");
            return Unauthorized(new { error = "User identity could not be determined." });
        }

        var tenantId = tenant.Id.ToString(CultureInfo.InvariantCulture);
        using var db = databaseFactory.CreateDatabase();

        List<PrismDeviceCredentialSchema> credentials;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            // Revoke a specific device credential (user must own it — scoped by TenantId + UserId)
            var credential = db.FirstOrDefault<PrismDeviceCredentialSchema>(
                "WHERE TenantId = @0 AND UserId = @1 AND DeviceId = @2 AND RevokedAt IS NULL",
                tenantId, userOid, deviceId);
            credentials = credential != null ? [credential] : [];
        }
        else
        {
            // Revoke all active credentials for this user on this tenant (logout path)
            credentials = db.Fetch<PrismDeviceCredentialSchema>(
                "WHERE TenantId = @0 AND UserId = @1 AND RevokedAt IS NULL", tenantId, userOid);
        }

        var now = DateTime.UtcNow;
        foreach (var credential in credentials)
        {
            credential.RevokedAt = now;
            db.Update(credential);
        }

        if (credentials.Count > 0)
        {
            logger.LogInformation(
                "Biometric revoke: revoked {Count} credential(s) for user {UserOid} tenant {TenantId}",
                credentials.Count, userOid, tenantId);
        }
        else
        {
            logger.LogInformation(
                "Biometric revoke: no active credentials found for user {UserOid} tenant {TenantId} (idempotent)",
                userOid, tenantId);
        }

        return NoContent();
    }

    /// <summary>
    /// Removes the authenticated user's biometric credential for a specific device on the current tenant.
    /// Soft-deletes by setting RevokedAt; idempotent (returns 204 even if no active record exists).
    /// </summary>
    [HttpDelete("unenrol/{deviceId}")]
    public IActionResult Unenrol(string deviceId)
    {
        // 1. Verify tenant context
        var tenant = prismContext.CurrentTenant;
        if (tenant == null)
        {
            logger.LogWarning("Biometric unenrol: no tenant context resolved");
            return BadRequest(new { error = "No tenant context available." });
        }

        // 2. Extract user OID from cookie claims
        var userOid = User.FindFirst("oid")?.Value
            ?? User.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;

        if (string.IsNullOrWhiteSpace(userOid))
        {
            logger.LogWarning("Biometric unenrol: user OID claim not found in principal");
            return Unauthorized(new { error = "User identity could not be determined." });
        }

        // 3. Look up and soft-delete the credential (scoped by TenantId + UserId + DeviceId)
        var tenantId = tenant.Id.ToString(CultureInfo.InvariantCulture);
        using var db = databaseFactory.CreateDatabase();

        var credential = db.FirstOrDefault<PrismDeviceCredentialSchema>(
            "WHERE TenantId = @0 AND UserId = @1 AND DeviceId = @2 AND RevokedAt IS NULL", tenantId, userOid, deviceId);

        if (credential != null)
        {
            credential.RevokedAt = DateTime.UtcNow;
            db.Update(credential);

            logger.LogInformation(
                "Biometric unenrol: revoked credential for user {UserOid} device {DeviceId} tenant {TenantId}",
                userOid, LogScrub.Line(deviceId), tenantId);
        }
        else
        {
            logger.LogInformation(
                "Biometric unenrol: no active credential found for user {UserOid} device {DeviceId} tenant {TenantId} (idempotent)",
                userOid, LogScrub.Line(deviceId), tenantId);
        }

        return NoContent();
    }

    /// <summary>
    /// Emits a structured audit log entry for every biometric exchange attempt.
    /// </summary>
    private void LogExchangeAudit(string outcome, string? failureReason, int? tokenId, string? tenantId)
    {
        var clientIp = GetClientIp();
        var timestamp = DateTime.UtcNow;

        if (outcome == "Success")
        {
            logger.LogInformation(
                "{EventType}: {Outcome} TokenId={TokenId} TenantId={TenantId} ClientIp={ClientIp} Timestamp={Timestamp}",
                "BiometricExchangeAttempt", outcome, tokenId, tenantId, clientIp, timestamp);
        }
        else
        {
            logger.LogWarning(
                "{EventType}: {Outcome} FailureReason={FailureReason} TokenId={TokenId} TenantId={TenantId} ClientIp={ClientIp} Timestamp={Timestamp}",
                "BiometricExchangeAttempt", outcome, failureReason, tokenId, tenantId, clientIp, timestamp);
        }
    }

    /// <summary>
    /// Handles CORS preflight requests from the Capacitor app shell.
    /// </summary>
    [AllowAnonymous]
    [HttpOptions("exchange")]
    public IActionResult ExchangePreflight()
    {
        var requestOrigin = Request.Headers.Origin.ToString();
        if (IsCapacitorOrigin(requestOrigin))
        {
            Response.Headers.Append("Access-Control-Allow-Origin", requestOrigin);
            Response.Headers.Append("Access-Control-Allow-Credentials", "true");
            Response.Headers.Append("Access-Control-Allow-Methods", "POST, OPTIONS");
            Response.Headers.Append("Access-Control-Allow-Headers", "Content-Type");
            Response.Headers.Append("Access-Control-Max-Age", "3600");
        }

        return NoContent();
    }

    // A full interactive Entra sign-in gets name/preferred_username/email on its
    // ClaimsPrincipal for free — the OIDC middleware maps the whole ID token's claims onto it
    // automatically. Biometric exchange never went through that middleware at all (it mints the
    // cookie principal directly, see step 12 above), so those display claims were always
    // silently missing from a biometric-only session — found live: the dashboard's own "Welcome
    // back, Member"/"NAME: Member" fallbacks firing even for a real signed-in user, every single
    // time they re-entered via Face ID rather than a fresh interactive login.
    //
    // Not validated (signature/issuer/audience) the way the OIDC middleware validates an
    // interactive sign-in's id_token — deliberately: this token is Entra's own direct HTTPS
    // response to our own authenticated refresh_token request moments earlier, exactly the same
    // trust boundary tokenResult.AccessToken/RefreshToken already carry with no separate
    // validation step either. Reading, not trusting-as-an-independent-credential.
    private static void AddDisplayClaimsFromIdToken(ClaimsIdentity identity, string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            return;
        }

        JwtSecurityToken parsed;
        try
        {
            parsed = new JwtSecurityTokenHandler().ReadJwtToken(idToken);
        }
        catch (ArgumentException)
        {
            // Malformed token — shouldn't happen from a trusted source, but this is purely a
            // display-name nicety, never worth failing the whole sign-in over.
            return;
        }

        foreach (var claimType in new[] { "name", "preferred_username", "email" })
        {
            var value = parsed.Claims.FirstOrDefault(c => c.Type == claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                identity.AddClaim(new Claim(claimType, value));
            }
        }
    }

    // Use RemoteIpAddress as the partition key. The host's forwarded-headers configuration
    // (the reference site's ForwardedHeadersRegistration, for example) rewrites
    // RemoteIpAddress from the X-Forwarded-For header before this controller is reached, so
    // this is already proxy-aware.
    // PRODUCTION: configure ForwardedHeadersOptions.KnownProxies / KnownNetworks to limit
    // which upstream proxies are trusted (prevents IP spoofing by end clients).
    private string GetClientIp() =>
        HttpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";

    // SEC-PT2-010: http://localhost is an Android emulator origin only valid in development.
    // capacitor://localhost (iOS) is always permitted. Restricting http://localhost to
    // Development prevents a same-LAN attacker from abusing the emulator origin in production.
    private bool IsCapacitorOrigin(string origin) =>
        origin is "capacitor://localhost" ||
        (origin is "http://localhost" && environment.IsDevelopment());
}
