# Biometric Authentication Security Key Setup

This guide walks you through configuring the security keys required for biometric authentication in Umbraco Prism. Two keys work together: a signing key (for JWT validation) and an encryption key (for protecting stored refresh tokens).

## Overview

Biometric authentication in Umbraco Prism allows users to bypass OIDC authentication on subsequent app launches. After their first login, users can enroll a biometric credential (fingerprint, face ID) on their mobile device.

The system uses two cryptographic keys configured under `Prism:Biometric`:

- **SigningKey**: HMAC-SHA256 key that signs biometric tokens (JWTs). Used to verify token integrity and prevent tampering.
- **EncryptionKey**: AES-256 key that encrypts Entra refresh tokens at rest on the device. Refresh tokens are only encrypted, never signed locally.

Both keys are required. Without them, the app throws `InvalidOperationException` at startup.

## Prerequisites

Before configuring biometric keys:

- Your Umbraco Prism site is running (see `/docs/umbraco-setup.md`).
- Biometric auth is enabled in your tenant settings (Backoffice → Settings → Advanced → Tenants → your tenant → "Allow Biometric Login", on by default).
- For local development: You have access to .NET User Secrets setup.
- For production: You have access to your Azure Key Vault and the necessary permissions to add/update secrets.

## Local Development Setup

### Step 1: Generate a Signing Key

The signing key must be at least 32 characters. You can generate one using any of these methods.

**Using OpenSSL (macOS/Linux):**

```bash
openssl rand -base64 32
```

Copy the output. You now have a valid signing key.

**Using PowerShell (Windows):**

```powershell
[Convert]::ToBase64String((New-Object 'System.Security.Cryptography.RNGCryptoServiceProvider').GetBytes(32))
```

Copy the output.

**Using a password manager:**

Generate a random 32+ character string and use it directly.

### Step 2: Generate an Encryption Key

The encryption key must be a Base64-encoded 32-byte value.

**Using PowerShell (Windows):**

```powershell
Add-Type -AssemblyName System.Security
$bytes = New-Object byte[] 32
(New-Object System.Security.Cryptography.RNGCryptoServiceProvider).GetBytes($bytes)
[Convert]::ToBase64String($bytes)
```

Copy the entire Base64 output.

**Using bash/dotnet (macOS/Linux):**

```bash
dotnet -h > /dev/null && \
  dotnet new console -o /tmp/keygen -f net9.0 -q && \
  cd /tmp/keygen && \
  dotnet add package System.Security.Cryptography && \
  cat > Program.cs << 'EOF'
using System.Security.Cryptography;
var key = RandomNumberGenerator.GetBytes(32);
Console.WriteLine(Convert.ToBase64String(key));
EOF
dotnet run && cd - && rm -rf /tmp/keygen
```

Or, if you have C# interactive installed:

```bash
csi -c 'using System.Security.Cryptography; Console.WriteLine(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));'
```

Copy the entire Base64 string.

### Step 3: Store Keys Using .NET User Secrets

User Secrets are stored securely outside your source tree and are only used for local development.

Navigate to your Umbraco Prism site directory (typically `src/UmbracoPrism.TestSite` for the demo site):

```bash
cd src/UmbracoPrism.TestSite
```

Initialize User Secrets if you haven't already:

```bash
dotnet user-secrets init
```

Store the signing key:

```bash
dotnet user-secrets set "Prism:Biometric:SigningKey" "YOUR_SIGNING_KEY_HERE"
```

Store the encryption key:

```bash
dotnet user-secrets set "Prism:Biometric:EncryptionKey" "YOUR_ENCRYPTION_KEY_BASE64_HERE"
```

Replace `YOUR_SIGNING_KEY_HERE` and `YOUR_ENCRYPTION_KEY_BASE64_HERE` with the actual keys you generated in Steps 1 and 2.

### Step 4: Verify User Secrets Storage

**On macOS/Linux:**

User secrets are stored in:

```
~/.microsoft/usersecrets/<project-user-secrets-id>/secrets.json
```

To find your project's user-secrets ID, check the `.csproj` file:

```bash
grep -A 1 "UserSecretsId" src/UmbracoPrism.TestSite/UmbracoPrism.TestSite.csproj
```

Then view the secrets file:

```bash
cat ~/.microsoft/usersecrets/<YOUR_USER_SECRETS_ID>/secrets.json
```

**On Windows:**

User secrets are stored in:

```
%APPDATA%\Microsoft\UserSecrets\<project-user-secrets-id>\secrets.json
```

Open the file in your text editor to verify both keys are present.

### Step 5: Verify It Works

Start your Umbraco site:

```bash
dotnet run --project src/UmbracoPrism.TestSite
```

Prism reads the keys the first time biometric sign-in is used, so sign in from the mobile app and
enable biometric sign-in. If the keys are missing or invalid, that request fails with a 500 and the
site's log shows one of these errors:

- `Prism: BiometricToken signing key must be at least 32 characters.`
- `Prism: RefreshToken encryption key must be configured.`
- `Prism: RefreshToken encryption key must be exactly 32 bytes`

## Production Setup (Azure Key Vault)

### Step 1: Configure Key Vault URI in appsettings.json

Add the vault URI to your `appsettings.json` or `appsettings.Production.json`:

```json
{
  "Prism": {
    "VaultUri": "https://prismvault.vault.azure.net/"
  }
}
```

Replace `prismvault` with your actual vault name.

Prism loads the keys from the vault itself. No code changes are needed in `Program.cs`.

Outside Development, a site with `Prism:VaultUri` set uses the keys in the vault and nothing else.
Keys in environment variables or `appsettings` are ignored.

**Authentication note:** this "just works" via local dev's own Azure CLI/Visual Studio sign-in, or
an Azure-hosted app's Managed Identity — see [Umbraco Setup § Key Vault for
Production](umbraco-setup.md#optional-key-vault-for-production) if you're hosting anywhere else
(a plain VPS, on-prem, another cloud), which needs an explicit service-principal credential
instead.

### What Prism checks at startup

Outside Development, when `Prism:VaultUri` is set, Prism reads both keys as the site starts:

| Key Vault | What happens |
|---|---|
| Both keys present and valid | The site starts |
| A key is missing or invalid, or access is denied | The site refuses to start, and the error says why |
| The vault cannot be reached | The site starts and logs an error. Biometric sign-in fails until the vault answers |

If the site uses a vault but not biometric sign-in, set `Prism:Biometric:RequireConfiguredKeys` to
`false`. Prism then logs a warning and starts.

Without `Prism:VaultUri` nothing is checked at startup, and a missing key fails the first biometric
request.

`builder.AddPrismKeyVault()` is separate and optional. It adds the whole vault as a configuration
source, which also fails startup if the vault cannot be reached. It does not check for the biometric
keys.

### Step 2: Generate Production Keys

Use the same methods from the Local Development section to generate new signing and encryption keys. **Do not reuse local development keys in production.**

### Step 3: Add Keys to Azure Key Vault

Azure Key Vault uses `--` (double hyphen) as a hierarchy separator for configuration keys. Use the Azure Portal or Azure CLI.

**Using Azure CLI:**

```bash
az keyvault secret set --vault-name prismvault --name "Prism--Biometric--SigningKey" --value "YOUR_SIGNING_KEY"
az keyvault secret set --vault-name prismvault --name "Prism--Biometric--EncryptionKey" --value "YOUR_ENCRYPTION_KEY_BASE64"
```

**Using Azure Portal:**

1. Open your Key Vault in the Azure Portal.
2. Click **Secrets** in the left panel.
3. Click **Generate/Import**.
4. Create a new secret:
   - **Name:** `Prism--Biometric--SigningKey`
   - **Value:** Your signing key
5. Click **Create**.
6. Repeat for `Prism--Biometric--EncryptionKey`.

### Step 4: Confirm Managed Identity Access

Your Umbraco Prism app runs under a managed identity (in Azure App Service) or service principal. Verify it has `Get` and `List` permissions on your Key Vault secrets.

**In Azure Portal:**

1. Open your Key Vault.
2. Click **Access Control (IAM)**.
3. Ensure your App Service's managed identity has the **Key Vault Secrets User** role.

Alternatively, use **Access Policies**:

1. Click **Access Policies**.
2. Ensure your managed identity has **Get** and **List** permissions on Secrets.

### Step 5: Test Production Deployment

Start the site and confirm it comes up. Then sign in from the mobile app and enable biometric sign-in,
which exercises both keys.

If either fails, read the site's log. Outside Development, Umbraco writes it to
`umbraco/Logs/UmbracoTraceLog.*.json` unless your host configures Serilog differently, so a console or
system journal may not show the error.

#### Common Configuration Errors and Error Messages

Key Vault errors surface with actionable messages:

- **401 Unauthorized:** Your app's managed identity or service principal is not authenticated with Azure. Check that the identity can access Azure Key Vault.
- **403 Forbidden:** Your app's managed identity has access to the vault but lacks **Get** or **List** permissions on Secrets. Check Access Policies or IAM roles.
- **404 Not Found:** One of the expected secrets (`Prism--Biometric--SigningKey` or `Prism--Biometric--EncryptionKey`) is missing from the vault. Outside Development the app refuses to start rather than fall back to keys from configuration (see [What Prism checks at startup](#what-prism-checks-at-startup)). In Development it logs a warning and uses the configuration values.
- **Transient errors (timeouts, connection drops):** Prism retries automatically. If errors persist, check network connectivity and vault availability.


## Revoking a device

A backoffice administrator can see and revoke the devices registered on a tenant. Open **Settings,
Advanced, Tenants**, edit the tenant and choose the **Devices** tab. It lists each device's name,
platform, member, and registration, last use and expiry dates. **Revoke**, then **Confirm revoke**,
marks the credential revoked. The device's next biometric sign-in is refused and the member signs in
again with their identity provider. A revoked row stays in the list so the record is kept.

Members who share a phone each have their own row for it. Revoking the device revokes all of them.
The app keeps one credential per tenant, so biometric sign-in on a shared phone signs in the member
who set it up last.

The same actions are available from the Management API, for tenant `{id}`:

- `GET /umbraco/management/api/v1/prism/tenants/{id}/devices`
- `DELETE /umbraco/management/api/v1/prism/tenants/{id}/devices/{deviceId}`

Both need a backoffice user in the `PrismAdmins` policy. A device that belongs to another tenant is
reported as not found. Members can also remove their own devices from the app.

## Security Notes

### Key Rotation

Signing and encryption keys should be rotated periodically (e.g., annually or when team membership changes).

- **Signing key rotation:** Changing `Prism:Biometric:SigningKey` makes every outstanding biometric token invalid. Members sign in again and re-enrol biometric sign-in. Rotate it together with a planned notice, or when the key may have been exposed.
- **Encryption key rotation:** Each stored refresh token names the key that encrypted it. To rotate, move the current `Prism:Biometric:EncryptionKey` into `Prism:Biometric:PreviousEncryptionKeys` (a list) and set a new `EncryptionKey`. Existing credentials keep working and are re-encrypted under the new key the next time they are used. Remove the old key from the list once no credential still uses it. A token whose key is no longer configured cannot be opened, and that member signs in again and re-enrols biometric.

### What is bound to what

A stored refresh token is encrypted with the tenant, user and device of its credential as
authenticated data. A ciphertext copied onto another credential row does not decrypt.

The configured keys are not used directly. Each credential's refresh token is encrypted under an AES
key derived from `EncryptionKey` with HKDF-SHA256, using that tenant, user and device as context, and
each tenant's biometric tokens are signed with a key derived from `SigningKey` and the tenant. A
token cannot be replayed on another tenant, and one credential's key does not open another's.

### Credential lifetime

A biometric credential lasts 14 days by default (`Prism:Biometric:TokenLifetimeDays`, applied to
credentials issued after it is set). A shorter life shortens how long a lost or stolen device is
useful and means members set up biometric sign-in again sooner.

### Never Commit Keys to Source Control

- User Secrets are excluded from `.gitignore` by default and are never committed.
- Never hardcode `SigningKey` or `EncryptionKey` in `appsettings.json` or `appsettings.Production.json`.
- Always use Azure Key Vault in production or environment variables in staging.

### Keep Keys Separate

The signing key and encryption key serve different purposes:

- **Signing key** proves the token came from your server (HMAC-SHA256).
- **Encryption key** protects refresh tokens stored on the device (AES-256-GCM).

Use different key values for each to minimize blast radius if one is compromised.

### Audit and Monitoring

In production:

- Enable Azure Key Vault logging to track secret access.
- Monitor `BiometricController` endpoints for rate-limit violations or unusual token exchange patterns.
- Review enrollment and revocation logs in your Umbraco audit trail.

## Troubleshooting

### "BiometricToken signing key must be at least 32 characters"

- **Cause:** `SigningKey` is missing, empty, or fewer than 32 characters.
- **Solution:** Verify you ran `dotnet user-secrets set` correctly. Check the value with `dotnet user-secrets list`. In production, verify the `Prism--Biometric--SigningKey` secret exists in Key Vault and is at least 32 characters.

### "RefreshToken encryption key must be configured"

- **Cause:** `EncryptionKey` is missing from configuration.
- **Solution:** Verify you ran `dotnet user-secrets set "Prism:Biometric:EncryptionKey" ...`. In production, verify `Prism--Biometric--EncryptionKey` exists in Key Vault.

### "RefreshToken encryption key must be exactly 32 bytes"

- **Cause:** The encryption key is not a valid Base64-encoded 32-byte value.
- **Solution:** Regenerate the encryption key using the PowerShell or bash method in this guide. Ensure you copy the **entire Base64 output** (typically ~44 characters). Re-run `dotnet user-secrets set` with the new value.

### "Key Vault access denied" (production)

- **Cause:** The App Service's managed identity does not have permission to read secrets from the vault.
- **Solution:** Verify the managed identity has the **Key Vault Secrets User** role in the vault's **Access Control (IAM)** section, or check **Access Policies** for **Get** and **List** permissions on Secrets.

### "Key Vault is unreachable" (production)

- **Cause:** Network connectivity issue or vault URI is incorrect.
- **Solution:** Verify `Prism:VaultUri` in `appsettings.json` is correct. Ensure your App Service can reach the vault (check firewall rules, service endpoints, or managed identity networking). Test connectivity with the Azure CLI: `az keyvault secret list --vault-name <your-vault>`.

## See Also

- [Building a mobile app](walkthroughs/building-a-mobile-app.md): enabling biometric sign-in in a generated app.
- [Umbraco Setup](./umbraco-setup.md), Installing and configuring Prism in Umbraco.
- [Azure Key Vault Documentation](https://learn.microsoft.com/en-us/azure/key-vault/), Vault management and best practices.
- [DefaultAzureCredential](https://learn.microsoft.com/en-us/python/api/azure-identity/azure.identity.defaultazurecredential), Managed identity authentication patterns.
