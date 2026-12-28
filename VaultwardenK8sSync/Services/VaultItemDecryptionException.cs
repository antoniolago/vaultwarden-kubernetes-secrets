namespace VaultwardenK8sSync.Services;

/// <summary>
/// A cipher that cannot be decrypted. This must abort the sync instead of returning a partial
/// snapshot: orphan cleanup would otherwise treat the missing item's secret as deleted.
/// </summary>
internal sealed class VaultItemDecryptionException : Exception
{
    public VaultItemDecryptionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
