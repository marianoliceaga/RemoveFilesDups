using DupRemover.Core.Native;

namespace DupRemover.Core;

public static class SystemSound
{
    private const uint MB_ICONHAND = 0x10, MB_ICONEXCLAMATION = 0x30, MB_ICONASTERISK = 0x40;

    /// <summary>Asterisk = completed, Exclamation = cancelled, Hand = error.</summary>
    public static void Play(ScanOutcome outcome) => NativeMethods.MessageBeep(outcome switch
    {
        ScanOutcome.Completed => MB_ICONASTERISK,
        ScanOutcome.Cancelled => MB_ICONEXCLAMATION,
        _ => MB_ICONHAND,
    });
}
