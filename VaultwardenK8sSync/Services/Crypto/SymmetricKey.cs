using System.Security.Cryptography;
using System.Text;

namespace VaultwardenK8sSync.Services.Crypto;

internal enum SymmetricKeyAlgorithm
{
    /// <summary>V1 user/org key: 64 bytes, AES-256-CBC enc key followed by HMAC-SHA256 key.</summary>
    AesCbc256Hmac,
    /// <summary>Unwrap-only 32-byte AES-256-CBC key with no MAC key.</summary>
    AesCbc256,
    /// <summary>V2 user key: 32 bytes, XAES-256-GCM, with a 16-byte key id.</summary>
    XAes256Gcm,
    /// <summary>Blob content-encryption key: 32 bytes, AES-256-GCM, with a 16-byte key id.</summary>
    Aes256Gcm
}

/// <summary>
/// A symmetric key in either the V1 byte format (32/64 raw bytes) or the V2 COSE_Key format.
/// </summary>
internal sealed class SymmetricKey
{
    private SymmetricKey(SymmetricKeyAlgorithm algorithm, byte[] key, byte[]? keyId)
    {
        Algorithm = algorithm;
        Key = key;
        KeyId = keyId;
    }

    public SymmetricKeyAlgorithm Algorithm { get; }
    public byte[] Key { get; }
    public byte[]? KeyId { get; }

    public byte[] EncKey => Key[..32];
    public byte[] MacKey => Key[32..64];

    public static SymmetricKey FromLegacyKey(byte[] key) => key.Length switch
    {
        64 => new SymmetricKey(SymmetricKeyAlgorithm.AesCbc256Hmac, key, null),
        32 => new SymmetricKey(SymmetricKeyAlgorithm.AesCbc256, key, null),
        _ => throw new CryptographicException($"Unsupported raw symmetric key length {key.Length}")
    };

    /// <summary>
    /// Parses a key serialized the way Bitwarden stores wrapped keys: 32/64 raw bytes, a COSE_Key,
    /// or a COSE_Key padded above 64 bytes (so it cannot be mistaken for a raw AES-CBC-HMAC key).
    /// </summary>
    public static SymmetricKey? TryParseKeyBytes(byte[] bytes)
    {
        if (bytes.Length is 32 or 64)
            return FromLegacyKey(bytes);

        if (TryParseCoseKey(bytes, out var key))
            return key;

        if (bytes.Length > 64)
        {
            var padLength = bytes[^1];
            if (padLength >= 1 && padLength <= bytes.Length &&
                TryParseCoseKey(bytes[..^padLength], out key))
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>Parses a COSE_Key with kty=Symmetric (4) and a supported content-encryption alg.</summary>
    public static bool TryParseCoseKey(byte[] bytes, out SymmetricKey? key)
    {
        key = null;
        try
        {
            if (Cbor.Decode(bytes) is not Dictionary<object, object?> map)
                return false;
            if (!Cbor.TryGetInt(map, 1, out var keyType) || keyType != 4)
                return false;
            if (!Cbor.TryGetInt(map, 3, out var algorithm))
                return false;
            if (!Cbor.TryGetBytes(map, -1, out var keyBytes) || keyBytes.Length != 32)
                return false;

            Cbor.TryGetBytes(map, 2, out var keyId);
            switch (algorithm)
            {
                case 3:
                    key = new SymmetricKey(SymmetricKeyAlgorithm.Aes256Gcm, keyBytes, keyId);
                    return true;
                case -70010:
                    key = new SymmetricKey(SymmetricKeyAlgorithm.XAes256Gcm, keyBytes, keyId);
                    return true;
                default:
                    return false;
            }
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Removes the PKCS7-like length padding Bitwarden applies to text and key blobs.</summary>
    public static byte[] Unpad(byte[] data)
    {
        if (data.Length == 0)
            throw new CryptographicException("Cannot unpad empty data");
        var padLength = data[^1];
        if (padLength < 1 || padLength > data.Length)
            throw new CryptographicException($"Invalid padding length {padLength}");
        return data[..^padLength];
    }
}
