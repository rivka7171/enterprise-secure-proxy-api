using System.Security.Cryptography;
using System.Text;
using EnterpriseProxy.Api.Data;
using EnterpriseProxy.Api.Errors;

namespace EnterpriseProxy.Api.Security;

/// <summary>
/// AES-256-GCM. Payload = base64(nonce[12] || ciphertext || tag[16]); the operation key is the
/// associated data, so a payload made for one operation is rejected by another.
/// Every payload failure produces the same public error; the audit reason may differ.
/// </summary>
public sealed class AesGcmPayloadDecryptor(IKeyProvider keys)
{
    public const int NonceSize = 12;
    public const int TagSize = 16;

    public byte[] Decrypt(EncryptionProfileConfig profile, string clientId, string base64Payload)
    {
        byte[] key;
        try
        {
            key = keys.GetKey(profile.KeyReference);
        }
        catch (KeyUnavailableException)
        {
            // A server-side configuration problem, independent of the caller's input.
            throw new ProxyException(ProxyError.InvalidConfiguration, "key_unavailable");
        }

        try
        {
            byte[] data;
            try
            {
                data = Convert.FromBase64String(base64Payload);
            }
            catch (FormatException)
            {
                throw new ProxyException(ProxyError.InvalidEncryptedPayload, "bad_base64");
            }

            if (data.Length < NonceSize + TagSize + 2)
            {
                throw new ProxyException(ProxyError.InvalidEncryptedPayload, "too_short");
            }

            var nonce = data.AsSpan(0, NonceSize);
            var ciphertext = data.AsSpan(NonceSize, data.Length - NonceSize - TagSize);
            var tag = data.AsSpan(data.Length - TagSize);
            var plaintext = new byte[ciphertext.Length];

            try
            {
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(clientId));
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                throw new ProxyException(ProxyError.InvalidEncryptedPayload, "authentication_failed");
            }

            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
