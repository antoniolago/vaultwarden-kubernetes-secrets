using System.Security.Cryptography;
using System.Text.Json;

namespace VaultwardenK8sSync.Services.Crypto;

internal sealed record CipherBlobField(string Name, string? Value, int Type);

internal sealed record CipherBlobLogin(
    string? Username, string? Password, string? Totp, List<string> Uris);

internal sealed record CipherBlobSshKey(
    string? PrivateKey, string? PublicKey, string? Fingerprint);

internal sealed class CipherBlobContent
{
    public string Name { get; init; } = string.Empty;
    public string? Notes { get; init; }
    public List<CipherBlobField> Fields { get; init; } = new();
    public CipherBlobLogin? Login { get; init; }
    public CipherBlobSshKey? SshKey { get; init; }
}

/// <summary>
/// V2 accounts seal every personal item into <c>cipher.data</c>: a JSON container with a wrapped
/// content-encryption key (wrapped_cek) and a COSE_Encrypt0 data envelope holding a CBOR-serialized
/// versioned blob. Organization ciphers remain field-encrypted.
/// </summary>
internal static class CipherBlob
{
    private const string PaddedCborContentType = "application/x.bitwarden.cbor-padded";

    public static CipherBlobContent Decrypt(string dataJson, SymmetricKey wrappingKey)
    {
        using var document = JsonDocument.Parse(dataJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("format_version", out var formatVersion) ||
            formatVersion.ValueKind != JsonValueKind.Number || formatVersion.GetInt32() != 1)
        {
            throw new CryptographicException("Unsupported cipher blob format");
        }

        var wrappedCek = root.GetProperty("wrapped_cek").GetString()
            ?? throw new CryptographicException("Cipher blob has no wrapped_cek");
        var envelope = Convert.FromBase64String(
            root.GetProperty("envelope").GetString()
            ?? throw new CryptographicException("Cipher blob has no envelope"));

        var cekBytes = EncString.Decrypt(wrappedCek, wrappingKey);
        var cek = SymmetricKey.TryParseKeyBytes(cekBytes)
            ?? throw new CryptographicException("Could not parse cipher blob content-encryption key");

        var result = CoseEncrypt0.Decrypt(cek, envelope);
        if (result.ContentType is not string contentType || contentType != PaddedCborContentType)
            throw new CryptographicException("Unexpected cipher blob content type");

        var cbor = Cbor.Decode(SymmetricKey.Unpad(result.Plaintext));
        var wrapper = Cbor.AsMap(cbor)
            ?? throw new CryptographicException("Cipher blob payload is not a map");
        if (!Cbor.TryGetString(wrapper, "version", out var version) || version != "1")
            throw new CryptographicException("Unsupported cipher blob payload version");

        var contentMap = Cbor.AsMap(wrapper.GetValueOrDefault("content"))
            ?? throw new CryptographicException("Cipher blob has no content map");

        return ParseContent(contentMap);
    }

    private static CipherBlobContent ParseContent(Dictionary<object, object?> content)
    {
        var name = GetString(content, "name") ?? throw new CryptographicException("Cipher blob has no name");

        var fields = new List<CipherBlobField>();
        if (content.TryGetValue("fields", out var rawFields) && Cbor.AsList(rawFields) is { } fieldList)
        {
            foreach (var rawField in fieldList)
            {
                if (Cbor.AsMap(rawField) is not { } field)
                    continue;
                var fieldName = GetString(field, "name") ?? string.Empty;
                var fieldType = Cbor.TryGetInt(field, "type", out var t) ? (int)t : 0;
                fields.Add(new CipherBlobField(fieldName, GetString(field, "value"), fieldType));
            }
        }

        CipherBlobLogin? login = null;
        CipherBlobSshKey? sshKey = null;
        var typeData = content.TryGetValue("typeData", out var rawTypeData)
            ? Cbor.AsMap(rawTypeData)
            : null;
        var type = typeData != null ? GetString(typeData, "type") : null;

        if (typeData != null && type == "login")
        {
            var uris = new List<string>();
            if (typeData.TryGetValue("uris", out var rawUris) && Cbor.AsList(rawUris) is { } uriList)
            {
                foreach (var rawUri in uriList)
                {
                    var uri = Cbor.AsMap(rawUri) is { } uriMap ? GetString(uriMap, "uri") : null;
                    if (!string.IsNullOrEmpty(uri))
                        uris.Add(uri);
                }
            }
            login = new CipherBlobLogin(
                GetString(typeData, "username"),
                GetString(typeData, "password"),
                GetString(typeData, "totp"),
                uris);
        }
        else if (typeData != null && type == "sshKey")
        {
            sshKey = new CipherBlobSshKey(
                GetString(typeData, "privateKey"),
                GetString(typeData, "publicKey"),
                GetString(typeData, "fingerprint"));
        }

        return new CipherBlobContent
        {
            Name = name,
            Notes = GetString(content, "notes"),
            Fields = fields,
            Login = login,
            SshKey = sshKey
        };
    }

    private static string? GetString(Dictionary<object, object?> map, string key) =>
        map.TryGetValue(key, out var raw) ? raw as string : null;
}
