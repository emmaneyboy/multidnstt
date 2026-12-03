using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Services;

namespace MultiDnstt.Core.Network;

public sealed record WintunDevice(string Name, Guid DeviceId)
{
    public const string NamePrefix = "MultiDnstt-";

    public static WintunDevice Create()
    {
        var id = Guid.NewGuid();
        return new WintunDevice(NamePrefix + id.ToString("N")[..12], id);
    }
}

public sealed record WintunAdapter(string Name, Guid InterfaceId, uint InterfaceIndex);

public interface IWintunService
{
    void CheckAvailability(WintunDevice device);
    Task<WintunAdapter> WaitForAdapterAsync(WintunDevice device, IHevSocks5TunnelService owner, CancellationToken cancellationToken);
    bool IsUp(WintunAdapter adapter);
    Task RemoveAsync(WintunDevice device, CancellationToken cancellationToken);
}

/// <summary>Identifies the Wintun device created and owned by the HEV process.</summary>
public sealed class WintunService(IBinaryLocator binaries, ILogService log, IProcessRunner runner) : IWintunService
{
    private string? _path;
    private OpenAdapter? _open;
    private ReadLuid? _readLuid;
    private CloseAdapter? _close;

    public void CheckAvailability(WintunDevice device)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new InvalidOperationException("Run MultiDnstt as administrator to configure Wintun and Windows routing.");
        }

        var dll = binaries.Resolve(BinaryKind.Wintun);
        if (!string.Equals(Path.GetDirectoryName(dll), Path.GetDirectoryName(binaries.Resolve(BinaryKind.HevSocks5Tunnel)),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Place wintun.dll next to hev-socks5-tunnel.exe in the same bin folder.");
        }

        if (NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Network interface '{device.Name}' already exists.");
        }

        if (!string.Equals(dll, _path, StringComparison.OrdinalIgnoreCase))
        {
            // Wintun may queue native work after WintunCloseAdapter. Keep the module loaded for the process lifetime.
            var module = NativeLibrary.Load(dll);
            _open = Marshal.GetDelegateForFunctionPointer<OpenAdapter>(NativeLibrary.GetExport(module, "WintunOpenAdapter"));
            _readLuid = Marshal.GetDelegateForFunctionPointer<ReadLuid>(NativeLibrary.GetExport(module, "WintunGetAdapterLUID"));
            _close = Marshal.GetDelegateForFunctionPointer<CloseAdapter>(NativeLibrary.GetExport(module, "WintunCloseAdapter"));
            _path = dll;
        }
    }

    public async Task<WintunAdapter> WaitForAdapterAsync(WintunDevice device, IHevSocks5TunnelService owner, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!owner.IsRunning)
            {
                throw new IOException($"hev-socks5-tunnel exited before '{device.Name}' was ready. See its process log.");
            }

            var networkInterface = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.OperationalStatus == OperationalStatus.Up && n.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase));
            if (networkInterface is not null)
            {
                var handle = _open!(device.Name);
                if (handle != IntPtr.Zero)
                {
                    try
                    {
                        _readLuid!(handle, out var luid);
                        CheckResult(ConvertInterfaceLuidToGuid(in luid, out var id));
                        CheckResult(ConvertInterfaceLuidToIndex(in luid, out var index));
                        if (Guid.TryParse(networkInterface.Id, out var observed) && observed == id)
                        {
                            log.Info(LogCategories.Wintun, $"'{device.Name}' is up (interface {index}, {id:B}).");
                            return new WintunAdapter(device.Name, id, index);
                        }
                    }
                    finally
                    {
                        // An opened handle only releases our reference. HEV owns the creating handle.
                        _close!(handle);
                    }
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
    }

    public bool IsUp(WintunAdapter adapter) => Find(adapter.InterfaceId)?.OperationalStatus == OperationalStatus.Up;

    public async Task RemoveAsync(WintunDevice device, CancellationToken cancellationToken)
    {
        if (device.DeviceId == Guid.Empty || device.Name != WintunDevice.NamePrefix + device.DeviceId.ToString("N")[..12])
        {
            throw new InvalidDataException("The recovery journal does not identify a MultiDnstt adapter.");
        }

        // HEV passes this GUID to Wintun as the software device's instance ID.
        // The IP interface may already be gone while its PnP device still exists as a phantom.
        var instanceId = $@"SWD\Wintun\{device.DeviceId:B}";
        if (!DeviceExists(instanceId))
        {
            return;
        }

        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        var result = await runner.RunAsync(pnputil, $"/remove-device \"{instanceId}\"", TimeSpan.FromSeconds(30),
            LogCategories.Wintun, cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DeviceExists(instanceId))
            {
                log.Info(LogCategories.Wintun, $"Removed Wintun device '{device.Name}' ({instanceId}).");
                return;
            }

            if (!result.Success)
            {
                break;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        throw new IOException($"Windows could not remove Wintun device '{device.Name}' ({instanceId}): " +
            $"PnPUtil exit code {result.ExitCode}. {result.Combined.Trim()}");
    }

    private static bool DeviceExists(string instanceId)
    {
        const uint includePhantoms = 1;
        const uint noSuchDeviceNode = 0x0D;
        return CM_Locate_DevNodeW(out _, instanceId, includePhantoms) switch
        {
            0 => true,
            noSuchDeviceNode => false,
            var error => throw new IOException($"Could not look up Wintun device '{instanceId}' (Configuration Manager error {error:#x})."),
        };
    }

    private static NetworkInterface? Find(Guid id) => NetworkInterface.GetAllNetworkInterfaces()
        .FirstOrDefault(n => Guid.TryParse(n.Id, out var observed) && observed == id);

    private static void CheckResult(uint error)
    {
        if (error != 0)
        {
            throw new Win32Exception((int)error, "Could not identify the Wintun network interface.");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate IntPtr OpenAdapter(string name);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ReadLuid(IntPtr adapter, out ulong luid);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void CloseAdapter(IntPtr adapter);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceLuidToGuid(in ulong luid, out Guid guid);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceLuidToIndex(in ulong luid, out uint index);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint deviceNode, string instanceId, uint flags);
}
