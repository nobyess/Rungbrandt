using System.Diagnostics;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace RbpEsp32Bench;

internal sealed class Usb(SerialPort port, Action<string> log)
{
    private const string Ready = "RBP BENCH READY", Online = "RBP BENCH ONLINE ", Error = "RBP BENCH ERROR ";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private bool provisioned;

    public async Task RunAsync(bool preflight, int seconds, X509Certificate2 authority, X509Certificate2 server,
        X509Certificate2 first, X509Certificate2 second, X509Certificate2 unpaired, CancellationToken token)
    {
        byte[] ssid = preflight ? "usb-only"u8.ToArray() : ReadHidden("2.4 GHz Wi-Fi SSID", 1, 32, token);
        byte[] password = [], packet = [];
        try
        {
            password = preflight ? "test-only"u8.ToArray() : ReadHidden("WPA2 passphrase", 8, 63, token);
            port.Open();
            port.DiscardInBuffer();
            if (!WaitReady(4, token))
            {
                log("Resetting the DevKit. Press EN if the board does not reset automatically.");
                Reset();
                if (!WaitReady(12, token))
                    throw new InvalidDataException("No RBP BENCH READY signal. Check the port and bench firmware.");
            }
            packet = Pairing.Packet(ssid, password, authority, server, first, second, preflight);
            provisioned = true; // A partial transfer also needs a reset.
            port.Write(packet, 0, packet.Length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ssid);
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(packet);
        }

        string? ip = WaitSetup(preflight, token);
        if (ip == null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var test = new Exercise(log);
        var diagnostics = Task.Run(() => Listen(test, linked.Token));
        try
        {
            var exercise = test.RunAsync(ip, seconds, server, first, second, unpaired, linked.Token);
            if (await Task.WhenAny(diagnostics, exercise) == diagnostics)
                linked.Cancel();
            await exercise;
        }
        finally
        {
            linked.Cancel();
            await diagnostics;
        }
    }

    private static byte[] ReadHidden(string name, int min, int max, CancellationToken token)
    {
        // No shell arguments, immutable strings, or redirected streams contain credentials.
        Span<char> chars = stackalloc char[128];
        try
        {
            while (true)
            {
                Console.Write($"{name} (hidden, {min}-{max} bytes): ");
                int count = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Console.KeyAvailable) { Thread.Sleep(30); continue; }
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Enter) break;
                    if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
                    if (key.Key == ConsoleKey.Backspace && count > 0)
                    {
                        count--;
                        Console.Write("\b \b");
                    }
                    else if (!char.IsControl(key.KeyChar) && count < chars.Length)
                    {
                        chars[count++] = key.KeyChar;
                        Console.Write('*');
                    }
                }
                Console.WriteLine();
                int length = Utf8.GetByteCount(chars[..count]);
                if (length >= min && length <= max)
                {
                    var result = new byte[length];
                    Utf8.GetBytes(chars[..count], result);
                    return result;
                }
                Console.WriteLine("Outside the allowed byte length. Please try again.");
            }
        }
        finally { chars.Clear(); }
    }

    private readonly byte[] input = new byte[256];
    private int first, end;
    private readonly StatusReader status = new();

    private sealed class StatusReader
    {
        private readonly byte[] buffer = new byte[128];
        private int count;
        private string? previous;

        public void Clear() { count = 0; previous = null; }
        public string? Push(byte b)
        {
            if (b != '\n')
            {
                if (count < buffer.Length) buffer[count++] = b;
                return null;
            }
            int length = count;
            count = 0;
            if (length == buffer.Length) return null;
            string line = Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\r');
            if (line == previous || !PublicStatus(line)) return null;
            return previous = line;
        }
    }

    private string? Receive()
    {
        // Consume each byte once, including split lines across read timeouts.
        // Repeated USB banners must never flood the console or starve TLS events.
        if (first == end)
        {
            try { end = port.Read(input, 0, input.Length); }
            catch (TimeoutException) { return null; }
            first = 0;
        }
        while (first < end)
        {
            if (status.Push(input[first++]) is not { } line) continue;
            if (line != Ready) log(line);
            return line;
        }
        return null;
    }

    // Boot noise, arbitrary firmware output and Wi-Fi library messages stay out of the log.
    private static bool PublicStatus(string line) => Regex.IsMatch(line,
        @"\ARBP BENCH (READY|PREFLIGHT OK|REJECT PIN|JOINING|ONLINE [0-9.]{7,15}|" +
        @"ERROR (SETUP( [A-Z0-9+-][A-Z0-9 +\-]{0,39})?|WIFI|SOCKET|TASK|EXPIRED)|TLS -?[0-9]{1,10}|" +
        @"STATS frames=[0-9]{1,10} heap=[0-9]{1,10} low=[0-9]{1,10}( stack=[0-9]{1,10})?)\z");

    public static void SelfTest()
    {
        string[] valid = ["PREFLIGHT OK", "REJECT PIN", "ERROR SETUP", "ERROR SETUP CERT -12345", "ERROR SETUP USB",
            "ERROR SETUP CLOCK", "STATS frames=1 heap=2 low=3", "STATS frames=1 heap=2 low=3 stack=4"];
        string[] invalid = ["ERROR SETUP " + new string('A', 41), "ERROR SETUP CERT: details",
            "ERROR SETUP DATA=SECRET", "PREFLIGHT OK extra", "STATS frames=1 heap=2 low=3 stack=other"];
        if (!valid.All(s => PublicStatus("RBP BENCH " + s)) || invalid.Any(s => PublicStatus("RBP BENCH " + s)))
            throw new InvalidDataException("USB status filter self-test failed.");
        var reader = new StatusReader();
        var bytes = Encoding.ASCII.GetBytes("ignored\nRBP BENCH JOINING\r\nRBP BENCH JOINING\r\nRBP BENCH REJECT PIN\n");
        var events = bytes.Select(reader.Push).OfType<string>().ToArray();
        if (!events.SequenceEqual(["RBP BENCH JOINING", "RBP BENCH REJECT PIN"]))
            throw new InvalidDataException("USB diagnostic stream self-test failed.");
    }

    private bool WaitReady(int seconds, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed.TotalSeconds < seconds)
        {
            token.ThrowIfCancellationRequested();
            if (Receive() == Ready)
            {
                log(Ready);
                return true;
            }
        }
        return false;
    }

    private string? WaitSetup(bool preflight, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed.TotalSeconds < 45)
        {
            token.ThrowIfCancellationRequested();
            var line = Receive();
            if (line == null) continue;
            if (line.StartsWith(Error)) throw new InvalidDataException("The board reported a setup error.");
            if (preflight)
            {
                if (line == "RBP BENCH PREFLIGHT OK") return null;
                if (line == "RBP BENCH JOINING" || line.StartsWith(Online))
                    throw new InvalidDataException("Unexpected Wi-Fi startup during USB preflight.");
                continue;
            }
            if (line.StartsWith(Online) && IPAddress.TryParse(line[Online.Length..], out var ip) &&
                ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) &&
                ip.ToString() == line[Online.Length..]) return ip.ToString();
        }
        throw new InvalidDataException(preflight ? "Timed out waiting for USB preflight." :
            "Timed out waiting for Wi-Fi. Check the network and passphrase.");
    }

    private void Listen(Exercise test, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var line = Receive();
            if (line == "RBP BENCH REJECT PIN") test.ReportPinRejection();
            if (line == Ready || line?.StartsWith(Error) == true)
                throw new InvalidDataException("The board reset or reported an error during monitoring.");
        }
    }

    public void Teardown()
    {
        if (!provisioned) return;
        log("Resetting the board to clear the temporary network settings.");
        try
        {
            Reset();
            if (WaitReady(6, CancellationToken.None)) return;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        throw new InvalidDataException("Reset unconfirmed. Press EN or unplug the board to clear the session.");
    }

    private void Reset()
    {
        port.DtrEnable = false;
        port.RtsEnable = true;
        Thread.Sleep(120);
        port.RtsEnable = false;
        port.DiscardInBuffer();
        first = end = 0;
        status.Clear();
    }
}
