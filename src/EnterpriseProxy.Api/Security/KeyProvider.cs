using System.Text.RegularExpressions;

namespace EnterpriseProxy.Api.Security;

/// <summary>
/// Local key source: base64 keys under Encryption:Keys:&lt;reference&gt; in environment variables
/// (Encryption__Keys__name) or user secrets. Never appsettings files in the repository.
/// A production deployment swaps this for a secret-manager implementation of IKeyProvider.
/// </summary>
public sealed partial class ConfigurationKeyProvider(IConfiguration configuration) : IKeyProvider
{
    public const int KeySize = 32;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex ValidReference();

    public byte[] GetKey(string keyReference)
    {
        if (!ValidReference().IsMatch(keyReference))
        {
            throw new KeyUnavailableException();
        }

        var encoded = configuration[$"Encryption:Keys:{keyReference}"];
        if (string.IsNullOrEmpty(encoded))
        {
            throw new KeyUnavailableException();
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            throw new KeyUnavailableException();
        }

        if (key.Length != KeySize)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            throw new KeyUnavailableException();
        }
        return key;
    }
}

public sealed class KeyUnavailableException() : Exception("The encryption key is unavailable.");

/// <summary>
/// Resolves a key reference (stored in an encryption profile) to key bytes at call time.
/// Implementations may read a secret manager. The caller owns the returned array and clears it.
/// </summary>
public interface IKeyProvider
{
    /// <exception cref="KeyUnavailableException">Unknown reference, or a key that is not 32 bytes.</exception>
    byte[] GetKey(string keyReference);
}
