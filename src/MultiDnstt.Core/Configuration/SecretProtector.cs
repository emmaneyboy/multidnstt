using System.Security.Cryptography;
using System.Text;

namespace MultiDnstt.Core.Configuration;

/// <summary>
/// Protects secrets at rest with Windows DPAPI (current user scope). Protected values are stored as
/// `enc:<base64>` so that plain example profiles still import correctly.
/// </summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string stored);

    bool IsProtected(string stored);
}

public sealed class DpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "enc:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MultiDnstt.v1.secrets");

    public bool IsProtected(string stored) => stored.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        var bytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(plaintext), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(bytes);
    }

    public string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return string.Empty;
        }

        if (!IsProtected(stored))
        {
            return stored;
        }

        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(stored[Prefix.Length..]),
                Entropy,
                DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Written by another Windows account/machine: treat as missing credential.
            return string.Empty;
        }
    }
}
