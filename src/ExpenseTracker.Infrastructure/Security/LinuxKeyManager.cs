using System.Security.Cryptography;
using ExpenseTracker.Infrastructure.Configuration;
using ExpenseTracker.Services.Contracts;

namespace ExpenseTracker.Infrastructure.Security;

/// <summary>
/// Manages the SQLite encryption key on Linux using a file with restrictive permissions (600).
/// The key file is stored in the app data directory and is only readable by the owning user.
/// This is the best available option without a system keyring dependency.
/// </summary>
public sealed class LinuxKeyManager : IKeyManager
{
    private static readonly string KeyFilePath =
        Path.Combine(AppPaths.GetAppDataDirectory(), ".dbkey");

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
        return File.ReadAllText(KeyFilePath).Trim();
    }

    private static string GenerateAndPersistKey()
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            var key = Convert.ToBase64String(keyBytes);

            var dir = Path.GetDirectoryName(KeyFilePath)!;
            Directory.CreateDirectory(dir);

            // Write key, then restrict permissions to owner-only (chmod 600).
            File.WriteAllText(KeyFilePath, key);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(KeyFilePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }
}
