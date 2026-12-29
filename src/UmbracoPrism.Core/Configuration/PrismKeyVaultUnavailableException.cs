namespace UmbracoPrism.Core.Configuration;

/// <summary>The Key Vault could not be reached, which may pass, as opposed to it answering that something is wrong.</summary>
internal sealed class PrismKeyVaultUnavailableException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);
