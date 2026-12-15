using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LadderEditor.Core;
using Microsoft.Win32.SafeHandles;

namespace LadderEditor;

internal static class NativeNetworkProvisioning
{
    // LN transfers settings after the LP identity handshake on USB.
    private const byte SetupMarker = 0x4e;
    private const byte SetupVersion = 1;
    private static readonly TimeSpan IdentifyTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan IdentifyAttempt = TimeSpan.FromMilliseconds(650);
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(30);

    public static Task<IPEndPoint?> ConfigureAsync(string port, string expectedBuildId, ControllerNetworkSettings settings,
        string? password, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        Func<Task>? checkpoint = null, RbpPairing? pairing = null, int plainPort = 0)
    {
        port = CheckTarget(port, expectedBuildId);
        if (plainPort != 0 && (pairing is null || plainPort == settings.TcpPort || plainPort is < 1 or > ushort.MaxValue))
            throw new ArgumentException("Choose separate ports for Secure TCP and Standard TCP.", nameof(plainPort));
        if (settings.AddressMode is not (ControllerAddressMode.Dhcp or ControllerAddressMode.Manual))
            throw new ArgumentException("Choose DHCP or Manual IPv4 address assignment.", nameof(settings));
        if (settings.ValidationError(password) is { } error) throw new ArgumentException(error, nameof(settings));
        return Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("USB Wi-Fi provisioning requires Windows.");
            return ConfigureOnUsbAsync(port, expectedBuildId, settings, password!, progress, cancellationToken, checkpoint,
                pairing, plainPort);
        }, cancellationToken);
    }

    private static string CheckTarget(string port, string expectedBuildId)
    {
        port = port.Trim();
        if (!port.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            !ushort.TryParse(port.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
            throw new ArgumentException("Choose the ESP32's USB COM port first.", nameof(port));
        if (expectedBuildId.Length != 64 || !expectedBuildId.All(Uri.IsHexDigit))
            throw new ArgumentException("Build and flash the selected ESP32 program before USB setup.", nameof(expectedBuildId));
        return $"COM{number}";
    }

    internal static Task PairAsync(string port, string expectedBuildId, RbpPairing? pairing, int plainPort,
        CancellationToken token)
    {
        port = CheckTarget(port, expectedBuildId);
        return Task.Run(async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Pairing over USB requires Windows.");
            using var handle = await ControllerSetupSerial.OpenAfterFlashAsync(port, token).ConfigureAwait(false);
            var serial = new UsbSetupPort(port, handle);
            VerifyBuild(serial, expectedBuildId, token);
            SendPairing(serial, pairing, plainPort, token);
        }, token);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<IPEndPoint?> ConfigureOnUsbAsync(string port, string expectedBuildId, ControllerNetworkSettings settings,
        string password, IProgress<string>? progress, CancellationToken token, Func<Task>? checkpoint,
        RbpPairing? pairing, int plainPort)
    {
        if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var handle = await ControllerSetupSerial.OpenAfterFlashAsync(port, token).ConfigureAwait(false);
        var serial = new UsbSetupPort(port, handle);
        progress?.Report($"Verifying the flashed ESP32 on {port}…");
        VerifyBuild(serial, expectedBuildId, token);

        if (pairing is not null)
        {
            if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
            progress?.Report("Pairing this PC with the controller over USB…");
            SendPairing(serial, pairing, plainPort, token);
            progress?.Report("The ESP32 saved the Secure TCP pairing.");
        }

        if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
        progress?.Report("Sending Wi-Fi settings over USB…");
        var frame = CreateSetupFrame(settings, password);
        try { serial.Send(frame, token); }
        finally { CryptographicOperations.ZeroMemory(frame); }
        var clock = Stopwatch.StartNew();
        while (serial.ReadLine(clock, SaveTimeout, token) is { } reply)
        {
            if (reply == "PLC_PROVISION READY")
            {
                progress?.Report("The ESP32 saved its Wi-Fi settings.");
                if (checkpoint is not null) await checkpoint().ConfigureAwait(false);
                progress?.Report("Waiting for the ESP32 network listener…");
                return WaitForNetwork(serial, settings, progress, token);
            }
            if (reply == "PLC_PROVISION ERROR")
                throw new IOException("The ESP32 did not accept or save the Wi-Fi settings.");
        }
        throw new TimeoutException("The ESP32 did not confirm that it saved the Wi-Fi settings. Retry setup over USB.");
    }

    // LN v2 chunks fit the same fixed USB receive buffer as the Wi-Fi setup frame.
    // The last acknowledgement confirms persistence. Never retry a partial transfer.
    private const int PairChunkSize = 110;

    [SupportedOSPlatform("windows")]
    private static void SendPairing(UsbSetupPort serial, RbpPairing? pairing, int plainPort, CancellationToken token)
    {
        byte[] packet;
        try { packet = RbpPairing.Packet(pairing, plainPort); }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("The local pairing key is unavailable. Pair again over USB.", error);
        }
        try
        {
            for (int offset = 0; offset < packet.Length; offset += PairChunkSize)
            {
                var frame = PairingFrame(packet, offset);
                try { serial.Send(frame, token); }
                finally { CryptographicOperations.ZeroMemory(frame); }
                var clock = Stopwatch.StartNew();
                while (true)
                {
                    var reply = serial.ReadLine(clock, SaveTimeout, token);
                    if (reply == "PLC_PROVISION READY") break;
                    if (reply == "PLC_PROVISION ERROR")
                        throw new IOException("The ESP32 rejected the pairing transfer. Check the firmware and USB port.");
                    if (reply is null)
                        throw new TimeoutException("USB pairing was not confirmed. Check the controller before trying again.");
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(packet); }
        pairing?.ConfirmTransfer();
    }

    internal static byte[] PairingFrame(ReadOnlySpan<byte> packet, int offset)
    {
        if (offset < 0 || offset >= packet.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        var length = Math.Min(PairChunkSize, packet.Length - offset);
        var frame = new byte[length + 10];
        frame[0] = UsbSetupProtocol.SyncFirst;
        frame[1] = SetupMarker;
        frame[2] = (byte)(length + 7);
        frame[3] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), checked((ushort)packet.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), (ushort)offset);
        packet.Slice(offset, length).CopyTo(frame.AsSpan(8));
        ushort crc = 0xffff;
        foreach (var value in frame.AsSpan(3, length + 5))
        {
            crc ^= (ushort)(value << 8);
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021));
        }
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(length + 8), crc);
        return frame;
    }

    private static byte[] CreateSetupFrame(ControllerNetworkSettings settings, string password)
    {
        var manual = settings.AddressMode == ControllerAddressMode.Manual;
        var ssidLength = Encoding.UTF8.GetByteCount(settings.WifiSsid);
        var length = 6 + (manual ? 16 : 0) + ssidLength + password.Length;
        var frame = new byte[length + 3];
        frame[0] = UsbSetupProtocol.SyncFirst;
        frame[1] = SetupMarker;
        frame[2] = checked((byte)length);
        frame[3] = SetupVersion;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), checked((ushort)settings.TcpPort));
        frame[6] = manual ? (byte)1 : (byte)0;
        var offset = 7;
        if (manual)
        {
            IPAddress[] addresses =
            [
                IPAddress.Parse(settings.IpAddress!),
                string.IsNullOrWhiteSpace(settings.Gateway) ? IPAddress.Any : IPAddress.Parse(settings.Gateway),
                IPAddress.Parse(settings.SubnetMask!),
                string.IsNullOrWhiteSpace(settings.Dns) ? IPAddress.Any : IPAddress.Parse(settings.Dns)
            ];
            foreach (var address in addresses)
            {
                if (!address.TryWriteBytes(frame.AsSpan(offset, 4), out var count) || count != 4)
                    throw new InvalidDataException("Wi-Fi configuration requires IPv4 addresses.");
                offset += 4;
            }
        }
        frame[offset++] = checked((byte)ssidLength);
        frame[offset++] = checked((byte)password.Length);
        offset += Encoding.UTF8.GetBytes(settings.WifiSsid, frame.AsSpan(offset));
        Encoding.ASCII.GetBytes(password, frame.AsSpan(offset));
        return frame;
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyBuild(UsbSetupPort serial, string expectedBuildId, CancellationToken token)
    {
        var sequence = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue + 1);
        var frame = UsbSetupCodec.Identify(sequence);

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < IdentifyTimeout)
        {
            serial.Send(frame, token);
            var deadline = clock.Elapsed + IdentifyAttempt;
            while (serial.ReadFrame(clock, deadline, token) is { } payload)
                if (VerifyIdentity(payload, sequence, expectedBuildId)) return;
        }
        token.ThrowIfCancellationRequested();
        throw new TimeoutException("The flashed ESP32 did not identify itself on USB. Check the COM port and the selected build.");
    }

    internal static bool VerifyIdentity(ReadOnlyMemory<byte> payload, ushort sequence, string expectedBuildId)
    {
        if (UsbSetupCodec.ReadBuildId(payload, sequence) is not { } buildId) return false;
        if (!buildId.Equals(expectedBuildId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The USB controller is running a different build. Flash the selected ESP32 program before provisioning.");
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static IPEndPoint? WaitForNetwork(UsbSetupPort serial, ControllerNetworkSettings settings,
        IProgress<string>? progress, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var query = "\nnetwork\n"u8.ToArray();
        while (clock.Elapsed < NetworkTimeout)
        {
            serial.Send(query, token);
            var deadline = clock.Elapsed + TimeSpan.FromSeconds(1);
            while (serial.ReadLine(clock, deadline, token) is { } reply)
            {
                if (ControllerSetupSerial.ParseNetworkStatus(reply, out var ready) is not { } endpoint || !ready) continue;
                if (endpoint.Port != settings.TcpPort)
                    throw new IOException($"The ESP32 saved its Wi-Fi settings but reported TCP port {endpoint.Port} instead of {settings.TcpPort}.");
                if (settings.AddressMode == ControllerAddressMode.Manual && endpoint.Address.ToString() != settings.IpAddress)
                    throw new IOException($"The ESP32 saved its Wi-Fi settings but reported {endpoint.Address} instead of the configured IPv4 address.");
                progress?.Report($"The ESP32 reports its TCP listener ready at {endpoint}.");
                return endpoint;
            }
        }
        token.ThrowIfCancellationRequested();
        progress?.Report("Wi-Fi settings were saved. The ESP32 has not reported a network listener yet.");
        return null;
    }

    [SupportedOSPlatform("windows")]
    private sealed class UsbSetupPort(string port, SafeFileHandle handle)
    {
        private readonly byte[] _buffer = new byte[256];
        private readonly UsbSetupCodec.FrameReader _frames = new();
        private int _offset;
        private uint _count;
        private readonly StringBuilder _line = new();
        private bool _dropLine;

        public void Send(byte[] frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!ControllerSetupSerial.WriteFile(handle, frame, (uint)frame.Length, out var written, IntPtr.Zero))
                throw ControllerSetupSerial.PortError("write to", port);
            if (written != frame.Length) throw new IOException($"The USB write to {port} timed out.");
        }

        public ReadOnlyMemory<byte>? ReadFrame(Stopwatch clock, TimeSpan deadline, CancellationToken token)
        {
            _frames.Reset();
            while (ReadByte(clock, deadline, token) is var value && value >= 0)
                if (_frames.Push((byte)value) is { } payload) return payload;
            return null;
        }

        public string? ReadLine(Stopwatch clock, TimeSpan deadline, CancellationToken token)
        {
            while (ReadByte(clock, deadline, token) is var value && value >= 0)
            {
                if (value == '\n')
                {
                    var line = _dropLine ? "" : _line.ToString();
                    _line.Clear();
                    _dropLine = false;
                    return line;
                }
                if (!_dropLine && value is >= 32 and <= 126)
                {
                    if (_line.Length < 128) _line.Append((char)value);
                    else _dropLine = true;
                }
            }
            return null;
        }

        private int ReadByte(Stopwatch clock, TimeSpan deadline, CancellationToken token)
        {
            while (clock.Elapsed < deadline)
            {
                token.ThrowIfCancellationRequested();
                if (_offset < _count) return _buffer[_offset++];
                if (!ControllerSetupSerial.ReadFile(handle, _buffer, (uint)_buffer.Length, out _count, IntPtr.Zero))
                    throw ControllerSetupSerial.PortError("read from", port);
                _offset = 0;
            }
            return -1;
        }
    }
}
