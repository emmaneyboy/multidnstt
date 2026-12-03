using MultiDnstt.Core.Configuration;

namespace MultiDnstt.Core.Services;

public enum BinaryKind
{
    DnsttClient,
    HevSocks5Tunnel,
    Wintun,
}

public interface IBinaryLocator
{
    /// <summary>Returns the full path of an external binary or throws with an actionable message.</summary>
    string Resolve(BinaryKind kind);

    string BinariesPath { get; }
}

/// <summary>
/// Locates the three external binaries in the configured folder or the application's own bin folder.
/// </summary>
public sealed class BinaryLocator : IBinaryLocator
{
    public BinaryLocator(IConfigurationService configuration)
    {
        var configured = configuration.Settings.BinariesPath;
        BinariesPath = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppContext.BaseDirectory, "bin")
            : Path.GetFullPath(configured.Trim(), AppContext.BaseDirectory);
    }

    public string BinariesPath { get; }

    public string Resolve(BinaryKind kind)
    {
        var fileName = kind switch
        {
            BinaryKind.DnsttClient => "dnstt-client.exe",
            BinaryKind.HevSocks5Tunnel => "hev-socks5-tunnel.exe",
            BinaryKind.Wintun => "wintun.dll",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        var path = Path.Combine(BinariesPath, fileName);
        if (File.Exists(path))
        {
            return path;
        }

        throw new FileNotFoundException(
            $"{fileName} was not found. Place it in '{BinariesPath}' or set the binaries path in Settings.",
            fileName);
    }

}
