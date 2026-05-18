using System.Diagnostics;
using System.Security.Cryptography;
using ExpenseTracker.Services.Contracts;

namespace ExpenseTracker.Infrastructure.Security;

/// <summary>
/// Manages the SQLite encryption key using the macOS Keychain via the `security` CLI.
/// The key is generated once on first use, stored in the login keychain, and can only
/// be retrieved by the current user.
/// </summary>
public sealed class MacKeyManager : IKeyManager
{
    private const string ServiceName = "ExpenseTracker";
    private const string AccountName = "DatabaseKey";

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

            _cachedKey = LoadFromKeychain() ?? GenerateAndStoreKey();
            return _cachedKey;
        }
    }

    private static string? LoadFromKeychain()
    {
        var psi = new ProcessStartInfo("security", $"find-generic-password -s \"{ServiceName}\" -a \"{AccountName}\" -w")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return null;

        var output = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit();

        return proc.ExitCode == 0 && !string.IsNullOrEmpty(output) ? output : null;
    }

    private static string GenerateAndStoreKey()
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            var key = Convert.ToBase64String(keyBytes);

            var psi = new ProcessStartInfo("security",
                $"add-generic-password -s \"{ServiceName}\" -a \"{AccountName}\" -w \"{key}\" -U")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to launch macOS security tool.");
            proc.WaitForExit();

            if (proc.ExitCode != 0)
            {
                var error = proc.StandardError.ReadToEnd().Trim();
                throw new InvalidOperationException(
                    $"Failed to store key in macOS Keychain (exit code {proc.ExitCode}).");
            }

            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }
}
