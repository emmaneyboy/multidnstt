using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace MultiDnstt.App.ViewModels;

/// <summary>About page: version, component versions and quick documentation pointers.</summary>
public sealed class AboutViewModel : ViewModelBase
{
    public AboutViewModel()
    {
        OpenDocsCommand = new RelayCommand(OpenDocumentation);
        CopyVersionCommand = new RelayCommand(CopyVersion);
    }

    public string AppName => "MultiDnstt";

    public string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public string Runtime => $"{Environment.OSVersion.VersionString} / .NET {Environment.Version}";

    public string Description =>
        "Multi-clone SlowDNS (DNSTT) + SSH desktop client.\n\n" +
        "Traffic chain:\n" +
        "  per clone: dnstt-client (UDP) → independent SSH session → per-clone SOCKS5\n" +
        "  central:   SOCKS5 load balancer 127.0.0.1:10808 (round robin, healthy endpoints only)\n" +
        "  system:    hev-socks5-tunnel → Wintun adapter → Windows routing / DNS\n\n" +
        "Every clone has its own process, ports, authentication and health state; failures never " +
        "take healthy clones down.";

    public string Components =>
        "dnstt-client.exe  – UDP SlowDNS tunnel transport (inspect with -h)\n" +
        "hev-socks5-tunnel.exe – Wintun packet forwarder (inspect with --version)\n" +
        "wintun.dll         – WireGuard Wintun virtual network driver\n" +
        "Tmds.Ssh          – SSH client for per-clone SOCKS5 forwarding\n" +
        "MaterialDesignInXaml – UI controls and theming";

    public RelayCommand OpenDocsCommand { get; }

    public RelayCommand CopyVersionCommand { get; }

    private void CopyVersion()
    {
        try
        {
            System.Windows.Clipboard.SetText($"{AppName} {Version} ({Runtime})");
            StatusMessage = "Version copied to clipboard.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private void OpenDocumentation()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "docs", "TROUBLESHOOTING.md") },
            });
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }
}
