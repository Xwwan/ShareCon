namespace ShareCon.Core;

/// <summary>Display position and size are physical pixels; Scale reports OS display scaling.</summary>
public sealed record DisplayInfo(
    string Id, double X, double Y, double Width, double Height, double Scale,
    int PixelWidth, int PixelHeight);

/// <summary>OS-specific capture and injection. InputEvent coordinates are physical pixels.</summary>
public interface IInputPlatform
{
    string PlatformId { get; }
    IReadOnlyList<DisplayInfo> GetDisplays();
    bool HasCapturePermission { get; }
    bool HasInjectPermission { get; }
    string? RuntimeError { get; }
    void RequestPermissions();
    void StartCapture(Action<InputEvent> onInput);
    void StopCapture();
    void Inject(InputEvent input);
    void ReleaseAll();
    void SetRemoteActive(bool active);
    /// <summary>Swallow local physical input while an authenticated peer owns this desktop.
    /// Synthetic remote injection and the emergency shortcut must still work.</summary>
    void SetInboundControlActive(bool active);
    event Action? EmergencyRequested;
}
