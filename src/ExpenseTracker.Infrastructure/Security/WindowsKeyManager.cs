using System.Runtime.Versioning;
using System.Security.Cryptography;
using ExpenseTracker.Infrastructure.Configuration;
using ExpenseTracker.Services.Contracts;

namespace ExpenseTracker.Infrastructure.Security;

/// <summary>
/// Manages the SQLite encryption key using Windows DPAPI (CurrentUser scope).
/// The key is generated once on first use, encrypted with DPAPI, and persisted to disk.
/// It can only be decrypted by the same Windows user on the same machine.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsKeyManager : IKeyManager
{
    private static readonly string KeyFilePath =
        Path.Combine(AppPaths.GetAppDataDirectory(), ".dbkey");

    private static readonly string TempKeyFilePath = KeyFilePath + ".tmp";

    private string? _cachedKey;
    private readonly object _lock = new();

    public string GetDatabaseKey()
    {
        if (_cachedKey != null)
            return _cachedKey;

        lock (_lock)
        {
            if (_cachedKey != null)
                return _cachedKey;

            _cachedKey = File.Exists(KeyFilePath)
                ? LoadExistingKey()
                : GenerateAndPersistKey();

            return _cachedKey;
        }
    }

    private static string LoadExistingKey()
    {
        var encryptedBytes = File.ReadAllBytes(KeyFilePath);
        var decryptedBytes = ProtectedData.Unprotect(
            encryptedBytes, null, DataProtectionScope.CurrentUser);
        try
        {
            return Convert.ToBase64String(decryptedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decryptedBytes);
        }
    }

    private static string GenerateAndPersistKey()
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            var key = Convert.ToBase64String(keyBytes);

            var encryptedBytes = ProtectedData.Protect(
                keyBytes, null, DataProtectionScope.CurrentUser);

            Directory.CreateDirectory(Path.GetDirectoryName(KeyFilePath)!);
            File.WriteAllBytes(TempKeyFilePath, encryptedBytes);
            File.Move(TempKeyFilePath, KeyFilePath, overwrite: true);

            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }
}
