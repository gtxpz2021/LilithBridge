namespace LilithBridge;
internal static class DialogueUiFocus
{
    // A sticky native keyboard-overlay flag alone must not send a draft while
    // the user pastes copied history into another foreground application.
    public static bool AllowsKeyboard(bool nativeForeground, bool unityFocus, bool overlay, bool uiOpen)
        => AllowsKeyboard(nativeForeground, unityFocus, overlay, uiOpen, recentCharacterInteraction: false);

    public static bool AllowsKeyboard(
        bool nativeForeground,
        bool unityFocus,
        bool overlay,
        bool uiOpen,
        bool recentCharacterInteraction)
        => nativeForeground || unityFocus || recentCharacterInteraction;

    // A no-activate window can retain an explicit click only while the same
    // external HWND remains foreground. Hover never creates a keyboard claim.
    internal static bool RetainLease(bool gameForeground, System.IntPtr issuedAgainst,
        System.IntPtr foreground, bool outsideClick)
        => !outsideClick && (gameForeground || (issuedAgainst != System.IntPtr.Zero && issuedAgainst == foreground));
}
