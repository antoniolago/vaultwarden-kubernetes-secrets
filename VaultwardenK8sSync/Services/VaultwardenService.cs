using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using Microsoft.Extensions.Logging;
using VaultwardenK8sSync.Models;
using VaultwardenK8sSync.Configuration;
using VaultwardenK8sSync.Services.Crypto;

namespace VaultwardenK8sSync.Services;

/// <summary>
/// Vaultwarden service using direct API calls instead of bw CLI.
/// Handles authentication, vault sync, and item decryption directly.
/// </summary>
public class VaultwardenService : IVaultwardenService
{
    private readonly ILogger<VaultwardenService> _logger;
    private readonly VaultwardenSettings _config;
    /// <summary>
    /// Sent on every API request. Vaultwarden 1.38 requires the header on every login and rejects
    /// V2 accounts below 2026.10.1 (2026.10.2 for desktop device types; the login below declares
    /// device type 6).
    /// </summary>
    internal const string ClientVersion = "2026.11.0";

    private readonly HttpClient _httpClient;
    private bool _isAuthenticated = false;
    private string? _accessToken;
    private SymmetricKey? _userKey;
    private readonly Dictionary<string, SymmetricKey> _orgKeys = new();
    private int _consecutiveEmptyResults = 0;
    private DateTime _lastSuccessfulFetch = DateTime.MinValue;

    public VaultwardenService(
        ILogger<VaultwardenService> logger,
        VaultwardenSettings config,
        IHttpClientFactory? httpClientFactory = null)
    {
        _logger = logger;
        _config = config;
        
        // Create HttpClient with SSL certificate validation disabled for self-signed certs
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
        };
        _httpClient = httpClientFactory?.CreateClient("Vaultwarden") ?? new HttpClient(handler);
        _httpClient.Timeout = TimeSpan.FromSeconds(60);

        // Bitwarden/Vaultwarden requires a valid semver in the Bitwarden-Client-Version header
        // on API requests. Without this, Bitwarden-compatible servers may reject requests.
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Bitwarden-Client-Version", ClientVersion);
    }

    public async Task<bool> AuthenticateAsync()
    {
        // Validate configuration first (non-transient, no retry needed)
        if (string.IsNullOrEmpty(_config.ServerUrl))
        {
            _logger.LogError("ServerUrl is not configured");
            return false;
        }

        if (!IsValidServerUrl(_config.ServerUrl))
        {
            _logger.LogError("Invalid ServerUrl format: {ServerUrl}", _config.ServerUrl);
            return false;
        }

        // Retry with exponential backoff for transient network failures
        // e.g., TLS proxy not ready yet, DNS resolution race, socket exhaustion
        int maxRetries = 5;
        int delayMs = 1000;
        int maxDelayMs = 8000;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                // Step 1: Login with API key to get access token
                var loginSuccess = await LoginWithApiKeyAsync();
                if (!loginSuccess)
                {
                    // LoginWithApiKeyAsync already logged details; non-transient failures
                    // (bad credentials, invalid config) return false without throwing
                    _logger.LogError("API key login failed");
                    return false;
                }

                // Step 2: Get encryption keys by "unlocking" with master password
                var unlockSuccess = await UnlockVaultAsync();
                if (!unlockSuccess)
                {
                    _logger.LogError("Vault unlock (key derivation) failed");
                    return false;
                }

                _isAuthenticated = true;
                return true;
            }
            catch (HttpRequestException ex) when (IsTransientHttpException(ex))
            {
                if (attempt < maxRetries)
                {
                    _logger.LogWarning(ex,
                        "Transient connection failure during authentication (attempt {Attempt}/{MaxRetries}), retrying in {Delay}ms...",
                        attempt, maxRetries, delayMs);
                    await Task.Delay(delayMs);
                    delayMs = Math.Min(delayMs * 2, maxDelayMs);
                }
                else
                {
                    _logger.LogError(ex,
                        "Authentication failed after {MaxRetries} attempts due to persistent connection issues: {Message}",
                        maxRetries, ex.Message);
                    return false;
                }
            }
            catch (SocketException ex)
            {
                if (attempt < maxRetries)
                {
                    _logger.LogWarning(ex,
                        "Transient socket failure during authentication (attempt {Attempt}/{MaxRetries}), retrying in {Delay}ms...",
                        attempt, maxRetries, delayMs);
                    await Task.Delay(delayMs);
                    delayMs = Math.Min(delayMs * 2, maxDelayMs);
                }
                else
                {
                    _logger.LogError(ex,
                        "Authentication failed after {MaxRetries} attempts due to persistent socket issues: {Message}",
                        maxRetries, ex.Message);
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Authentication failed: {Message}", ex.Message);
                return false;
            }
        }

        return false;
    }

    private async Task<bool> LoginWithApiKeyAsync()
    {
        if (string.IsNullOrEmpty(_config.ClientId) || string.IsNullOrEmpty(_config.ClientSecret))
        {
            _logger.LogError("ClientId and ClientSecret are required");
            return false;
        }

        try
        {
            var tokenUrl = $"{_config.ServerUrl}/identity/connect/token";
            var isOrgApiKey = _config.ClientId.StartsWith("organization.", StringComparison.OrdinalIgnoreCase);
            
            var formParams = new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["scope"] = isOrgApiKey ? "api.organization" : "api",
                ["client_id"] = _config.ClientId,
                ["client_secret"] = _config.ClientSecret
            };
            
            // User API keys need device info, organization API keys don't
            if (!isOrgApiKey)
            {
                var deviceId = DeviceIdGenerator.GetOrGenerateDeviceId(_config);
                _logger.LogDebug("Using device identifier: {DeviceIdPrefix}...", deviceId[..8]);

                formParams["deviceType"] = "6";
                formParams["deviceIdentifier"] = deviceId;
                formParams["deviceName"] = "vaultwarden-k8s-sync";
            }
            
            var content = new FormUrlEncodedContent(formParams);

            var response = await _httpClient.PostAsync(tokenUrl, content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("API key login failed: {StatusCode} - {Response}", 
                    response.StatusCode, responseBody);
                return false;
            }

            var tokenResponse = JsonSerializer.Deserialize<JsonElement>(responseBody);
            _accessToken = tokenResponse.GetProperty("access_token").GetString();

            if (string.IsNullOrEmpty(_accessToken))
            {
                _logger.LogError("No access token in response");
                return false;
            }

            _httpClient.DefaultRequestHeaders.Authorization = 
                new AuthenticationHeaderValue("Bearer", _accessToken);

            _logger.LogInformation("API key login successful");
            return true;
        }
        catch (HttpRequestException ex) when (IsTransientHttpException(ex))
        {
            _logger.LogWarning(ex, "API key login transient failure: {Message}", ex.Message);
            throw; // propagate to AuthenticateAsync retry loop
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "API key login exception: {Message}", ex.Message);
            return false;
        }
    }

    private async Task<bool> UnlockVaultAsync()
    {
        if (string.IsNullOrWhiteSpace(_config.MasterPassword))
        {
            _logger.LogError("Master password is not configured");
            return false;
        }

        try
        {
            // Get user profile to get the encrypted symmetric key
            var profileUrl = $"{_config.ServerUrl}/api/accounts/profile";
            var response = await _httpClient.GetAsync(profileUrl);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to get profile: {StatusCode} - {Response}", 
                    response.StatusCode, responseBody);
                return false;
            }

            var profile = JsonSerializer.Deserialize<JsonElement>(responseBody);
            
            // Get email and encrypted key - handle different casing
            string? email = null;
            string? encryptedKey = null;
            int kdfIterations = 600000;

            if (profile.TryGetProperty("email", out var emailProp))
                email = emailProp.GetString();
            else if (profile.TryGetProperty("Email", out emailProp))
                email = emailProp.GetString();

            if (profile.TryGetProperty("key", out var keyProp))
                encryptedKey = keyProp.GetString();
            else if (profile.TryGetProperty("Key", out keyProp))
                encryptedKey = keyProp.GetString();

            if (profile.TryGetProperty("kdfIterations", out var kdfProp))
                kdfIterations = kdfProp.GetInt32();
            else if (profile.TryGetProperty("KdfIterations", out kdfProp))
                kdfIterations = kdfProp.GetInt32();

            // Get KDF type (0 = PBKDF2, 1 = Argon2id)
            int kdfType = 0;
            if (profile.TryGetProperty("kdf", out var kdfTypeProp))
                kdfType = kdfTypeProp.GetInt32();
            else if (profile.TryGetProperty("Kdf", out kdfTypeProp))
                kdfType = kdfTypeProp.GetInt32();

            // Get Argon2 parameters if needed
            int? argonMemory = null, argonParallelism = null;
            if (kdfType == 1)
            {
                if (profile.TryGetProperty("kdfMemory", out var memProp) || profile.TryGetProperty("KdfMemory", out memProp))
                    argonMemory = memProp.GetInt32();
                if (profile.TryGetProperty("kdfParallelism", out var parProp) || profile.TryGetProperty("KdfParallelism", out parProp))
                    argonParallelism = parProp.GetInt32();
            }

            // Get encrypted private key for org key decryption
            string? encryptedPrivateKey = null;
            if (profile.TryGetProperty("privateKey", out var privKeyProp) || profile.TryGetProperty("PrivateKey", out privKeyProp))
                encryptedPrivateKey = privKeyProp.ValueKind != JsonValueKind.Null ? privKeyProp.GetString() : null;

            _logger.LogDebug("Profile KDF settings: type={KdfType}, iterations={Iterations}, hasPrivateKey={HasPrivKey}",
                kdfType, kdfIterations, !string.IsNullOrEmpty(encryptedPrivateKey));

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(encryptedKey))
            {
                _logger.LogError("Profile missing email or key. Response: {Response}", responseBody);
                return false;
            }

            _logger.LogDebug("KDF: type={KdfType}, iterations={Iterations}", kdfType, kdfIterations);

            // Derive master key from password
            byte[] masterKey;
            if (kdfType == 1)
            {
                // Argon2id
                if (argonMemory == null || argonParallelism == null)
                {
                    _logger.LogError("Argon2id KDF requires memory and parallelism parameters");
                    return false;
                }
                masterKey = DeriveKeyArgon2id(_config.MasterPassword, email.ToLowerInvariant(), kdfIterations, argonMemory.Value, argonParallelism.Value);
            }
            else
            {
                // PBKDF2-SHA256 - try without HKDF first (older accounts), then with HKDF (newer accounts)
                masterKey = DeriveKeyPbkdf2(_config.MasterPassword, email.ToLowerInvariant(), kdfIterations);
            }

            // Decrypt the user key. V1 accounts store 64 raw bytes (enc key || mac key); V2 accounts
            // (Vaultwarden 1.38+) store a COSE_Key holding a 32-byte XAES-256-GCM key.
            SymmetricKey? symKey = null;
            byte[]? decryptedKey = null;
            string keyMethod = "none";

            if (kdfType == 0) // PBKDF2
            {
                // Try 1: Plain PBKDF2 without HKDF (legacy accounts, E2E tests)
                decryptedKey = DecryptSymmetricKey(encryptedKey, masterKey);
                if (decryptedKey is { Length: 64 })
                {
                    symKey = SymmetricKey.TryParseKeyBytes(decryptedKey);
                    keyMethod = "PBKDF2-plain";
                }

                if (symKey == null)
                {
                    // Try 2: HKDF-stretched keys with MAC verification (modern accounts)
                    var stretchedEncKey = HkdfStretch(masterKey, "enc", 32);
                    var stretchedMacKey = HkdfStretch(masterKey, "mac", 32);
                    decryptedKey = DecryptSymmetricKey(encryptedKey, stretchedEncKey, stretchedMacKey);
                    symKey = decryptedKey != null ? SymmetricKey.TryParseKeyBytes(decryptedKey) : null;
                    if (symKey != null)
                    {
                        keyMethod = "PBKDF2-HKDF";
                    }
                    else
                    {
                        // Try 3: HKDF enc key only, no MAC verification
                        decryptedKey = DecryptSymmetricKey(encryptedKey, stretchedEncKey);
                        symKey = decryptedKey != null ? SymmetricKey.TryParseKeyBytes(decryptedKey) : null;
                        if (symKey != null)
                            keyMethod = "PBKDF2-HKDF-noMAC";
                    }
                }
            }
            else // Argon2id
            {
                // Argon2id already includes HKDF in DeriveKeyArgon2id, but need mac key too
                var macKey = HkdfStretch(masterKey, "mac", 32);
                decryptedKey = DecryptSymmetricKey(encryptedKey, masterKey, macKey);
                symKey = decryptedKey != null ? SymmetricKey.TryParseKeyBytes(decryptedKey) : null;
                if (symKey != null)
                    keyMethod = "Argon2id-HKDF";
                else
                {
                    decryptedKey = DecryptSymmetricKey(encryptedKey, masterKey);
                    symKey = decryptedKey != null ? SymmetricKey.TryParseKeyBytes(decryptedKey) : null;
                    if (symKey != null)
                        keyMethod = "Argon2id-noMAC";
                }
            }

            _logger.LogDebug("Key derivation: KDF={KdfType}, iterations={Iterations}, method={Method}",
                kdfType, kdfIterations, keyMethod);

            if (symKey == null)
            {
                _logger.LogError("Failed to decrypt symmetric key (got {Length} bytes)", decryptedKey?.Length ?? 0);
                return false;
            }

            _logger.LogDebug("Symmetric key decrypted: {Length} bytes ({Algorithm})",
                symKey.Key.Length, symKey.Algorithm);

            _userKey = symKey;

            // Decrypt user's private key and organization keys from profile
            await DecryptOrgKeysFromProfile(profile, encryptedPrivateKey);

            _logger.LogInformation("Vault unlocked successfully");
            return true;
        }
        catch (HttpRequestException ex) when (IsTransientHttpException(ex))
        {
            _logger.LogWarning(ex, "Vault unlock transient failure: {Message}", ex.Message);
            throw; // propagate to AuthenticateAsync retry loop
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Vault unlock exception: {Message}", ex.Message);
            return false;
        }
    }

    public async Task<List<VaultwardenItem>> GetItemsAsync()
    {
        if (!_isAuthenticated)
        {
            _logger.LogWarning("Not authenticated - attempting authentication before fetching items...");
            var authSuccess = await AuthenticateAsync();
            if (!authSuccess)
            {
                throw new InvalidOperationException("Failed to authenticate with Vaultwarden");
            }
        }

        var items = await GetItemsInternalAsync();

        if (items.Count > 0)
        {
            _consecutiveEmptyResults = 0;
            _lastSuccessfulFetch = DateTime.UtcNow;
            return items;
        }

        _consecutiveEmptyResults++;
        _logger.LogWarning("No items retrieved (consecutive: {Count})", _consecutiveEmptyResults);

        var hadPreviousSuccess = _lastSuccessfulFetch != DateTime.MinValue;
        var timeSinceSuccess = DateTime.UtcNow - _lastSuccessfulFetch;
        var shouldReAuth = hadPreviousSuccess || _consecutiveEmptyResults >= 3 || timeSinceSuccess.TotalMinutes > 5;

        if (shouldReAuth)
        {
            _logger.LogWarning("Session may have expired. Attempting re-authentication...");
            _isAuthenticated = false;
            var reAuthSuccess = await AuthenticateAsync();

            if (reAuthSuccess)
            {
                _logger.LogInformation("Re-authentication successful, retrying item fetch...");
                _consecutiveEmptyResults = 0;
                items = await GetItemsInternalAsync();

                if (items.Count > 0)
                {
                    _lastSuccessfulFetch = DateTime.UtcNow;
                }
            }
            else
            {
                _logger.LogError("Re-authentication failed");
                if (hadPreviousSuccess)
                {
                    throw new InvalidOperationException("Session expired and re-authentication failed");
                }
            }
        }

        return items;
    }

    private async Task<List<VaultwardenItem>> GetItemsInternalAsync()
    {
        try
        {
            // First sync to get latest data
            await SyncVaultAsync();

            // Fetch all ciphers
            var ciphersUrl = $"{_config.ServerUrl}/api/ciphers";
            var response = await _httpClient.GetAsync(ciphersUrl);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to fetch ciphers: {StatusCode} - {Response}", 
                    response.StatusCode, responseBody);
                return new List<VaultwardenItem>();
            }

            var ciphersResponse = JsonSerializer.Deserialize<JsonElement>(responseBody);
            var items = new List<VaultwardenItem>();

            // Handle both array and object with "data" property
            JsonElement ciphersArray;
            if (ciphersResponse.ValueKind == JsonValueKind.Array)
            {
                ciphersArray = ciphersResponse;
            }
            else if (ciphersResponse.TryGetProperty("data", out var dataProp) || 
                     ciphersResponse.TryGetProperty("Data", out dataProp))
            {
                ciphersArray = dataProp;
            }
            else
            {
                _logger.LogWarning("Unexpected ciphers response format");
                return new List<VaultwardenItem>();
            }

            foreach (var cipher in ciphersArray.EnumerateArray())
            {
                if (!IsCipherInScope(cipher))
                    continue;

                try
                {
                    var item = ParseAndDecryptCipher(cipher);
                    if (item != null)
                        items.Add(item);
                }
                catch (VaultItemDecryptionException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to parse cipher");
                }
            }

            return items;
        }
        catch (VaultItemDecryptionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve items from Vaultwarden");
            return new List<VaultwardenItem>();
        }
    }

    /// <summary>
    /// Deleted and out-of-scope ciphers are filtered on their metadata before decryption so an
    /// unreadable cipher that would never be synced cannot abort the fetch.
    /// </summary>
    private bool IsCipherInScope(JsonElement cipher)
    {
        if ((cipher.TryGetProperty("deletedDate", out var deletedDate) || cipher.TryGetProperty("DeletedDate", out deletedDate))
            && deletedDate.ValueKind != JsonValueKind.Null)
            return false;

        if (!string.IsNullOrWhiteSpace(_config.OrganizationId))
        {
            var orgId = GetStringProperty(cipher, "organizationId", "OrganizationId");
            if (!string.Equals(orgId, _config.OrganizationId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(_config.FolderId))
        {
            var folderId = GetStringProperty(cipher, "folderId", "FolderId");
            if (!string.Equals(folderId, _config.FolderId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(_config.CollectionId))
        {
            if (!(cipher.TryGetProperty("collectionIds", out var collectionIds) || cipher.TryGetProperty("CollectionIds", out collectionIds)) ||
                collectionIds.ValueKind != JsonValueKind.Array ||
                !collectionIds.EnumerateArray().Any(c => string.Equals(c.GetString(), _config.CollectionId, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        return true;
    }

    private static string? GetStringProperty(JsonElement element, string lowerName, string upperName)
    {
        if (!element.TryGetProperty(lowerName, out var value) && !element.TryGetProperty(upperName, out value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private VaultwardenItem? ParseAndDecryptCipher(JsonElement cipher)
    {
        var item = new VaultwardenItem();

        // Get basic properties
        if (cipher.TryGetProperty("id", out var idProp) || cipher.TryGetProperty("Id", out idProp))
            item.Id = idProp.GetString() ?? "";

        if (cipher.TryGetProperty("organizationId", out var orgProp) || cipher.TryGetProperty("OrganizationId", out orgProp))
            item.OrganizationId = orgProp.ValueKind != JsonValueKind.Null ? orgProp.GetString() : null;

        if (cipher.TryGetProperty("folderId", out var folderProp) || cipher.TryGetProperty("FolderId", out folderProp))
            item.FolderId = folderProp.ValueKind != JsonValueKind.Null ? folderProp.GetString() : null;

        if (cipher.TryGetProperty("type", out var typeProp) || cipher.TryGetProperty("Type", out typeProp))
            item.Type = typeProp.GetInt32();

        if (cipher.TryGetProperty("deletedDate", out var deletedDateProp) || cipher.TryGetProperty("DeletedDate", out deletedDateProp))
            item.DeletedDate = deletedDateProp.ValueKind != JsonValueKind.Null ? deletedDateProp.GetDateTime() : null;

        // Use the org key for organization items, the user key otherwise.
        var orgId = item.OrganizationId;
        SymmetricKey? wrappingKey = _userKey;
        if (!string.IsNullOrEmpty(orgId))
        {
            if (_orgKeys.TryGetValue(orgId, out var orgKey))
                wrappingKey = orgKey;
            else
                _logger.LogWarning("Item {Id}: orgId={OrgId} but NO matching org key!", item.Id, orgId);
        }

        // Newer clients (web vault 2026.10+) store a per-item key in cipher.key, wrapped with the
        // org (or user) key. Everything else in the item is encrypted with that item key.
        var contentKey = wrappingKey;
        if ((cipher.TryGetProperty("key", out var itemKeyProp) || cipher.TryGetProperty("Key", out itemKeyProp))
            && itemKeyProp.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(itemKeyProp.GetString()))
        {
            var itemKey = UnwrapItemKey(itemKeyProp.GetString()!, wrappingKey, item.Id);
            if (itemKey != null)
                contentKey = itemKey;
        }

        // Get collection IDs
        if (cipher.TryGetProperty("collectionIds", out var collProp) || cipher.TryGetProperty("CollectionIds", out collProp))
        {
            if (collProp.ValueKind == JsonValueKind.Array)
            {
                item.CollectionIds = collProp.EnumerateArray()
                    .Select(c => c.GetString() ?? "")
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
            }
        }

        // V2 accounts seal personal items into cipher.data; organization items stay field-encrypted.
        var blobDecrypted = false;
        Exception? blobFailure = null;
        if ((cipher.TryGetProperty("data", out var dataProp) || cipher.TryGetProperty("Data", out dataProp))
            && dataProp.ValueKind == JsonValueKind.String
            && dataProp.GetString() is { Length: > 0 } blobJson
            && contentKey != null)
        {
            try
            {
                ApplyBlobContent(item, CipherBlob.Decrypt(blobJson, contentKey));
                blobDecrypted = true;
            }
            catch (Exception ex)
            {
                blobFailure = ex;
                _logger.LogWarning("Item {Id}: failed to decrypt blob cipher: {Message}", item.Id, ex.Message);
            }
        }

        if (!blobDecrypted)
        {
            var legacyDecryptFailed = false;
            try
            {
                if (cipher.TryGetProperty("name", out var nameProp) || cipher.TryGetProperty("Name", out nameProp))
                    item.Name = DecryptString(nameProp.GetString(), contentKey, ref legacyDecryptFailed) ?? string.Empty;

                // Decrypt notes
                if (cipher.TryGetProperty("notes", out var notesProp) || cipher.TryGetProperty("Notes", out notesProp))
                    item.Notes = (notesProp.ValueKind != JsonValueKind.Null ? DecryptString(notesProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;

                // Parse login data (type 1)
                if (item.Type == 1)
                {
                    if ((cipher.TryGetProperty("login", out var loginProp) || cipher.TryGetProperty("Login", out loginProp))
                        && loginProp.ValueKind == JsonValueKind.Object)
                    {
                        item.Login = new LoginInfo();

                        if (loginProp.TryGetProperty("username", out var userProp) || loginProp.TryGetProperty("Username", out userProp))
                            item.Login.Username = (userProp.ValueKind != JsonValueKind.Null ? DecryptString(userProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;

                        if (loginProp.TryGetProperty("password", out var passProp) || loginProp.TryGetProperty("Password", out passProp))
                            item.Login.Password = (passProp.ValueKind != JsonValueKind.Null ? DecryptString(passProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;

                        if (loginProp.TryGetProperty("totp", out var totpProp) || loginProp.TryGetProperty("Totp", out totpProp))
                            item.Login.Totp = totpProp.ValueKind != JsonValueKind.Null ? DecryptString(totpProp.GetString(), contentKey, ref legacyDecryptFailed) : null;

                        // Parse URIs
                        if (loginProp.TryGetProperty("uris", out var urisProp) || loginProp.TryGetProperty("Uris", out urisProp))
                        {
                            if (urisProp.ValueKind == JsonValueKind.Array)
                            {
                                item.Login.Uris = new List<UriInfo>();
                                foreach (var uri in urisProp.EnumerateArray())
                                {
                                    if (uri.TryGetProperty("uri", out var uriVal) || uri.TryGetProperty("Uri", out uriVal))
                                    {
                                        var decryptedUri = DecryptString(uriVal.GetString(), contentKey, ref legacyDecryptFailed);
                                        if (!string.IsNullOrEmpty(decryptedUri))
                                        {
                                            item.Login.Uris.Add(new UriInfo { Uri = decryptedUri });
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Parse SSH key data (type 5)
                if (item.Type == 5)
                {
                    if ((cipher.TryGetProperty("sshKey", out var sshKeyProp) || cipher.TryGetProperty("SshKey", out sshKeyProp))
                        && sshKeyProp.ValueKind == JsonValueKind.Object)
                    {
                        item.SshKey = new SshKeyInfo();
                        if (sshKeyProp.TryGetProperty("privateKey", out var privateKeyProp) || sshKeyProp.TryGetProperty("PrivateKey", out privateKeyProp))
                            item.SshKey.PrivateKey = (privateKeyProp.ValueKind != JsonValueKind.Null ? DecryptString(privateKeyProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;
                        if (sshKeyProp.TryGetProperty("publicKey", out var publicKeyProp) || sshKeyProp.TryGetProperty("PublicKey", out publicKeyProp))
                            item.SshKey.PublicKey = (publicKeyProp.ValueKind != JsonValueKind.Null ? DecryptString(publicKeyProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;
                        if (sshKeyProp.TryGetProperty("keyFingerprint", out var keyFingerprintProp) || sshKeyProp.TryGetProperty("KeyFingerprint", out keyFingerprintProp))
                            item.SshKey.Fingerprint = (keyFingerprintProp.ValueKind != JsonValueKind.Null ? DecryptString(keyFingerprintProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;
                    }
                }

                // Parse fields
                if (cipher.TryGetProperty("fields", out var fieldsProp) || cipher.TryGetProperty("Fields", out fieldsProp))
                {
                    if (fieldsProp.ValueKind == JsonValueKind.Array)
                    {
                        var fieldCount = fieldsProp.GetArrayLength();
                        _logger.LogDebug("Item {Name} has {FieldCount} fields", item.Name, fieldCount);
                        item.Fields = new List<FieldInfo>();
                        foreach (var field in fieldsProp.EnumerateArray())
                        {
                            var vwField = new FieldInfo();

                            if (field.TryGetProperty("name", out var fnProp) || field.TryGetProperty("Name", out fnProp))
                                vwField.Name = (fnProp.ValueKind != JsonValueKind.Null ? DecryptString(fnProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;

                            if (field.TryGetProperty("value", out var fvProp) || field.TryGetProperty("Value", out fvProp))
                                vwField.Value = (fvProp.ValueKind != JsonValueKind.Null ? DecryptString(fvProp.GetString(), contentKey, ref legacyDecryptFailed) : null) ?? string.Empty;

                            if (field.TryGetProperty("type", out var ftProp) || field.TryGetProperty("Type", out ftProp))
                                vwField.Type = ftProp.GetInt32();

                            _logger.LogDebug("Parsed field: name='{Name}', valueLength={ValueLength}", vwField.Name, vwField.Value?.Length ?? 0);
                            item.Fields.Add(vwField);
                        }
                    }
                }
            }
            catch (VaultItemDecryptionException)
            {
                throw;
            }
            catch (Exception ex) when (blobFailure != null)
            {
                _logger.LogError(ex, "Item {Id}: failed to parse legacy fields after blob failure", item.Id);
                throw new VaultItemDecryptionException($"Item {item.Id}: failed to decrypt blob cipher", blobFailure);
            }

            if (blobFailure != null && (legacyDecryptFailed || !HasUsableParsedContent(item)))
            {
                _logger.LogError(blobFailure, "Item {Id}: failed to decrypt blob cipher and no usable legacy content decrypted", item.Id);
                throw new VaultItemDecryptionException($"Item {item.Id}: failed to decrypt blob cipher", blobFailure);
            }
        }

        // Parse attachments
        if (cipher.TryGetProperty("attachments", out var attachmentsProp) || cipher.TryGetProperty("Attachments", out attachmentsProp))
        {
            if (attachmentsProp.ValueKind == JsonValueKind.Array)
            {
                item.Attachments = new List<AttachmentInfo>();
                foreach (var att in attachmentsProp.EnumerateArray())
                {
                    var attInfo = new AttachmentInfo();

                    if (att.TryGetProperty("id", out var attIdProp) || att.TryGetProperty("Id", out attIdProp))
                        attInfo.Id = attIdProp.GetString() ?? string.Empty;

                    if (att.TryGetProperty("fileName", out var attNameProp) || att.TryGetProperty("FileName", out attNameProp))
                    {
                        var encryptedFileName = attNameProp.ValueKind != JsonValueKind.Null ? (attNameProp.GetString() ?? string.Empty) : string.Empty;
                        attInfo.FileName = DecryptString(encryptedFileName, contentKey) ?? encryptedFileName;
                    }

                    if (att.TryGetProperty("size", out var attSizeProp) || att.TryGetProperty("Size", out attSizeProp))
                    {
                        if (attSizeProp.ValueKind == JsonValueKind.Number)
                            attInfo.Size = attSizeProp.GetInt64();
                        else if (attSizeProp.ValueKind == JsonValueKind.String && long.TryParse(attSizeProp.GetString(), out var sizeVal))
                            attInfo.Size = sizeVal;
                    }

                    if (att.TryGetProperty("sizeName", out var attSizeNameProp) || att.TryGetProperty("SizeName", out attSizeNameProp))
                        attInfo.SizeName = attSizeNameProp.ValueKind != JsonValueKind.Null ? (attSizeNameProp.GetString() ?? string.Empty) : string.Empty;

                    if (att.TryGetProperty("url", out var attUrlProp) || att.TryGetProperty("Url", out attUrlProp))
                        attInfo.Url = attUrlProp.ValueKind != JsonValueKind.Null ? (attUrlProp.GetString() ?? string.Empty) : string.Empty;

                    if (att.TryGetProperty("key", out var attKeyProp) || att.TryGetProperty("Key", out attKeyProp))
                        attInfo.Key = attKeyProp.ValueKind != JsonValueKind.Null ? attKeyProp.GetString() : null;

                    _logger.LogDebug("Parsed attachment: id='{Id}', fileName='{FileName}'", attInfo.Id, attInfo.FileName);
                    item.Attachments.Add(attInfo);
                }
            }
        }

        return item;
    }

    private static bool HasUsableParsedContent(VaultwardenItem item) =>
        !string.IsNullOrEmpty(item.Name) ||
        !string.IsNullOrEmpty(item.Notes) ||
        (item.Fields?.Any(f => !string.IsNullOrEmpty(f.Name) || !string.IsNullOrEmpty(f.Value)) ?? false) ||
        (item.Login != null &&
         (!string.IsNullOrEmpty(item.Login.Username) || !string.IsNullOrEmpty(item.Login.Password) ||
          !string.IsNullOrEmpty(item.Login.Totp) || (item.Login.Uris?.Count ?? 0) > 0)) ||
        (item.SshKey != null &&
         (!string.IsNullOrEmpty(item.SshKey.PrivateKey) || !string.IsNullOrEmpty(item.SshKey.PublicKey) ||
          !string.IsNullOrEmpty(item.SshKey.Fingerprint)));

    private SymmetricKey? UnwrapItemKey(string encrypted, SymmetricKey? wrappingKey, string itemId)
    {
        if (wrappingKey == null)
            return null;

        try
        {
            var bytes = EncString.Decrypt(encrypted, wrappingKey);
            var key = SymmetricKey.TryParseKeyBytes(bytes);
            if (key != null)
            {
                _logger.LogDebug("Item {Id}: per-item key unwrapped ({Len} bytes, {Algorithm})",
                    itemId, key.Key.Length, key.Algorithm);
                return key;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Item {Id}: per-item key decrypt failed: {Message}", itemId, ex.Message);
        }

        _logger.LogWarning("Item {Id}: could not unwrap per-item key, falling back to org/user key", itemId);
        return null;
    }

    private static void ApplyBlobContent(VaultwardenItem item, CipherBlobContent blob)
    {
        item.Name = blob.Name;
        item.Notes = blob.Notes ?? string.Empty;

        if (blob.Login != null)
        {
            item.Login = new LoginInfo
            {
                Username = blob.Login.Username ?? string.Empty,
                Password = blob.Login.Password ?? string.Empty,
                Totp = blob.Login.Totp,
                Uris = blob.Login.Uris.Count > 0
                    ? blob.Login.Uris.Select(u => new UriInfo { Uri = u }).ToList()
                    : null
            };
        }

        if (blob.SshKey != null)
        {
            item.SshKey = new SshKeyInfo
            {
                PrivateKey = blob.SshKey.PrivateKey ?? string.Empty,
                PublicKey = blob.SshKey.PublicKey ?? string.Empty,
                Fingerprint = blob.SshKey.Fingerprint ?? string.Empty
            };
        }

        if (blob.Fields.Count > 0)
        {
            item.Fields = blob.Fields
                .Select(f => new FieldInfo { Name = f.Name, Value = f.Value ?? string.Empty, Type = f.Type })
                .ToList();
        }
    }

    private async Task<bool> SyncVaultAsync()
    {
        try
        {
            var syncUrl = $"{_config.ServerUrl}/api/sync";
            var response = await _httpClient.GetAsync(syncUrl);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Sync failed: {StatusCode} - {Error}", response.StatusCode, error);
                return false;
            }

            _logger.LogDebug("Vault synced successfully");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sync failed with exception");
            return false;
        }
    }

    public async Task<VaultwardenItem?> GetItemAsync(string id)
    {
        if (!_isAuthenticated)
        {
            throw new InvalidOperationException("Not authenticated. Call AuthenticateAsync first.");
        }

        try
        {
            var url = $"{_config.ServerUrl}/api/ciphers/{id}";
            var response = await _httpClient.GetAsync(url);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Failed to get item {Id}: {StatusCode}", id, response.StatusCode);
                return null;
            }

            var cipher = JsonSerializer.Deserialize<JsonElement>(responseBody);
            return ParseAndDecryptCipher(cipher);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get item {Id}", id);
            return null;
        }
    }

    public async Task<string> GetItemPasswordAsync(string id)
    {
        var item = await GetItemAsync(id);
        return item?.Login?.Password ?? string.Empty;
    }

    public Task<bool> IsAuthenticatedAsync()
    {
        return Task.FromResult(_isAuthenticated);
    }

    public Task LogoutAsync()
    {
        _isAuthenticated = false;
        _accessToken = null;
        _userKey = null;
        _orgKeys.Clear();
        _httpClient.DefaultRequestHeaders.Authorization = null;
        return Task.CompletedTask;
    }

    public async Task<Dictionary<string, string>> GetOrganizationsMapAsync()
    {
        var orgMap = new Dictionary<string, string>();

        try
        {
            var url = $"{_config.ServerUrl}/api/sync";
            var response = await _httpClient.GetAsync(url);

            if (!response.IsSuccessStatusCode)
            {
                return orgMap;
            }

            var responseBody = await response.Content.ReadAsStringAsync();
            var syncData = JsonSerializer.Deserialize<JsonElement>(responseBody);

            if (syncData.TryGetProperty("profile", out var profile) || syncData.TryGetProperty("Profile", out profile))
            {
                if (profile.TryGetProperty("organizations", out var orgs) || profile.TryGetProperty("Organizations", out orgs))
                {
                    foreach (var org in orgs.EnumerateArray())
                    {
                        string? id = null, name = null;
                        if (org.TryGetProperty("id", out var idProp) || org.TryGetProperty("Id", out idProp))
                            id = idProp.GetString();
                        if (org.TryGetProperty("name", out var nameProp) || org.TryGetProperty("Name", out nameProp))
                            name = nameProp.GetString();

                        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        {
                            orgMap[id] = name;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching organizations map");
        }

        return orgMap;
    }

    public async Task<string?> GetCurrentUserEmailAsync()
    {
        try
        {
            var url = $"{_config.ServerUrl}/api/accounts/profile";
            var response = await _httpClient.GetAsync(url);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                var profile = JsonSerializer.Deserialize<JsonElement>(body);

                if (profile.TryGetProperty("email", out var emailProp) || profile.TryGetProperty("Email", out emailProp))
                {
                    return emailProp.GetString();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching current user email");
        }

        return null;
    }

    #region Cryptography

    private static byte[] DeriveKeyPbkdf2(string password, string salt, int iterations)
    {
        // PBKDF2-SHA256 to get master key (no HKDF - for older accounts)
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            Encoding.UTF8.GetBytes(salt),
            iterations,
            HashAlgorithmName.SHA256,
            32);
    }

    private static byte[] DeriveKeyArgon2id(string password, string salt, int iterations, int memoryKb, int parallelism)
    {
        var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = Encoding.UTF8.GetBytes(salt),
            DegreeOfParallelism = parallelism,
            MemorySize = memoryKb * 1024, // Convert KB to bytes
            Iterations = iterations
        };
        var masterKey = argon2.GetBytes(32);
        
        // Step 2: HKDF-Expand to get stretched key
        var stretchedKey = HkdfStretch(masterKey, "enc", 32);
        return stretchedKey;
    }

    private static byte[] HkdfStretch(byte[] key, string info, int outputLength)
    {
        // HKDF-Expand (RFC 5869) - Bitwarden uses Expand directly on master key
        // .NET's HKDF.Expand expects a PRK, but we can use DeriveKey which handles this
        var infoBytes = Encoding.UTF8.GetBytes(info);
        
        // Manual HKDF-Expand implementation to match Bitwarden exactly
        using var hmac = new HMACSHA256(key);
        var hashLen = 32; // SHA256 output
        var n = (int)Math.Ceiling((double)outputLength / hashLen);
        var output = new byte[outputLength];
        var previousBlock = Array.Empty<byte>();
        
        for (int i = 1; i <= n; i++)
        {
            var input = new byte[previousBlock.Length + infoBytes.Length + 1];
            previousBlock.CopyTo(input, 0);
            infoBytes.CopyTo(input, previousBlock.Length);
            input[^1] = (byte)i;
            
            previousBlock = hmac.ComputeHash(input);
            var copyLen = Math.Min(hashLen, outputLength - (i - 1) * hashLen);
            Array.Copy(previousBlock, 0, output, (i - 1) * hashLen, copyLen);
        }
        
        return output;
    }

    private Task DecryptOrgKeysFromProfile(JsonElement profile, string? encryptedPrivateKey)
    {
        _orgKeys.Clear();

        // Decrypt user's RSA private key first (needed for org key decryption). V1 stores "2.",
        // V2 stores a COSE "7." EncString under the user key.
        RSA? rsaPrivateKey = null;
        if (!string.IsNullOrEmpty(encryptedPrivateKey) && _userKey != null)
        {
            try
            {
                var privateKeyBytes = EncString.Decrypt(encryptedPrivateKey, _userKey);
                rsaPrivateKey = RSA.Create();
                rsaPrivateKey.ImportPkcs8PrivateKey(privateKeyBytes, out _);
                _logger.LogDebug("Decrypted user's RSA private key");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to decrypt/import RSA private key: {Message}", ex.Message);
                rsaPrivateKey?.Dispose();
                rsaPrivateKey = null;
            }
        }

        if (!profile.TryGetProperty("organizations", out var orgs) &&
            !profile.TryGetProperty("Organizations", out orgs))
        {
            rsaPrivateKey?.Dispose();
            return Task.CompletedTask;
        }

        foreach (var org in orgs.EnumerateArray())
        {
            string? orgId = null, encryptedKey = null;

            if (org.TryGetProperty("id", out var idProp) || org.TryGetProperty("Id", out idProp))
                orgId = idProp.GetString();
            if (org.TryGetProperty("key", out var keyProp) || org.TryGetProperty("Key", out keyProp))
                encryptedKey = keyProp.ValueKind != JsonValueKind.Null ? keyProp.GetString() : null;

            if (string.IsNullOrEmpty(orgId) || string.IsNullOrEmpty(encryptedKey))
                continue;

            // Org keys are RSA-OAEP encrypted (type 4, still used by V2 accounts) or wrapped
            // with the user key (type 2 in V1, type 7 COSE in V2).
            SymmetricKey? orgKey = null;
            try
            {
                if (encryptedKey.StartsWith("4.") && rsaPrivateKey != null)
                {
                    var orgKeyBytes = DecryptRsaOaep(encryptedKey, rsaPrivateKey);
                    if (orgKeyBytes != null)
                        orgKey = SymmetricKey.TryParseKeyBytes(orgKeyBytes);
                }
                else if (encryptedKey.StartsWith("2.") || encryptedKey.StartsWith("7."))
                {
                    if (_userKey != null)
                    {
                        var orgKeyBytes = EncString.Decrypt(encryptedKey, _userKey);
                        orgKey = SymmetricKey.TryParseKeyBytes(orgKeyBytes);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Org key decrypt failed for {OrgId}: {Message}", orgId, ex.Message);
            }

            if (orgKey != null)
            {
                _orgKeys[orgId] = orgKey;
                _logger.LogDebug("Decrypted org key for {OrgId}: {Len} bytes ({Algorithm})",
                    orgId, orgKey.Key.Length, orgKey.Algorithm);
            }
            else
            {
                _logger.LogWarning("Failed to decrypt org key for {OrgId} (type: {Type})",
                    orgId, encryptedKey.Length > 2 ? encryptedKey[..2] : "?");
            }
        }

        rsaPrivateKey?.Dispose();
        return Task.CompletedTask;
    }

    private byte[]? DecryptRsaOaep(string encrypted, RSA rsaKey)
    {
        try
        {
            // Format: 4.{base64-encrypted-data}
            if (!encrypted.StartsWith("4."))
                return null;

            var encryptedData = Convert.FromBase64String(encrypted[2..]);
            return rsaKey.Decrypt(encryptedData, RSAEncryptionPadding.OaepSHA1);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("RSA decryption failed: {Message}", ex.Message);
            return null;
        }
    }

    private byte[]? DecryptSymmetricKey(string encryptedKey, byte[] encKey, byte[]? macKey = null)
    {
        try
        {
            // Format: 2.{iv}|{data}|{mac} (AES-256-CBC with optional HMAC)
            var parts = encryptedKey.Split('.');
            if (parts.Length != 2 || parts[0] != "2")
            {
                _logger.LogError("Invalid key format: expected '2.xxx', got prefix '{Prefix}'", parts.Length > 0 ? parts[0] : "empty");
                return null;
            }
            
            var dataParts = parts[1].Split('|');
            
            if (dataParts.Length < 2)
            {
                _logger.LogError("Invalid key data format: expected at least 2 parts separated by |, got {Count}", dataParts.Length);
                return null;
            }
            
            var iv = Convert.FromBase64String(dataParts[0]);
            var data = Convert.FromBase64String(dataParts[1]);
            byte[]? mac = dataParts.Length > 2 ? Convert.FromBase64String(dataParts[2]) : null;

            // Verify MAC if present and macKey provided
            if (mac != null && macKey != null)
            {
                using var hmac = new HMACSHA256(macKey);
                var macData = new byte[iv.Length + data.Length];
                iv.CopyTo(macData, 0);
                data.CopyTo(macData, iv.Length);
                var computedMac = hmac.ComputeHash(macData);
                
                if (!computedMac.SequenceEqual(mac))
                {
                    _logger.LogDebug("MAC verification failed - wrong key");
                    return null;
                }
            }

            using var aes = Aes.Create();
            aes.Key = encKey;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            using var decryptor = aes.CreateDecryptor();
            return decryptor.TransformFinalBlock(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("DecryptSymmetricKey failed: {Message}", ex.Message);
            return null;
        }
    }

    private string? DecryptString(string? encrypted, SymmetricKey? key)
    {
        var failed = false;
        return DecryptString(encrypted, key, ref failed);
    }

    private string? DecryptString(string? encrypted, SymmetricKey? key, ref bool failed)
    {
        if (string.IsNullOrEmpty(encrypted) || key == null)
        {
            return null;
        }

        // Values without a known EncString prefix are stored in plain text.
        if (!encrypted.StartsWith("2.", StringComparison.Ordinal) &&
            !encrypted.StartsWith("7.", StringComparison.Ordinal))
        {
            return encrypted;
        }

        try
        {
            return EncString.DecryptString(encrypted, key);
        }
        catch (Exception ex)
        {
            failed = true;
            _logger.LogWarning("DecryptString failed: {Error} (prefix: {Prefix})",
                ex.Message, encrypted[..Math.Min(20, encrypted.Length)]);
            return null;
        }
    }

    #endregion

    /// <summary>
    /// Downloads the content of an attachment from Vaultwarden
    /// </summary>
    public async Task<byte[]?> DownloadAttachmentAsync(string attachmentUrl)
    {
        try
        {
            if (!_isAuthenticated || string.IsNullOrEmpty(_accessToken))
            {
                _logger.LogWarning("Cannot download attachment - not authenticated");
                return null;
            }

            string requestUrl;
            if (Uri.TryCreate(attachmentUrl, UriKind.Absolute, out var uriResult) 
                && (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps))
            {
                if (!IsSafeUrl(uriResult))
                {
                    _logger.LogWarning("Blocked attachment download from unsafe URL (SSRF prevention): {Url}", attachmentUrl);
                    return null;
                }
                requestUrl = attachmentUrl;
            }
            else
            {
                requestUrl = $"{_config.ServerUrl}{attachmentUrl}";
            }

            using var response = await _httpClient.GetAsync(requestUrl);
            
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to download attachment: {StatusCode}", response.StatusCode);
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception downloading attachment: {Url}", attachmentUrl);
            return null;
        }
    }

    public byte[]? DecryptAttachmentContent(byte[] encryptedContent, string encryptedKey, string? orgId = null)
    {
        try
        {
            SymmetricKey? wrappingKey = _userKey;
            if (!string.IsNullOrEmpty(orgId) && _orgKeys.TryGetValue(orgId, out var orgKey))
                wrappingKey = orgKey;
            if (wrappingKey == null)
                return null;

            var attachmentKeyBytes = EncString.Decrypt(encryptedKey, wrappingKey);
            var attachmentKey = SymmetricKey.TryParseKeyBytes(attachmentKeyBytes);
            if (attachmentKey == null ||
                attachmentKey.Algorithm is SymmetricKeyAlgorithm.Aes256Gcm or SymmetricKeyAlgorithm.XAes256Gcm)
            {
                _logger.LogWarning("Failed to decrypt attachment key");
                return null;
            }

            var contentStr = Encoding.UTF8.GetString(encryptedContent);
            if (!contentStr.StartsWith("2.", StringComparison.Ordinal) &&
                !contentStr.StartsWith("7.", StringComparison.Ordinal))
            {
                _logger.LogDebug("Attachment content does not appear to be encrypted, returning as-is");
                return encryptedContent;
            }

            return EncString.Decrypt(contentStr, attachmentKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to decrypt attachment content");
            return null;
        }
    }

    private static bool IsTransientHttpException(HttpRequestException ex)
    {
        // SocketException (e.g., "Resource temporarily unavailable") indicates
        // transient network/DNS issues that should be retried
        if (ex.InnerException is SocketException)
            return true;

        // Certain HTTP status codes are safe to retry
        if (ex.StatusCode.HasValue)
        {
            var code = (int)ex.StatusCode.Value;
            return code == 503 || code == 502 || code == 504 || code == 429;
        }

        return false;
    }

    internal static bool IsValidServerUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return false;

        var dangerousChars = new[] { ";", "`", "$", "&", "|", "\n", "\r", "'", "\"", "<", ">", "(", ")" };
        if (dangerousChars.Any(url.Contains))
            return false;

        return true;
    }

    private static bool IsSafeUrl(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            return false;

        if (IPAddress.TryParse(uri.DnsSafeHost, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
                return false;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                // RFC 1918: 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16
                if (bytes[0] == 10) return false;
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return false;
                if (bytes[0] == 192 && bytes[1] == 168) return false;
                // Link-local: 169.254.0.0/16
                if (bytes[0] == 169 && bytes[1] == 254) return false;
            }
        }

        return true;
    }
}
