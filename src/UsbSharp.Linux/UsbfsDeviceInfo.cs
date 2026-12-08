using System.Globalization;

namespace UsbSharp.Linux;

// Sysfs snapshots have no open fd. A bus/address pair can be reused after unplug.
internal sealed record UsbfsDeviceInfo(string Node, string Topology, ushort Vendor, ushort Product)
{
    internal static IReadOnlyList<UsbfsDeviceInfo> Find(ushort vendor, ushort product,
        string sysfs = "/sys/bus/usb/devices", string nodes = "/dev/bus/usb")
    {
        var result = new List<UsbfsDeviceInfo>();
        // A missing USB bus (e.g. WSL before the first attach) is not a failed open.
        string[] directories;
        try { directories = Directory.GetDirectories(sysfs); }
        catch (DirectoryNotFoundException) { return result; }
        foreach (string directory in directories)
        {
            string topo = Path.GetFileName(directory);
            if (topo.Contains(':')) continue; // interface entry, not a device
            try
            {
                string Read(string attr) => File.ReadAllText(Path.Combine(directory, attr)).Trim();
                if (ushort.Parse(Read("idVendor"), NumberStyles.HexNumber, CultureInfo.InvariantCulture) != vendor ||
                    ushort.Parse(Read("idProduct"), NumberStyles.HexNumber, CultureInfo.InvariantCulture) != product) continue;
                static string Number(string s) => uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 999
                    ? n.ToString("D3", CultureInfo.InvariantCulture) : throw new InvalidDataException("Invalid USB bus or address");
                result.Add(new(Path.Combine(nodes, Number(Read("busnum")), Number(Read("devnum"))), topo, vendor, product));
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { /* unplugged */ }
        }
        return result;
    }
}
