namespace ApexHUD.Windows.RaceControl;

/// <summary>Where an open request comes from (10 §7.1).</summary>
public enum RaceControlOpenReason : byte
{
    /// <summary>The "Race Control" button in the Hub: ApexHUD itself is in front, the window may be activated.</summary>
    HubButton = 1,
    /// <summary>The global hotkey "Открыть Race Control" (not assigned by default).</summary>
    Hotkey = 2,
    /// <summary>The tray menu.</summary>
    Tray = 3,
    /// <summary>The <c>OpenOnRaceStart</c> setting (04 §10).</summary>
    RaceStart = 4,
}

/// <summary>What the launcher needs from the window; <see cref="RaceControlWindow"/> implements it, tests use a fake.</summary>
public interface IRaceControlWindowHost
{
    /// <summary>Shows the window first time; <paramref name="activate"/> false never takes focus (10 §7.1).</summary>
    void ShowWindow(bool activate);

    /// <summary>Brings a minimized window back to its last state (Hub button only).</summary>
    void RestoreIfMinimized();

    bool IsMinimized { get; }

    /// <summary>The window was closed: the next open creates a new one.</summary>
    event EventHandler? Closed;
}

/// <summary>
/// Opens the Race Control window or shows the existing one (10 §7.1: one window). The window is a normal window
/// without an owner and is not <c>Application.MainWindow</c>; closing it closes only the window — ApexHUD keeps
/// running (<c>ShutdownMode = OnExplicitShutdown</c>, 05 §10). The launcher never brings a window to the foreground:
/// from the hotkey, the tray and <c>OpenOnRaceStart</c> the window is shown without activation, so iRacing keeps focus;
/// the user activates it with a click.
/// </summary>
public sealed class RaceControlWindowLauncher
{
    private readonly Func<IRaceControlWindowHost> _factory;
    private IRaceControlWindowHost? _current;

    /// <param name="factory">Creates a window (UI thread). The host wiring (INT-01) passes settings and frames to it.</param>
    public RaceControlWindowLauncher(Func<IRaceControlWindowHost> factory) => _factory = factory;

    public IRaceControlWindowHost? Current => _current;

    public bool IsOpen => _current != null;

    /// <summary>Activation only for the Hub button; never for the hotkey, the tray or a race start (10 §7.1).</summary>
    public static bool ShouldActivate(RaceControlOpenReason reason) => reason == RaceControlOpenReason.HubButton;

    /// <summary>Opens the window, or shows the one already open (no second window).</summary>
    public IRaceControlWindowHost Open(RaceControlOpenReason reason)
    {
        if (_current is { } existing)
        {
            // An open window is not pulled to the front: only the Hub button restores a minimized one
            if (ShouldActivate(reason) && existing.IsMinimized)
                existing.RestoreIfMinimized();
            return existing;
        }

        var window = _factory();
        _current = window;
        window.Closed += OnClosed;
        window.ShowWindow(ShouldActivate(reason));
        return window;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (sender is IRaceControlWindowHost w)
        {
            w.Closed -= OnClosed;
            if (ReferenceEquals(w, _current)) _current = null;
        }
    }
}
