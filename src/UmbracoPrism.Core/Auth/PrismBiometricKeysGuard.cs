using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UmbracoPrism.Core.Configuration;
using UmbracoPrism.Core.Services;

namespace UmbracoPrism.Core.Auth;

/// <summary>
/// A host with a Key Vault reads its biometric keys from there and nowhere else outside Development.
/// This reads them at startup and refuses to start when they are missing, unusable or not readable by
/// the host's identity, so a deployment fails instead of the first member who enables Face ID. Set
/// <c>Prism:Biometric:RequireConfiguredKeys</c> to <c>false</c> to log a warning and start anyway, for a
/// host that uses a vault but not biometric sign-in. A vault that cannot be reached is logged and does
/// not stop the host: the keys are read again when they are first needed.
/// </summary>
internal sealed partial class PrismBiometricKeysGuard(
    IServiceProvider services,
    IHostEnvironment environment,
    IConfiguration configuration,
    ILogger<PrismBiometricKeysGuard> logger) : IHostedService
{
    internal const string RequireConfigurationKey = "Prism:Biometric:RequireConfiguredKeys";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment.IsDevelopment() || string.IsNullOrWhiteSpace(configuration["Prism:VaultUri"]))
        {
            return Task.CompletedTask;
        }

        try
        {
            // Both read and check their key when they are constructed.
            services.GetRequiredService<IBiometricTokenService>();
            services.GetRequiredService<IRefreshTokenEncryptionService>();
        }
        catch (PrismKeyVaultUnavailableException ex)
        {
            LogVaultUnavailable(logger, ex);
        }
        catch (InvalidOperationException ex)
        {
            if (configuration.GetValue(RequireConfigurationKey, true))
            {
                throw new InvalidOperationException(
                    $"{ex.Message} If this site does not use biometric sign-in, set '{RequireConfigurationKey}' to false.", ex);
            }

            LogKeysUnusable(logger, ex);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Error, Message = "Prism: the biometric keys could not be checked because the Key Vault is unavailable. Biometric sign-in fails until it can be reached.")]
    private static partial void LogVaultUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prism: the biometric keys are not usable. Biometric sign-in will fail.")]
    private static partial void LogKeysUnusable(ILogger logger, Exception exception);
}
