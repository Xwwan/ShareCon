namespace ShareCon.Core;

/// <summary>A display rectangle in user-arranged layout units and its physical pixel size.</summary>
public sealed record ScreenNode(
    string ScreenId, string DeviceId, double X, double Y, double Width, double Height,
    int PixelWidth, int PixelHeight)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ScreenId) || string.IsNullOrWhiteSpace(DeviceId) ||
            !double.IsFinite(X) || !double.IsFinite(Y) ||
            !double.IsFinite(Width) || !double.IsFinite(Height) ||
            Width <= 0 || Height <= 0 || PixelWidth <= 0 || PixelHeight <= 0)
            throw new ArgumentException("Invalid screen node");
    }
}

public enum ScreenEdge { Left, Right, Top, Bottom }

public sealed class ScreenTopology
{
    private readonly Dictionary<string, ScreenNode> _screens;
    public IReadOnlyCollection<ScreenNode> Screens => _screens.Values;

    public ScreenTopology(IEnumerable<ScreenNode> screens)
    {
        var nodes = screens.ToArray();
        foreach (var node in nodes) node.Validate();
        _screens = nodes.ToDictionary(node => node.ScreenId, StringComparer.Ordinal);
        if (_screens.Count != nodes.Length || _screens.Count == 0)
            throw new ArgumentException("Screen IDs must be unique and nonempty");
    }

    public ScreenNode Get(string screenId) => _screens[screenId];

    public (double X, double Y) ToLayout(string screenId, double pixelX, double pixelY)
    {
        var s = Get(screenId);
        return (s.X + pixelX * s.Width / s.PixelWidth,
            s.Y + pixelY * s.Height / s.PixelHeight);
    }

    public (double X, double Y) ToPixels(string screenId, double layoutX, double layoutY)
    {
        var s = Get(screenId);
        return (Math.Clamp((layoutX - s.X) * s.PixelWidth / s.Width, 0, s.PixelWidth - 1),
            Math.Clamp((layoutY - s.Y) * s.PixelHeight / s.Height, 0, s.PixelHeight - 1));
    }

    /// <summary>Returns a screen whose edge touches the source and whose perpendicular range overlaps.</summary>
    public ScreenNode? Neighbor(string screenId, ScreenEdge edge, double layoutX, double layoutY)
    {
        var from = Get(screenId);
        const double tolerance = 2;
        var matches = _screens.Values.Where(s => s.ScreenId != screenId && (edge switch
        {
            ScreenEdge.Left => Math.Abs(s.Right - from.X) <= tolerance &&
                layoutY >= Math.Max(s.Y, from.Y) && layoutY < Math.Min(s.Bottom, from.Bottom),
            ScreenEdge.Right => Math.Abs(s.X - from.Right) <= tolerance &&
                layoutY >= Math.Max(s.Y, from.Y) && layoutY < Math.Min(s.Bottom, from.Bottom),
            ScreenEdge.Top => Math.Abs(s.Bottom - from.Y) <= tolerance &&
                layoutX >= Math.Max(s.X, from.X) && layoutX < Math.Min(s.Right, from.Right),
            ScreenEdge.Bottom => Math.Abs(s.Y - from.Bottom) <= tolerance &&
                layoutX >= Math.Max(s.X, from.X) && layoutX < Math.Min(s.Right, from.Right),
            _ => false
        })).ToArray();
        return matches.Length == 0 ? null : matches.OrderBy(s => s.ScreenId, StringComparer.Ordinal).First();
    }
}

public readonly record struct SwitchStep(
    string ScreenId, string DeviceId, double PixelX, double PixelY,
    bool Switched, bool IsRemote);

/// <summary>
/// Pure layout pointer state. Supply relative physical pixel motion from the controller.
/// The UI and the OS adapters remain outside this class.
/// </summary>
public sealed class SwitchStateMachine
{
    private readonly ScreenTopology _topology;
    private readonly string _homeScreenId;
    private readonly string _homeDeviceId;
    private double _layoutX;
    private double _layoutY;
    private double _lastHomeExitPixelX;
    private double _lastHomeExitPixelY;

    public string ActiveScreenId { get; private set; }
    public string ActiveDeviceId => _topology.Get(ActiveScreenId).DeviceId;
    public bool IsRemote => ActiveDeviceId != _homeDeviceId;

    public SwitchStateMachine(ScreenTopology topology, string homeScreenId,
        double initialPixelX = 0, double initialPixelY = 0)
    {
        _topology = topology;
        _homeScreenId = homeScreenId;
        _homeDeviceId = topology.Get(homeScreenId).DeviceId;
        ActiveScreenId = homeScreenId;
        (_layoutX, _layoutY) = topology.ToLayout(homeScreenId, initialPixelX, initialPixelY);
        ClampToCurrent();
        var initial = Current(false);
        _lastHomeExitPixelX = initial.PixelX;
        _lastHomeExitPixelY = initial.PixelY;
    }

    public SwitchStep SetLocalPosition(double pixelX, double pixelY)
    {
        if (IsRemote) return Current(false);
        (_layoutX, _layoutY) = _topology.ToLayout(_homeScreenId, pixelX, pixelY);
        ClampToCurrent();
        return Current(false);
    }

    public SwitchStep Move(double physicalDeltaX, double physicalDeltaY)
    {
        if (!double.IsFinite(physicalDeltaX) || !double.IsFinite(physicalDeltaY))
            throw new ArgumentOutOfRangeException(nameof(physicalDeltaX));
        // Controller motion is measured in home-screen physical pixels.
        var home = _topology.Get(_homeScreenId);
        var oldX = _layoutX;
        var oldY = _layoutY;
        var targetX = oldX + physicalDeltaX * home.Width / home.PixelWidth;
        var targetY = oldY + physicalDeltaY * home.Height / home.PixelHeight;
        var current = _topology.Get(ActiveScreenId);
        ScreenEdge? edge = null;
        // Choose the boundary encountered first when moving diagonally.
        double fraction = double.PositiveInfinity;
        void Consider(ScreenEdge candidate, double boundary, double start, double end)
        {
            if (end == start) return;
            double t = (boundary - start) / (end - start);
            if (t >= 0 && t < fraction) { fraction = t; edge = candidate; }
        }
        if (targetX <= current.X) Consider(ScreenEdge.Left, current.X, oldX, targetX);
        if (targetX >= current.Right) Consider(ScreenEdge.Right, current.Right, oldX, targetX);
        if (targetY <= current.Y) Consider(ScreenEdge.Top, current.Y, oldY, targetY);
        if (targetY >= current.Bottom) Consider(ScreenEdge.Bottom, current.Bottom, oldY, targetY);

        bool switched = false;
        if (edge is { } crossing)
        {
            double crossingX = oldX + (targetX - oldX) * Math.Clamp(fraction, 0, 1);
            double crossingY = oldY + (targetY - oldY) * Math.Clamp(fraction, 0, 1);
            var neighbor = _topology.Neighbor(ActiveScreenId, crossing, crossingX, crossingY);
            if (neighbor is not null)
            {
                if (ActiveScreenId == _homeScreenId)
                    (_lastHomeExitPixelX, _lastHomeExitPixelY) =
                        _topology.ToPixels(_homeScreenId, crossingX, crossingY);
                ActiveScreenId = neighbor.ScreenId;
                switched = true;
                // Preserve any overshoot so moving across the edge feels continuous.
                _layoutX = targetX;
                _layoutY = targetY;
            }
            else
            {
                _layoutX = targetX;
                _layoutY = targetY;
            }
        }
        else { _layoutX = targetX; _layoutY = targetY; }
        ClampToCurrent();
        return Current(switched);
    }

    public SwitchStep ReturnHome(double pixelX = double.NaN, double pixelY = double.NaN)
    {
        bool switched = ActiveScreenId != _homeScreenId;
        var fallback = switched
            ? (_lastHomeExitPixelX, _lastHomeExitPixelY)
            : (Current(false).PixelX, Current(false).PixelY);
        ActiveScreenId = _homeScreenId;
        (_layoutX, _layoutY) = _topology.ToLayout(_homeScreenId,
            double.IsNaN(pixelX) ? fallback.Item1 : pixelX,
            double.IsNaN(pixelY) ? fallback.Item2 : pixelY);
        ClampToCurrent();
        return Current(switched);
    }

    private void ClampToCurrent()
    {
        var s = _topology.Get(ActiveScreenId);
        _layoutX = Math.Clamp(_layoutX, s.X, Math.BitDecrement(s.Right));
        _layoutY = Math.Clamp(_layoutY, s.Y, Math.BitDecrement(s.Bottom));
    }

    private SwitchStep Current(bool switched)
    {
        var s = _topology.Get(ActiveScreenId);
        var (x, y) = _topology.ToPixels(s.ScreenId, _layoutX, _layoutY);
        return new(s.ScreenId, s.DeviceId, x, y, switched, IsRemote);
    }
}
