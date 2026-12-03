using System.Runtime.InteropServices;
using System.Text;

namespace FlowLedger.Infrastructure.Windows.Monitoring;

internal static class ProcessImagePath
{
    private const string DevicePrefix = @"\Device\HarddiskVolume";
    private static readonly Lazy<Dictionary<string, string>> DeviceMap = new(BuildDeviceMap);

    public static string? Normalize(string? imagePath, Func<string, string?>? deviceResolver = null)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) { return null; }
        var path = imagePath.Replace('/', '\\');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) { path = path[4..]; }

        if (path.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var slash = path.IndexOf('\\', DevicePrefix.Length);
            var device = slash >= 0 ? path[..slash] : path;
            var resolver = deviceResolver ?? ResolveDevice;
            var drive = resolver(device);
            if (!string.IsNullOrWhiteSpace(drive))
            {
                return drive.TrimEnd('\\') + path[device.Length..];
            }
        }

        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windows))
            {
                return Path.Combine(windows, path[@"\SystemRoot\".Length..]);
            }
        }

        return path;
    }

    private static string? ResolveDevice(string device)
    {
        try { return DeviceMap.Value.GetValueOrDefault(device); }
        catch { return null; }
    }

    private static Dictionary<string, string> BuildDeviceMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var drive = 'A'; drive <= 'Z'; drive++)
            {
                var name = $"{drive}:";
                var target = new StringBuilder(1024);
                if (QueryDosDevice(name, target, (uint)target.Capacity) > 0)
                {
                    map[target.ToString()] = name;
                }
            }
        }
        catch { }
        return map;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);
}
