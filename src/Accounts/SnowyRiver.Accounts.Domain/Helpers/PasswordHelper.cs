using System.Security.Cryptography;
using System.Text;

namespace SnowyRiver.Accounts.Domain.Helpers;
public static class PasswordHelper
{
    private const int HashSize = 32;
    // v1 使用 HMAC-SHA256 和 600,000 次迭代。更改参数时须使用新版本标识。
    private const string CurrentPrefix = "pbkdf2-v1$";
    private const int Iterations = 600_000;

    public static string CreateSalt(int size = 16) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size));

    public static string CreatePassword(string password, string salt)
    {
        Span<byte> hash = stackalloc byte[HashSize];
        DerivePasswordHash(password, salt, hash);
        return CurrentPrefix + Convert.ToBase64String(hash);
    }

    public static bool VerifyPassword(string password, string salt, string hash)
        => VerifyPassword(password, salt, hash, out _);

    public static bool VerifyPassword(string password, string salt, string hash, out bool needsRehash)
    {
        needsRehash = false;
        if (string.IsNullOrEmpty(hash))
            return false;

        var isCurrent = hash.StartsWith(CurrentPrefix, StringComparison.Ordinal);
        var encodedHash = isCurrent ? hash.AsSpan(CurrentPrefix.Length) : hash.AsSpan();
        Span<byte> expected = stackalloc byte[HashSize];
        if (!Convert.TryFromBase64Chars(encodedHash, expected, out var bytesWritten) || bytesWritten != HashSize)
            return false;

        Span<byte> actual = stackalloc byte[HashSize];
        if (isCurrent)
        {
            DerivePasswordHash(password, salt, actual);
        }
        else
        {
            var saltedPassword = Encoding.UTF8.GetBytes(string.Concat(password, salt));
            try
            {
                SHA256.HashData(saltedPassword, actual);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(saltedPassword);
            }
        }

        var matches = CryptographicOperations.FixedTimeEquals(expected, actual);
        needsRehash = matches && !isCurrent;
        return matches;
    }

    private static void DerivePasswordHash(string password, string salt, Span<byte> hash)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(passwordBytes, Encoding.UTF8.GetBytes(salt), hash, Iterations,
                HashAlgorithmName.SHA256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}
