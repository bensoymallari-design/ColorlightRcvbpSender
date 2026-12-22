using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace ColorlightRcvbpSender.Core;

public sealed class TransportException : Exception
{
    public TransportException(string message) : base(message) { }
    public TransportException(string message, Exception inner) : base(message, inner) { }
}

public sealed record InterfaceInfo(string Name, string Label, bool Up, bool Wired)
{
    public override string ToString() => Label;
}

public interface IFrameLink : IDisposable
{
    void Send(byte[] frame);
    byte[]? Receive(TimeSpan timeout);
}

public static class FrameTransport
{
    public static string PrivilegeHint()
    {
        if (OperatingSystem.IsWindows())
            return "Windows needs Npcap from https://npcap.com with WinPcap compatibility enabled. Start this app as Administrator.";
        if (OperatingSystem.IsLinux())
            return "Linux needs permission to send raw Ethernet frames. Start the app with sudo.";
        if (OperatingSystem.IsMacOS())
            return "macOS needs access to /dev/bpf. Start the app with sudo.";
        return "This operating system cannot open a raw Ethernet socket.";
    }

    public static IReadOnlyList<InterfaceInfo> ListInterfaces()
    {
        if (OperatingSystem.IsWindows())
        {
            var pcapDevices = ListWindowsPcapDevices();
            if (pcapDevices.Count > 0)
                return pcapDevices;
        }

        var found = new List<InterfaceInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || IsIgnoredAdapter(nic.Name) || IsIgnoredAdapter(nic.Description))
                continue;
            if (nic.Name.StartsWith("docker", StringComparison.OrdinalIgnoreCase) ||
                nic.Name.StartsWith("veth", StringComparison.OrdinalIgnoreCase) ||
                nic.Name.StartsWith("br-", StringComparison.OrdinalIgnoreCase))
                continue;

            var name = OperatingSystem.IsWindows()
                ? (nic.Id.StartsWith("\\Device\\NPF_", StringComparison.OrdinalIgnoreCase) ? nic.Id : "\\Device\\NPF_" + nic.Id)
                : nic.Name;
            var wired = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.FastEthernetT
                or NetworkInterfaceType.FastEthernetFx;
            var up = nic.OperationalStatus == OperationalStatus.Up;
            var speed = nic.Speed is > 0 and < 100_000_000_000 ? $" · {nic.Speed / 1_000_000} Mb/s" : "";
            found.Add(new InterfaceInfo(name, $"{nic.Name} · {(wired ? "Ethernet" : nic.NetworkInterfaceType.ToString())} · {(up ? "up" : "down")}{speed}", up, wired));
        }

        return found.OrderByDescending(item => item.Wired).ThenByDescending(item => item.Up).ThenBy(item => item.Label).ToList();
    }

    public static bool IsIgnoredAdapter(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string[] markers =
        [
            "QoS Packet Scheduler", "WFP ", "LightWeight Filter", "Lightweight Filter",
            "Native WiFi Filter", "WAN Miniport", "Bluetooth", "Wi-Fi Direct",
            "Hosted Network", "Kernel Debug", "Virtual Adapter", "Loopback"
        ];
        if (text.StartsWith("Local Area Connection*", StringComparison.OrdinalIgnoreCase))
            return true;
        return markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static IFrameLink Open(string iface)
    {
        if (OperatingSystem.IsLinux())
            return new LinuxLink(iface);
        if (OperatingSystem.IsWindows())
            return new WindowsLink(iface);
        if (OperatingSystem.IsMacOS())
            return new MacLink(iface);
        throw new TransportException(PrivilegeHint());
    }

    private static IReadOnlyList<InterfaceInfo> ListWindowsPcapDevices()
    {
        var found = new List<InterfaceInfo>();
        try
        {
            var errbuf = new byte[256];
            if (Npcap.pcap_findalldevs(out var head, errbuf) != 0 || head == IntPtr.Zero)
                return found;
            try
            {
                var adapters = NetworkInterface.GetAllNetworkInterfaces();
                var ptr = head;
                while (ptr != IntPtr.Zero)
                {
                    var item = Marshal.PtrToStructure<PcapIf>(ptr);
                    var device = Marshal.PtrToStringAnsi(item.Name) ?? "";
                    var description = Marshal.PtrToStringAnsi(item.Description) ?? device;
                    ptr = item.Next;
                    if (string.IsNullOrWhiteSpace(device) || (item.Flags & 1) != 0)
                        continue;
                    if (IsIgnoredAdapter(description) || IsIgnoredAdapter(device))
                        continue;
                    var nic = MatchAdapter(adapters, device);
                    var up = nic?.OperationalStatus == OperationalStatus.Up;
                    var friendly = nic?.Name ?? description;
                    var speed = nic is not null && nic.Speed is > 0 and < 100_000_000_000 ? $" · {nic.Speed / 1_000_000} Mb/s" : "";
                    found.Add(new InterfaceInfo(device, $"{friendly} · {(up ? "up" : "down")}{speed}", up, true));
                }
            }
            finally
            {
                Npcap.pcap_freealldevs(head);
            }
        }
        catch (DllNotFoundException)
        {
            return [];
        }

        return found.OrderByDescending(item => item.Up).ThenBy(item => item.Label).ToList();
    }

    private static NetworkInterface? MatchAdapter(NetworkInterface[] adapters, string device)
    {
        var guidStart = device.LastIndexOf('{');
        var guid = guidStart >= 0 ? device[guidStart..] : device;
        return adapters.FirstOrDefault(nic =>
            guid.Equals(nic.Id, StringComparison.OrdinalIgnoreCase) ||
            device.Contains(nic.Id, StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed class LinuxLink : IFrameLink
{
    private readonly int _fd;

    public LinuxLink(string iface)
    {
        _fd = Libc.socket(Libc.AfPacket, Libc.SockRaw, Libc.Htons(Libc.EthPAll));
        if (_fd < 0)
            throw new TransportException(FrameTransport.PrivilegeHint());

        var index = Libc.if_nametoindex(iface);
        if (index == 0)
        {
            Dispose();
            throw new TransportException($"Could not find Ethernet port {iface}.");
        }

        var address = new SockAddrLl
        {
            Family = Libc.AfPacket,
            Protocol = Libc.Htons(Libc.EthPAll),
            IfIndex = (int)index
        };
        if (Libc.bind(_fd, ref address, Marshal.SizeOf<SockAddrLl>()) < 0)
        {
            Dispose();
            throw new TransportException($"Could not open {iface}. {FrameTransport.PrivilegeHint()}");
        }
    }

    public void Send(byte[] frame)
    {
        if (Libc.send(_fd, frame, frame.Length, 0) < 0)
            throw new TransportException("Failed to send an Ethernet frame.");
    }

    public byte[]? Receive(TimeSpan timeout)
    {
        var poll = new PollFd { Fd = _fd, Events = Libc.PollIn };
        if (Libc.poll(ref poll, 1, (int)Math.Max(1, timeout.TotalMilliseconds)) <= 0)
            return null;
        var buffer = new byte[2048];
        var read = Libc.recv(_fd, buffer, buffer.Length, 0);
        if (read <= 0)
            return null;
        return buffer[..(int)read];
    }

    public void Dispose()
    {
        if (_fd >= 0)
            Libc.close(_fd);
    }
}

internal sealed class WindowsLink : IFrameLink
{
    private readonly IntPtr _handle;

    public WindowsLink(string iface)
    {
        try
        {
            var error = new byte[256];
            _handle = Npcap.pcap_open_live(iface, 2048, 1, 50, error);
            if (_handle == IntPtr.Zero)
            {
                var detail = System.Text.Encoding.ASCII.GetString(error).TrimEnd('\0');
                throw new TransportException($"Could not open the Ethernet port. {detail} {FrameTransport.PrivilegeHint()}");
            }
        }
        catch (DllNotFoundException ex)
        {
            throw new TransportException(FrameTransport.PrivilegeHint(), ex);
        }
    }

    public void Send(byte[] frame)
    {
        if (Npcap.pcap_sendpacket(_handle, frame, frame.Length) != 0)
            throw new TransportException("Npcap failed to send a frame.");
    }

    public byte[]? Receive(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var result = Npcap.pcap_next_ex(_handle, out var header, out var data);
            if (result == 1 && header != IntPtr.Zero && data != IntPtr.Zero)
            {
                var capture = Marshal.PtrToStructure<PcapPkthdr>(header);
                if (capture.CapLen is < 14 or > 2048)
                    continue;
                var frame = new byte[capture.CapLen];
                Marshal.Copy(data, frame, 0, frame.Length);
                return frame;
            }
            if (result < 0)
                return null;
            Thread.Sleep(5);
        }
        return null;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
            Npcap.pcap_close(_handle);
    }
}

internal sealed class MacLink : IFrameLink
{
    private const uint BiocSetIf = 0x8020426C;
    private const uint BiocHdrCmplt = 0x80044275;
    private const uint BiocImmediate = 0x80044270;
    private readonly int _fd;

    public MacLink(string iface)
    {
        var fd = -1;
        for (var i = 0; i < 256; i++)
        {
            fd = Libc.open($"/dev/bpf{i}", Libc.ORdwr);
            if (fd >= 0)
                break;
        }
        if (fd < 0)
            throw new TransportException(FrameTransport.PrivilegeHint());
        _fd = fd;

        var ifreq = new byte[32];
        var name = System.Text.Encoding.ASCII.GetBytes(iface);
        Array.Copy(name, ifreq, Math.Min(15, name.Length));
        if (Libc.ioctlPtr(_fd, BiocSetIf, ifreq) < 0)
        {
            Dispose();
            throw new TransportException($"Could not bind BPF to {iface}.");
        }
        var one = 1;
        Libc.ioctlInt(_fd, BiocHdrCmplt, ref one);
        Libc.ioctlInt(_fd, BiocImmediate, ref one);
    }

    public void Send(byte[] frame)
    {
        if (Libc.write(_fd, frame, frame.Length) < 0)
            throw new TransportException("Failed to send an Ethernet frame.");
    }

    public byte[]? Receive(TimeSpan timeout)
    {
        var poll = new PollFd { Fd = _fd, Events = Libc.PollIn };
        if (Libc.poll(ref poll, 1, (int)Math.Max(1, timeout.TotalMilliseconds)) <= 0)
            return null;
        var blob = new byte[4096];
        var read = Libc.read(_fd, blob, blob.Length);
        if (read < 18)
            return null;
        var caplen = BitConverter.ToInt32(blob, 8);
        var hdrlen = BitConverter.ToUInt16(blob, 16);
        if (hdrlen + caplen > read)
            return null;
        return blob.AsSpan(hdrlen, caplen).ToArray();
    }

    public void Dispose()
    {
        if (_fd >= 0)
            Libc.close(_fd);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct SockAddrLl
{
    public ushort Family;
    public ushort Protocol;
    public int IfIndex;
    public ushort Hatype;
    public byte PktType;
    public byte Halen;
    public ulong Addr;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PollFd
{
    public int Fd;
    public short Events;
    public short Revents;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TimeVal
{
    public int Seconds;
    public int Microseconds;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PcapPkthdr
{
    public TimeVal Timestamp;
    public uint CapLen;
    public uint Len;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PcapIf
{
    public IntPtr Next;
    public IntPtr Name;
    public IntPtr Description;
    public IntPtr Addresses;
    public uint Flags;
}

internal static class Libc
{
    public const int AfPacket = 17;
    public const int SockRaw = 3;
    public const int EthPAll = 0x0003;
    public const short PollIn = 0x0001;
    public const int ORdwr = 2;

    public static ushort Htons(int value) => (ushort)(((value & 0xFF) << 8) | ((value >> 8) & 0xFF));

    [DllImport("libc", SetLastError = true)]
    public static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    public static extern uint if_nametoindex(string name);

    [DllImport("libc", SetLastError = true)]
    public static extern int bind(int sockfd, ref SockAddrLl addr, int addrlen);

    [DllImport("libc", SetLastError = true)]
    public static extern nint send(int sockfd, byte[] buf, int len, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern nint recv(int sockfd, byte[] buf, int len, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern int poll(ref PollFd fds, uint nfds, int timeout);

    [DllImport("libc", SetLastError = true)]
    public static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    public static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern nint read(int fd, byte[] buf, int count);

    [DllImport("libc", SetLastError = true)]
    public static extern nint write(int fd, byte[] buf, int count);

    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int ioctlPtr(int fd, uint request, byte[] arg);

    [DllImport("libc", SetLastError = true, EntryPoint = "ioctl")]
    public static extern int ioctlInt(int fd, uint request, ref int arg);
}

internal static class Npcap
{
    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern IntPtr pcap_open_live(string device, int snaplen, int promisc, int toMs, byte[] errbuf);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int pcap_sendpacket(IntPtr handle, byte[] buf, int size);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int pcap_next_ex(IntPtr handle, out IntPtr header, out IntPtr data);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void pcap_close(IntPtr handle);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int pcap_findalldevs(out IntPtr alldevs, byte[] errbuf);

    [DllImport("wpcap.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void pcap_freealldevs(IntPtr alldevs);
}
