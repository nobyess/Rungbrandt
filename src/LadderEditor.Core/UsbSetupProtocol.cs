namespace LadderEditor.Core;

// Local USB identity check before ESP32 Wi-Fi setup or pairing.
// No monitoring or controller commands are accepted on this exchange.
public static class UsbSetupProtocol
{
    public const byte SyncFirst = 0x4c;
    public const byte SyncSecond = 0x50;
    public const int MaximumFrame = 128;
    public const int Version = 7;
    public const int Identify = 0;
}
