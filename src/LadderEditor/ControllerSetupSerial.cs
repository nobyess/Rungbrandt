using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LadderEditor;

[SupportedOSPlatform("windows")]
internal static class ControllerSetupSerial
{
    public static Task<IPEndPoint> WaitForNetworkAsync(string port, IProgress<string>? progress, CancellationToken token) =>
        Task.Run(() => WaitForNetwork(port, progress, token), token);

    private static IPEndPoint WaitForNetwork(string port, IProgress<string>? progress, CancellationToken token)
    {
        using var handle = Open(port);
        var timeout = Stopwatch.StartNew();
        var nextRequest = TimeSpan.Zero;
        var command = "\nnetwork\n"u8.ToArray();
        var buffer = new byte[512];
        var line = new StringBuilder();
        IPEndPoint? waitingForTcp = null;
        byte? disconnectReason = null;

        while (timeout.Elapsed < TimeSpan.FromSeconds(90))
        {
            token.ThrowIfCancellationRequested();
            if (timeout.Elapsed >= nextRequest)
            {
                if (!WriteFile(handle, command, (uint)command.Length, out var written, IntPtr.Zero))
                    throw PortError("write to", port);
                if (written != command.Length) throw new IOException($"The write to {port} timed out.");
                nextRequest = timeout.Elapsed + TimeSpan.FromSeconds(1);
            }

            if (!ReadFile(handle, buffer, (uint)buffer.Length, out var count, IntPtr.Zero))
                throw PortError("read from", port);

            for (var index = 0; index < count; index++)
            {
                var octet = buffer[index];
                if (octet != '\n')
                {
                    if (line.Length < 512 && octet is >= 32 and <= 126) line.Append((char)octet);
                    continue;
                }

                var reply = line.ToString();
                line.Clear();
                if (reply.StartsWith("PLC_NETWORK ", StringComparison.Ordinal))
                {
                    if (ParseNetworkStatus(reply, out var ready) is not { } endpoint) continue;
                    if (ready)
                    {
                        progress?.Report($"The controller reports its TCP listener ready at {endpoint}.");
                        return endpoint;
                    }
                    if (!endpoint.Equals(waitingForTcp))
                    {
                        waitingForTcp = endpoint;
                        progress?.Report($"The board joined Wi-Fi at {endpoint.Address}. Waiting for TCP port {endpoint.Port}.");
                    }
                }
                else
                {
                    const string reasonMarker = "Wi-Fi disconnected (reason ";
                    var reasonOffset = reply.IndexOf(reasonMarker, StringComparison.Ordinal);
                    if (reasonOffset < 0) continue;
                    var reason = reply.AsSpan(reasonOffset + reasonMarker.Length);
                    var end = reason.IndexOf(')');
                    if (end > 0 && byte.TryParse(reason[..end], out var code) && code != disconnectReason)
                    {
                        disconnectReason = code;
                        progress?.Report($"The controller reported a Wi-Fi disconnect (reason {code}).");
                    }
                }
            }
        }

        if (waitingForTcp is not null)
            throw new TimeoutException($"Firmware was written and the board joined Wi-Fi at {waitingForTcp.Address}. The listener on TCP port {waitingForTcp.Port} did not start in time.");
        var reasonText = disconnectReason is null ? "" : $" Wi-Fi disconnect reason {disconnectReason}.";
        throw new TimeoutException($"Firmware was written, but the board did not report a Wi-Fi address.{reasonText} Check the 2.4 GHz network name, password and IPv4 settings.");
    }

    internal static IPEndPoint? ParseNetworkStatus(string reply, out bool ready)
    {
        ready = false;
        var parts = reply.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || parts[0] != "PLC_NETWORK" || parts[3] is not ("READY" or "WAITING_TCP") ||
            !IPAddress.TryParse(parts[1], out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.Equals(IPAddress.Any) || !ushort.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            return null;
        ready = parts[3] == "READY";
        return new IPEndPoint(address, port);
    }

    // Native USB can briefly disappear while the C3 or S3 restarts after upload.
    // Only retry the selected port. Callers verify the build before using it.
    internal static async Task<SafeFileHandle> OpenAfterFlashAsync(string port, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return Open(port, returnAvailableBytes: true); }
            catch (IOException error) when (clock.Elapsed < TimeSpan.FromSeconds(4) &&
                error.InnerException is Win32Exception { NativeErrorCode: 2 or 31 or 1167 })
            {
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
    }

    internal static SafeFileHandle Open(string port, bool returnAvailableBytes = false)
    {
        const uint readWrite = 0xC0000000;
        const uint openExisting = 3;
        var handle = CreateFile(@"\\.\" + port, readWrite, 0, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw PortError("open", port);
            var config = new DeviceControlBlock { Length = (uint)Marshal.SizeOf<DeviceControlBlock>() };
            if (!GetCommState(handle, ref config)) throw PortError("read the settings for", port);
            config.BaudRate = 115200;
            config.Flags = 1; // Binary, with hardware handshaking and DTR/RTS disabled.
            config.ByteSize = 8;
            config.Parity = 0;
            config.StopBits = 0;
            if (!SetCommState(handle, ref config)) throw PortError("configure", port);
            var timeouts = new CommTimeouts
            {
                ReadInterval = uint.MaxValue,
                ReadTotalMultiplier = returnAvailableBytes ? uint.MaxValue : 0,
                ReadTotalConstant = 100,
                WriteTotalConstant = 1000
            };
            if (!SetCommTimeouts(handle, ref timeouts)) throw PortError("set the timeouts for", port);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static IOException PortError(string operation, string port)
    {
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        return new IOException($"Could not {operation} {port}. {error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceControlBlock
    {
        public uint Length;
        public uint BaudRate;
        public uint Flags;
        public ushort Reserved;
        public ushort XonLimit;
        public ushort XoffLimit;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public byte Xon;
        public byte Xoff;
        public byte Error;
        public byte EndOfFile;
        public byte Event;
        public ushort Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadInterval;
        public uint ReadTotalMultiplier;
        public uint ReadTotalConstant;
        public uint WriteTotalMultiplier;
        public uint WriteTotalConstant;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCommState(SafeFileHandle handle, ref DeviceControlBlock config);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommState(SafeFileHandle handle, ref DeviceControlBlock config);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCommTimeouts(SafeFileHandle handle, ref CommTimeouts timeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ReadFile(SafeFileHandle handle, [Out] byte[] buffer, uint length, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, uint length, out uint written, IntPtr overlapped);
}
