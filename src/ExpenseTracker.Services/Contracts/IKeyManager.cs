namespace ExpenseTracker.Services.Contracts;

/// <summary>
/// Provides the encryption key used to protect the SQLite database.
/// </summary>
public interface IKeyManager
{
    /// <summary>
    /// Returns the database encryption key, generating and persisting one on first use.
    /// </summary>
    string GetDatabaseKey();
}
