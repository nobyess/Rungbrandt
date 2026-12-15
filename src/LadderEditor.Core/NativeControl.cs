namespace LadderEditor.Core;

// These operation and result codes belong to the compiled ladder runtime.
// RBP uses the same value setters on USB and paired Wi-Fi.
public static class NativeControl
{
    public const int ModeStop = 0;
    public const int ModeRun = 1;
    public const int ModeFault = 2;

    public const int SetValue = 0;
    public const int ToggleValue = 1;
    public const int SetBit = 2;
    public const int ToggleBit = 3;

    public const int WriteAccepted = 0;
    public const int WriteUnavailable = 1;
    public const int WriteInvalid = 2;
    public const int WriteFaulted = 3;
}
