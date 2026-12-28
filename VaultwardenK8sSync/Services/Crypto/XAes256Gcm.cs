using System.Security.Cryptography;

namespace VaultwardenK8sSync.Services.Crypto;

/// <summary>
/// XAES-256-GCM (https://c2sp.org/XAES-256-GCM): a 192-bit nonce AEAD built from a single-block
/// CMAC-AES256 KDF and AES-256-GCM. Bitwarden V2 user keys are XAES-256-GCM keys.
/// </summary>
internal static class XAes256Gcm
{
    public const int KeySize = 32;
    public const int NonceSize = 24;
    private const int TagSize = 16;

    public static byte[] Decrypt(byte[] key, byte[] nonce, byte[] associatedData, byte[] ciphertext)
    {
        if (key.Length != KeySize)
            throw new CryptographicException("XAES-256-GCM requires a 32-byte key");
        if (nonce.Length != NonceSize)
            throw new CryptographicException("XAES-256-GCM requires a 24-byte nonce");
        if (ciphertext.Length < TagSize)
            throw new CryptographicException("XAES-256-GCM ciphertext is shorter than the tag");

        var derivedKey = DeriveSubkey(key, nonce);
        var plaintext = new byte[ciphertext.Length - TagSize];
        using var aesGcm = new AesGcm(derivedKey, TagSize);
        aesGcm.Decrypt(nonce.AsSpan(12, 12), ciphertext.AsSpan(0, ciphertext.Length - TagSize),
            ciphertext.AsSpan(ciphertext.Length - TagSize), plaintext, associatedData);
        return plaintext;
    }

    private static byte[] DeriveSubkey(byte[] key, byte[] nonce)
    {
        using var aes = Aes.Create();
        aes.Key = key;

        // L = AES-256_k(0^128); K1 = dbl(L) (CMAC subkey)
        var l = aes.EncryptEcb(new byte[16], PaddingMode.None);
        var k1 = new byte[16];
        var carry = 0;
        for (var i = 15; i >= 0; i--)
        {
            var value = (l[i] << 1) | carry;
            carry = (l[i] & 0x80) != 0 ? 1 : 0;
            k1[i] = (byte)value;
        }
        if ((l[0] & 0x80) != 0)
            k1[15] ^= 0x87;

        var counter1 = new byte[16];
        counter1[1] = 1;
        counter1[2] = 0x58; // "X"
        nonce.AsSpan(0, 12).CopyTo(counter1.AsSpan(4));

        var counter2 = new byte[16];
        counter2[1] = 2;
        counter2[2] = 0x58;
        nonce.AsSpan(0, 12).CopyTo(counter2.AsSpan(4));

        var derived = new byte[32];
        aes.EncryptEcb(Xor(counter1, k1), derived.AsSpan(0, 16), PaddingMode.None);
        aes.EncryptEcb(Xor(counter2, k1), derived.AsSpan(16, 16), PaddingMode.None);
        return derived;
    }

    private static byte[] Xor(byte[] left, byte[] right)
    {
        var result = new byte[left.Length];
        for (var i = 0; i < left.Length; i++)
            result[i] = (byte)(left[i] ^ right[i]);
        return result;
    }
}
