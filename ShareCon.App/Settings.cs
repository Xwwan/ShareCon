using System.Text;
using System.Text.Json;

namespace ShareCon.App;

public sealed class PeerConfig
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 43822;
    public string PlatformId { get; set; } = "";
    public int Width { get; set; } = 1;
    public int Height { get; set; } = 1;
    public double Scale { get; set; } = 1;
    public double X { get; set; }
    public double Y { get; set; }
    public long LayoutRevision { get; set; }
    public string LayoutWriterId { get; set; } = "";
    public string Secret { get; set; } = "";
}

public sealed class AppSettings
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = Environment.MachineName;
    public int ListenPort { get; set; } = 43822;
    public List<PeerConfig> Peers { get; set; } = [];
}

public sealed class SettingsStore
{
    private readonly string _file;
    public SettingsStore(string? dataDirectory = null)
    {
        string root = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShareCon");
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _file = Path.Combine(root, "sharecon.settings.json");
    }

    public AppSettings Load()
    {
        if (!File.Exists(_file))
        {
            var created = new AppSettings();
            Save(created);
            return created;
        }
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file, Encoding.UTF8))
            ?? throw new InvalidDataException("Settings file is empty");
        if (!Guid.TryParse(settings.DeviceId, out _) || settings.Peers is null ||
            settings.ListenPort is < 1 or > 65535)
            throw new InvalidDataException("Invalid settings file");
        if (settings.Peers.Any(p => p is null || p.LayoutRevision < 0 ||
            p.LayoutRevision == long.MaxValue ||
            (p.LayoutRevision > 0 && string.IsNullOrWhiteSpace(p.LayoutWriterId)) ||
            p.LayoutWriterId is null || p.LayoutWriterId.Length > 128 ||
            !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
            Math.Abs(p.X) > 100000 || Math.Abs(p.Y) > 100000))
            throw new InvalidDataException("Invalid peer layout settings");
        return settings;
    }

    public void Save(AppSettings settings)
    {
        string temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings,
            new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, _file, true);
    }
}
