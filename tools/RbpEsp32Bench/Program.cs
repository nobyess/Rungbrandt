using System.IO.Ports;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using RbpEsp32Bench;

bool selfTest = args is ["--self-test"];
string? portName = null, logFile = null;
int seconds = 60;
bool bench = false, preflight = false;
if (!selfTest)
{
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--port" when i + 1 < args.Length: portName = args[++i]; break;
            case "--log" when i + 1 < args.Length: logFile = args[++i]; break;
            case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], out seconds): i++; break;
            case "--tls12-bench": bench = true; break;
            case "--preflight": preflight = true; break;
            default: return Usage();
        }
    }
    if (!bench || string.IsNullOrWhiteSpace(portName) || seconds is < 10 or > 3000 ||
        (!preflight && Console.IsInputRedirected))
        return Usage();
}

using var log = logFile == null ? null : new StreamWriter(logFile, append: true, Encoding.UTF8) { AutoFlush = true };
var sync = new object();
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

try
{
    if (preflight) Log($"USB preflight on {portName}. Testing certificate setup without joining Wi-Fi.");
    else if (!selfTest)
    {
        Log($"Read-only RBP Traffic Light bench on {portName}. TLS 1.2 is enabled for this test only.");
        Log("Enter credentials locally. Use a 2.4 GHz WPA2 network reachable from this PC. Esc or Ctrl+C cancels.");
    }
    while (true)
    {
        try
        {
            await AttemptAsync(cancel.Token);
            Log(selfTest ? "PASS certificate, packet, USB diagnostics and light validation self-tests." :
                preflight ? "PASS USB preflight and board reset." :
                "PASS pairing checks, two concurrent watches, reconnect and board reset.");
            return 0;
        }
        catch (OperationCanceledException) { Log("Canceled."); return 130; }
        catch (Exception ex)
        {
            Log("FAIL " + (ex switch
            {
                InvalidDataException => ex.Message,
                AuthenticationException => $"TLS authentication failed ({ex.InnerException?.GetType().Name ?? "certificate"}).",
                SocketException socket => $"Network error {socket.SocketErrorCode}. Check client isolation and routing.",
                UnauthorizedAccessException => "Port unavailable. Close any other serial monitors.",
                TimeoutException => preflight ? "USB timeout." : "I/O timeout. Check the USB connection and Wi-Fi.",
                _ => $"{ex.GetType().Name} (0x{ex.HResult:X8})."
            }));
            if (selfTest || preflight || cancel.IsCancellationRequested) return 1;
            Console.WriteLine("Press Enter to retry with fresh credentials or any other key to exit.");
            while (!Console.KeyAvailable && !cancel.IsCancellationRequested) Thread.Sleep(50);
            if (cancel.IsCancellationRequested || Console.ReadKey(true).Key != ConsoleKey.Enter) return 1;
        }
    }
}
finally
{
    if (!selfTest && !preflight && !cancel.IsCancellationRequested) await Task.Delay(5000);
}

async Task AttemptAsync(CancellationToken token)
{
    using var authority = Pairing.Authority();
    using var server = Pairing.Issue(authority, "rbp-bench.local", server: true);
    using var first = Pairing.Issue(authority, "Client A");
    using var second = Pairing.Issue(authority, "Client B");
    using var unpaired = Pairing.Issue(authority, "Unpaired client");
    Pairing.SelfTest(authority, server, first, second, unpaired);
    if (selfTest) { Usb.SelfTest(); Exercise.SelfTest(); return; }

    using var port = new SerialPort(portName!, 115200) { ReadTimeout = 250, WriteTimeout = 3000 };
    var usb = new Usb(port, Log);
    try { await usb.RunAsync(preflight, seconds, authority, server, first, second, unpaired, token); }
    finally { usb.Teardown(); }
}

void Log(string message)
{
    lock (sync)
    {
        string line = $"{DateTimeOffset.Now:HH:mm:ss} {message}";
        Console.WriteLine(line);
        log?.WriteLine(line);
    }
}

static int Usage()
{
    Console.Error.WriteLine("RbpEsp32Bench --port COM3 --tls12-bench [--log file] [--preflight | --seconds 60] | --self-test");
    return 2;
}
