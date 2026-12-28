using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using VaultwardenK8sSync.Configuration;
using VaultwardenK8sSync.Services;
using VaultwardenK8sSync.Services.Crypto;
using Xunit;

namespace VaultwardenK8sSync.Tests;

/// <summary>
/// Vaultwarden 1.38 creates V2 accounts by default: the user key is an XAES-256-GCM COSE key,
/// the private key and personal ciphers are COSE_Encrypt0 ("7.") / sealed data envelopes, and the
/// server rejects logins that advertise a client older than 2026.10.1 (2026.10.2 for desktop
/// device types). The fixture (Fixtures/vaultwarden-v2-account.json) carries a full account in
/// those wire formats and is served by a fake HTTP handler for the whole service flow.
/// </summary>
[Trait("Category", "Unit")]
public class VaultwardenV2AccountTests
{
    private static JsonElement LoadFixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "vaultwarden-v2-account.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    private static VaultwardenService CreateService(JsonElement fixture, HttpMessageHandler handler,
        List<string>? logs = null, Action<VaultwardenSettings>? configure = null)
    {
        var config = new VaultwardenSettings
        {
            ServerUrl = "https://vaultwarden.test",
            MasterPassword = fixture.GetProperty("password").GetString()!,
            ClientId = "user.00000000-0000-4000-8000-000000000001",
            ClientSecret = "api-secret"
        };
        configure?.Invoke(config);
        var logger = new Mock<ILogger<VaultwardenService>>();
        if (logs != null)
        {
            logger.Setup(l => l.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
                .Callback(new InvocationAction(invocation => logs.Add(invocation.Arguments[2].ToString() ?? string.Empty)));
        }
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handler));
        return new VaultwardenService(logger.Object, config, factory.Object);
    }

    private static JsonElement WithCipherMutation(JsonElement fixture, string cipherId, Action<JsonObject> mutate)
    {
        var array = JsonNode.Parse(fixture.GetProperty("ciphers").GetRawText())!.AsArray();
        var cipher = array.First(c => c!["id"]!.GetValue<string>() == cipherId)!.AsObject();
        mutate(cipher);
        return JsonDocument.Parse(array.ToJsonString()).RootElement.Clone();
    }

    private const string InvalidBlob = "{\"format_version\":1,\"wrapped_cek\":\"2.AAAA|AAAA|AAAA\",\"envelope\":\"AAAA\"}";

    [Fact]
    public void ClientVersion_MeetsV2DesktopMinimum()
    {
        Assert.True(Version.Parse(VaultwardenService.ClientVersion) >= new Version(2026, 10, 2),
            "Vaultwarden 1.38 rejects V2 logins below 2026.10.1 and desktop device types below 2026.10.2");
    }

    [Theory]
    [InlineData("0101010101010101010101010101010101010101010101010101010101010101", "", "ce546ef63c9cc60765923609b33a9a1974e96e52daf2fcf7075e2271")]
    [InlineData("0303030303030303030303030303030303030303030303030303030303030303", "c2sp.org/XAES-256-GCM", "986ec1832593df5443a179437fd083bf3fdb41abd740a21f71eb769d")]
    public void XAes256Gcm_DecryptsC2spVectors(string keyHex, string aad, string ciphertextHex)
    {
        var key = Convert.FromHexString(keyHex);
        var nonce = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOPQRSTUVWX");
        var plaintext = XAes256Gcm.Decrypt(key, nonce, Encoding.UTF8.GetBytes(aad), Convert.FromHexString(ciphertextHex));
        Assert.Equal("XAES-256-GCM", Encoding.UTF8.GetString(plaintext));
    }


    [Fact]
    public void Cbor_RoundTripsMapsArraysAndIntegers()
    {
        var value = new Dictionary<object, object?>
        {
            [1L] = 3L,
            [2L] = -70010L,
            [3L] = new byte[] { 1, 2, 3 },
            ["text"] = "bitwarden",
            ["list"] = new List<object?> { true, null, 7L }
        };

        var decoded = Assert.IsType<Dictionary<object, object?>>(Cbor.Decode(Cbor.Encode(value)));

        Assert.Equal(3L, decoded[1L]);
        Assert.Equal(-70010L, decoded[2L]);
        Assert.Equal(new byte[] { 1, 2, 3 }, decoded[3L]);
        Assert.Equal("bitwarden", decoded["text"]);
        Assert.Equal(new List<object?> { true, null, 7L }, decoded["list"]);
    }

    [Fact]
    public void Cbor_RejectsCollectionLengthsBeyondInput()
    {
        // 0x9a/0xba + count 0x05f5e100 (100,000,000) with no elements following.
        Assert.Throws<FormatException>(() => Cbor.Decode(new byte[] { 0x9a, 0x05, 0xf5, 0xe1, 0x00 }));
        Assert.Throws<FormatException>(() => Cbor.Decode(new byte[] { 0xba, 0x05, 0xf5, 0xe1, 0x00 }));
    }

    [Fact]
    public void Cbor_RejectsExcessiveNesting()
    {
        var nested = new byte[101];
        Array.Fill(nested, (byte)0x81, 0, 100);
        nested[^1] = 0x00;
        Assert.Throws<FormatException>(() => Cbor.Decode(nested));
    }

    [Fact]
    public void XAes256Gcm_RejectsTamperedCiphertext()
    {
        var key = Convert.FromHexString("0101010101010101010101010101010101010101010101010101010101010101");
        var nonce = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOPQRSTUVWX");
        var ciphertext = Convert.FromHexString("ce546ef63c9cc60765923609b33a9a1974e96e52daf2fcf7075e2271");
        ciphertext[0] ^= 1;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(
            () => XAes256Gcm.Decrypt(key, nonce, Array.Empty<byte>(), ciphertext));
    }

    [Fact]
    public async Task GetItemsAsync_DecryptsV2OrganizationAndBlobCiphers()
    {
        var fixture = LoadFixture();
        var handler = new VaultwardenV2Handler(fixture);
        var service = CreateService(fixture, handler);

        Assert.True(await service.AuthenticateAsync());
        var items = await service.GetItemsAsync();

        Assert.Equal(4, items.Count);

        var orgItem = items.Single(i => i.Id == "c0a0c0a0-0000-4000-8000-000000000001");
        Assert.Equal("org-v2-secret", orgItem.Name);
        Assert.Equal("org item notes", orgItem.Notes);
        Assert.NotNull(orgItem.Fields);
        Assert.Equal("v2-ns", orgItem.Fields!.Single(f => f.Name == "namespaces").Value);
        Assert.Equal("org-token", orgItem.Fields!.Single(f => f.Name == "token").Value);
        Assert.Equal("org-user", orgItem.Login!.Username);
        Assert.Equal("org-password", orgItem.Login!.Password);
        Assert.Equal("https://org.example", orgItem.Login!.Uris!.Single().Uri);

        var blobLogin = items.Single(i => i.Id == "c0a0c0a0-0000-4000-8000-000000000002");
        Assert.Equal("blob-login", blobLogin.Name);
        Assert.Equal("blob login notes", blobLogin.Notes);
        Assert.Equal("blob-token", blobLogin.Fields!.Single(f => f.Name == "token").Value);
        Assert.Equal("blob-user", blobLogin.Login!.Username);
        Assert.Equal("blob-password", blobLogin.Login!.Password);
        Assert.Equal("otpauth://totp/blob?secret=JBSWY3DPEHPK3PXP", blobLogin.Login!.Totp);
        Assert.Equal("https://blob.example", blobLogin.Login!.Uris!.Single().Uri);

        var blobSsh = items.Single(i => i.Id == "c0a0c0a0-0000-4000-8000-000000000003");
        Assert.Equal("blob-ssh", blobSsh.Name);
        Assert.Contains("BEGIN OPENSSH PRIVATE KEY", blobSsh.SshKey!.PrivateKey);
        Assert.Equal("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFixtureKey", blobSsh.SshKey!.PublicKey);
        Assert.Equal("SHA256:fixturefixturefixture", blobSsh.SshKey!.Fingerprint);
        Assert.Equal("v2-ssh-ns", blobSsh.Fields!.Single(f => f.Name == "namespaces").Value);

        var yamlNote = items.Single(i => i.Id == "c0a0c0a0-0000-4000-8000-000000000004");
        Assert.Equal("yaml-note", yamlNote.Name);
        Assert.Contains("kind: Secret", yamlNote.Notes);
    }



    [Fact]
    public async Task GetItemsAsync_ThrowsWhenBlobCipherCannotBeDecrypted()
    {
        var fixture = LoadFixture();
        var ciphers = WithCipherMutation(fixture, "c0a0c0a0-0000-4000-8000-000000000002",
            cipher => cipher["data"] = InvalidBlob);
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture, ciphers));

        Assert.True(await service.AuthenticateAsync());
        var ex = await Assert.ThrowsAsync<VaultItemDecryptionException>(() => service.GetItemsAsync());
        Assert.Contains("c0a0c0a0-0000-4000-8000-000000000002", ex.Message);
    }

    [Fact]
    public async Task GetItemsAsync_FallsBackToLegacyFieldsWhenBlobIsUnreadable()
    {
        var fixture = LoadFixture();
        var ciphers = WithCipherMutation(fixture, "c0a0c0a0-0000-4000-8000-000000000001",
            cipher => cipher["data"] = InvalidBlob);
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture, ciphers));

        Assert.True(await service.AuthenticateAsync());
        var items = await service.GetItemsAsync();

        Assert.Equal(4, items.Count);
        var orgItem = items.Single(i => i.Id == "c0a0c0a0-0000-4000-8000-000000000001");
        Assert.Equal("org-v2-secret", orgItem.Name);
        Assert.Equal("v2-ns", orgItem.Fields!.Single(f => f.Name == "namespaces").Value);
    }

    [Fact]
    public async Task GetItemsAsync_DoesNotLogDecryptedFieldValues()
    {
        var fixture = LoadFixture();
        var logs = new List<string>();
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture), logs);

        Assert.True(await service.AuthenticateAsync());
        await service.GetItemsAsync();

        Assert.Contains(logs, line => line.StartsWith("Parsed field: name='namespaces'"));
        Assert.DoesNotContain(logs, line => line.Contains("v2-ns"));
        Assert.DoesNotContain(logs, line => line.Contains("org-token"));
    }


    [Fact]
    public async Task GetItemsAsync_ThrowsWhenBlobFailsAndLegacyContentIsEmpty()
    {
        var fixture = LoadFixture();
        var ciphers = WithCipherMutation(fixture, "c0a0c0a0-0000-4000-8000-000000000002", cipher =>
        {
            cipher["data"] = InvalidBlob;
            cipher["login"] = JsonNode.Parse("{}");
        });
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture, ciphers));

        Assert.True(await service.AuthenticateAsync());
        await Assert.ThrowsAsync<VaultItemDecryptionException>(() => service.GetItemsAsync());
    }

    [Fact]
    public async Task GetItemsAsync_ThrowsWhenBlobFailsAndLegacyValueDoesNotDecrypt()
    {
        var fixture = LoadFixture();
        var ciphers = WithCipherMutation(fixture, "c0a0c0a0-0000-4000-8000-000000000001", cipher =>
        {
            cipher["data"] = InvalidBlob;
            cipher["fields"]![2]!["value"] = "2.AAAA|AAAA|AAAA";
        });
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture, ciphers));

        Assert.True(await service.AuthenticateAsync());
        await Assert.ThrowsAsync<VaultItemDecryptionException>(() => service.GetItemsAsync());
    }

    [Fact]
    public async Task GetItemsAsync_SkipsDeletedCipherBeforeDecryption()
    {
        var fixture = LoadFixture();
        var ciphers = WithCipherMutation(fixture, "c0a0c0a0-0000-4000-8000-000000000002", cipher =>
        {
            cipher["data"] = InvalidBlob;
            cipher["deletedDate"] = "2026-01-01T00:00:00Z";
        });
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture, ciphers));

        Assert.True(await service.AuthenticateAsync());
        var items = await service.GetItemsAsync();

        Assert.Equal(3, items.Count);
        Assert.DoesNotContain(items, i => i.Id == "c0a0c0a0-0000-4000-8000-000000000002");
    }

    [Fact]
    public async Task GetItemsAsync_SkipsOutOfScopeCipherBeforeDecryption()
    {
        var fixture = LoadFixture();
        var ciphers = WithCipherMutation(fixture, "c0a0c0a0-0000-4000-8000-000000000002",
            cipher => cipher["data"] = InvalidBlob);
        var service = CreateService(fixture, new VaultwardenV2Handler(fixture, ciphers),
            configure: settings => settings.OrganizationId = "9a0f0b1c-2d3e-4f50-8a61-72738495a6b7");

        Assert.True(await service.AuthenticateAsync());
        var items = await service.GetItemsAsync();

        var orgItem = Assert.Single(items);
        Assert.Equal("c0a0c0a0-0000-4000-8000-000000000001", orgItem.Id);
    }

    private sealed class VaultwardenV2Handler : HttpMessageHandler
    {
        private static readonly Version V2DesktopMinimum = new(2026, 10, 2);
        private readonly JsonElement _fixture;
        private readonly JsonElement _ciphers;

        public VaultwardenV2Handler(JsonElement fixture, JsonElement? ciphers = null)
        {
            _fixture = fixture;
            _ciphers = ciphers ?? fixture.GetProperty("ciphers");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/identity/connect/token")
            {
                // Vaultwarden 1.38: every login needs the header, and V2 accounts need a recent version.
                var version = request.Headers.TryGetValues("Bitwarden-Client-Version", out var values)
                    ? values.FirstOrDefault()
                    : null;
                if (version == null || !Version.TryParse(version, out var parsed) || parsed < V2DesktopMinimum)
                {
                    return Task.FromResult(Json(HttpStatusCode.BadRequest,
                        "{\"error\":\"invalid_client_version\",\"error_description\":\"Please update your app to continue using Bitwarden\"}"));
                }
                return Task.FromResult(Json(HttpStatusCode.OK,
                    "{\"access_token\":\"v2-access-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}"));
            }

            if (request.Headers.Authorization?.Scheme != "Bearer")
                return Task.FromResult(Json(HttpStatusCode.Unauthorized, "{}"));

            return path switch
            {
                "/api/accounts/profile" => Task.FromResult(Json(HttpStatusCode.OK, _fixture.GetProperty("profile").GetRawText())),
                "/api/sync" => Task.FromResult(Json(HttpStatusCode.OK, _fixture.GetProperty("sync").GetRawText())),
                "/api/ciphers" => Task.FromResult(Json(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["data"] = _ciphers }))),
                _ => Task.FromResult(Json(HttpStatusCode.NotFound, "{}"))
            };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
