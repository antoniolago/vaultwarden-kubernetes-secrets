using System.Security.Cryptography;

namespace VaultwardenK8sSync.Services.Crypto;

/// <summary>
/// COSE_Encrypt0 (single recipient) decryption for the algorithms Bitwarden V2 uses with
/// symmetric keys: AES-256-GCM (3) and XAES-256-GCM (-70010).
/// </summary>
internal static class CoseEncrypt0
{
    private const long AlgAes256Gcm = 3;
    private const long AlgXAes256Gcm = -70010;

    public sealed record Result(byte[] Plaintext, long Algorithm, object? ContentType);

    public static Result Decrypt(SymmetricKey key, byte[] message)
    {
        var decoded = Cbor.Decode(message);
        if (decoded is Cbor.Tagged { Tag: 16 } tagged)
            decoded = tagged.Value;
        if (Cbor.AsList(decoded) is not { Count: 3 or 4 } items)
            throw new CryptographicException("COSE_Encrypt0 must be a 3-element array");

        var protectedBytes = items[0] as byte[] ?? throw new CryptographicException("Missing COSE protected header");
        var unprotected = Cbor.AsMap(items[1]) ?? throw new CryptographicException("Missing COSE unprotected header");
        var ciphertext = items[2] as byte[] ?? throw new CryptographicException("Missing COSE ciphertext");

        var protectedHeader = Cbor.AsMap(Cbor.Decode(protectedBytes))
            ?? throw new CryptographicException("Malformed COSE protected header");
        if (!Cbor.TryGetInt(protectedHeader, 1, out var algorithm))
            throw new CryptographicException("COSE protected header has no algorithm");

        if (Cbor.TryGetBytes(protectedHeader, 4, out var kid) &&
            key.KeyId != null && !kid.AsSpan().SequenceEqual(key.KeyId))
        {
            throw new CryptographicException("COSE key id does not match");
        }

        if (!Cbor.TryGetBytes(unprotected, 5, out var nonce))
            throw new CryptographicException("COSE message has no iv header");

        var associatedData = Cbor.EncodeEncrypt0Aad(protectedBytes);
        object? contentType = protectedHeader.TryGetValue(3L, out var ct) ? ct : null;

        var plaintext = algorithm switch
        {
            AlgXAes256Gcm when key.Algorithm == SymmetricKeyAlgorithm.XAes256Gcm =>
                XAes256Gcm.Decrypt(key.Key, nonce, associatedData, ciphertext),
            AlgAes256Gcm when key.Algorithm == SymmetricKeyAlgorithm.Aes256Gcm =>
                DecryptAesGcm(key.Key, nonce, associatedData, ciphertext),
            _ => throw new CryptographicException(
                $"COSE algorithm {algorithm} is not supported by key type {key.Algorithm}")
        };

        return new Result(plaintext, algorithm, contentType);
    }

    private static byte[] DecryptAesGcm(byte[] key, byte[] nonce, byte[] associatedData, byte[] ciphertext)
    {
        if (nonce.Length != 12)
            throw new CryptographicException("AES-256-GCM requires a 12-byte nonce");
        if (ciphertext.Length < 16)
            throw new CryptographicException("AES-256-GCM ciphertext is shorter than the tag");

        var plaintext = new byte[ciphertext.Length - 16];
        using var aesGcm = new AesGcm(key, 16);
        aesGcm.Decrypt(nonce, ciphertext.AsSpan(0, ciphertext.Length - 16),
            ciphertext.AsSpan(ciphertext.Length - 16), plaintext, associatedData);
        return plaintext;
    }
}
