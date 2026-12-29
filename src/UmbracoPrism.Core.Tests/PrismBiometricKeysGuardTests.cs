using System.Security.Cryptography;
using Azure;
using Azure.Security.KeyVault.Secrets;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using UmbracoPrism.Core.Auth;
using UmbracoPrism.Core.Configuration;
using UmbracoPrism.Core.Services;

namespace UmbracoPrism.Core.Tests;

public class PrismBiometricKeysGuardTests
{
    private const string SigningKeyName = "Prism--Biometric--SigningKey";
    private const string EncryptionKeyName = "Prism--Biometric--EncryptionKey";

    private static readonly string SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(40));
    private static readonly string EncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task KeysInTheVault_StartupContinues_AndTheyAreTheOnesUsed()
    {
        var vaultSigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(40));
        using var services = Services(Vault(vaultSigningKey, EncryptionKey), "Production", "https://vault.example/", null);

        await Guard(services).StartAsync(CancellationToken.None);

        services.GetRequiredService<IOptions<PrismBiometricOptions>>().Value.SigningKey.Should().Be(vaultSigningKey);
    }

    [Fact]
    public async Task KeysMissingFromTheVault_StartupFails_EvenWhenConfigurationHasThem()
    {
        var act = () => Start(FailingVault(404));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*not found in the Key Vault*{PrismBiometricKeysGuard.RequireConfigurationKey}*");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task VaultRefusesAccess_StartupFails(int status)
    {
        var act = () => Start(FailingVault(status));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task UnusableEncryptionKey_StartupFails()
    {
        var act = () => Start(Vault(SigningKey, "not-a-key"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*encryption key*");
    }

    [Fact]
    public async Task KeysMissing_WithRequireTurnedOff_StartupContinues()
    {
        var vault = FailingVault(404);

        await Start(vault, requireConfigured: false);

        vault.Invocations.Should().NotBeEmpty();
    }

    [Fact]
    public async Task VaultUnavailable_StartupContinues_AndKeysAreReadOnceItRecovers()
    {
        var vault = FailingVault(503);
        using var services = Services(vault, "Production", "https://vault.example/", null);

        await Guard(services).StartAsync(CancellationToken.None);

        Answer(vault, SigningKeyName, SigningKey);
        Answer(vault, EncryptionKeyName, EncryptionKey);
        services.GetRequiredService<IBiometricTokenService>().Should().NotBeNull();
        services.GetRequiredService<IRefreshTokenEncryptionService>().Should().NotBeNull();
    }

    [Theory]
    [InlineData("Development", "https://vault.example/")]
    [InlineData("Production", null)]
    public async Task InDevelopmentOrWithoutAVault_NothingIsChecked(string environmentName, string? vaultUri)
    {
        var vault = FailingVault(404);

        await Start(vault, environmentName: environmentName, vaultUri: vaultUri);

        vault.Invocations.Should().BeEmpty();
    }

    private static async Task Start(
        Mock<SecretClient> vault, bool? requireConfigured = null, string environmentName = "Production", string? vaultUri = "https://vault.example/")
    {
        using var services = Services(vault, environmentName, vaultUri, requireConfigured);
        await Guard(services).StartAsync(CancellationToken.None);
    }

    private static PrismBiometricKeysGuard Guard(IServiceProvider services) => services.GetRequiredService<PrismBiometricKeysGuard>();

    private static ServiceProvider Services(Mock<SecretClient> vault, string environmentName, string? vaultUri, bool? requireConfigured)
    {
        // Usable keys are always in configuration, as they were on hosts that relied on the old fallback.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Prism:VaultUri"] = vaultUri,
                ["Prism:Biometric:SigningKey"] = SigningKey,
                ["Prism:Biometric:EncryptionKey"] = EncryptionKey,
                [PrismBiometricKeysGuard.RequireConfigurationKey] = requireConfigured?.ToString()
            })
            .Build();
        var environment = Mock.Of<IHostEnvironment>(x => x.EnvironmentName == environmentName);

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(environment)
            .Configure<PrismBiometricOptions>(configuration.GetSection(PrismBiometricOptions.SectionName))
            .AddSingleton<IConfigureOptions<PrismBiometricOptions>>(new VaultOptions(configuration, environment, vault.Object))
            .AddSingleton<IBiometricTokenService, BiometricTokenService>()
            .AddSingleton<IRefreshTokenEncryptionService, RefreshTokenEncryptionService>()
            .AddSingleton<PrismBiometricKeysGuard>()
            .BuildServiceProvider();
    }

    private static Mock<SecretClient> Vault(string signingKey, string encryptionKey)
    {
        var vault = new Mock<SecretClient>();
        Answer(vault, SigningKeyName, signingKey);
        Answer(vault, EncryptionKeyName, encryptionKey);
        return vault;
    }

    private static Mock<SecretClient> FailingVault(int status)
    {
        var vault = new Mock<SecretClient>();
        vault.Setup(x => x.GetSecret(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SecretContentType?>(), It.IsAny<CancellationToken>()))
            .Throws(new RequestFailedException(status, "vault error"));
        return vault;
    }

    private static void Answer(Mock<SecretClient> vault, string name, string value) =>
        vault.Setup(x => x.GetSecret(name, It.IsAny<string>(), It.IsAny<SecretContentType?>(), It.IsAny<CancellationToken>()))
            .Returns(Response.FromValue(new KeyVaultSecret(name, value), Mock.Of<Response>()));

    private sealed class VaultOptions(IConfiguration configuration, IHostEnvironment environment, SecretClient client)
        : PrismKeyVaultConfigureOptions(configuration, environment, NullLogger<PrismKeyVaultConfigureOptions>.Instance)
    {
        internal override SecretClient CreateClient(Uri vaultUri, SecretClientOptions clientOptions) => client;
    }
}
