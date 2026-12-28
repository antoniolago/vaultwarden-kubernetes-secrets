using System.Security.Cryptography;
using System.Text;

namespace VaultwardenK8sSync.Services.Crypto;

/// <summary>
/// Decrypts Bitwarden EncStrings: type 2 (AES-256-CBC + HMAC-SHA256) and type 7
/// (COSE_Encrypt0, V2 accounts and per-item keys).
/// </summary>
internal static class EncString
{
    private const string PaddedUtf8ContentType = "application/x.bitwarden.utf8-padded";

    public static byte[] Decrypt(string encrypted, SymmetricKey key)
    {
        if (encrypted.StartsWith("2.", StringComparison.Ordinal))
            return DecryptAesCbc(encrypted, key);

        if (encrypted.StartsWith("7.", StringComparison.Ordinal))
        {
            var coseBytes = Convert.FromBase64String(encrypted[2..]);
            var result = CoseEncrypt0.Decrypt(key, coseBytes);
            if (result.ContentType is string contentType && contentType == PaddedUtf8ContentType)
                return SymmetricKey.Unpad(result.Plaintext);
            return result.Plaintext;
        }

        throw new CryptographicException($"Unsupported EncString type '{encrypted[..2]}'");
    }

    public static string DecryptString(string encrypted, SymmetricKey key) =>
        Encoding.UTF8.GetString(Decrypt(encrypted, key));

    private static byte[] DecryptAesCbc(string encrypted, SymmetricKey key)
    {
        var parts = encrypted[2..].Split('|');
        if (parts.Length < 2)
            throw new CryptographicException("Malformed AES-CBC EncString");

        var iv = Convert.FromBase64String(parts[0]);
        var data = Convert.FromBase64String(parts[1]);

        if (key.Algorithm == SymmetricKeyAlgorithm.AesCbc256Hmac)
        {
            if (parts.Length > 2 && !string.IsNullOrEmpty(parts[2]))
            {
                var mac = Convert.FromBase64String(parts[2]);
                using var hmac = new HMACSHA256(key.MacKey);
                var macData = new byte[iv.Length + data.Length];
                iv.CopyTo(macData, 0);
                data.CopyTo(macData, iv.Length);
                if (!hmac.ComputeHash(macData).AsSpan().SequenceEqual(mac))
                    throw new CryptographicException("EncString MAC verification failed");
            }
        }
        else if (key.Algorithm != SymmetricKeyAlgorithm.AesCbc256)
        {
            throw new CryptographicException($"EncString type 2 cannot be decrypted with {key.Algorithm}");
        }

        using var aes = Aes.Create();
        aes.Key = key.EncKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(data, 0, data.Length);
    }
}
