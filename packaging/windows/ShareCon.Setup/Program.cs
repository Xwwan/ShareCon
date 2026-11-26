using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace ShareCon.Setup;

internal static class Program
{
    private const string Version = "0.1.0-beta.1";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ShareCon";

    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        bool uninstall = args.Contains("/uninstall", StringComparer.OrdinalIgnoreCase);
        bool quiet = args.Contains("/quiet", StringComparer.OrdinalIgnoreCase);
        bool launch = args.Contains("/launch", StringComparer.OrdinalIgnoreCase);
        string? testRoot = ValueAfter(args, "/test-root");
        string root = testRoot is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ShareCon")
            : Path.GetFullPath(testRoot);
        bool test = testRoot is not null;
        try
        {
            if (!quiet)
            {
                Console.WriteLine(uninstall ? $"Uninstall ShareCon from {root}?" : $"Install ShareCon {Version} to {root}?");
                Console.Write("Type YES to continue: ");
                if (Console.ReadLine() != "YES") return 1;
            }
            if (Process.GetProcessesByName("ShareCon.App").Any())
                throw new InvalidOperationException("Close ShareCon from its management page before installing, upgrading, or uninstalling.");
            if (uninstall)
            {
                string installed = Path.Combine(root, "app");
                if (Directory.Exists(installed)) Directory.Delete(installed, recursive: true);
                if (!test)
                {
                    Registry.CurrentUser.DeleteSubKey(UninstallKey, throwOnMissingSubKey: false);
                    DeleteShortcut();
                    // The uninstaller is running from root. Delete its own files after exit.
                    string cleanup = "Start-Sleep -Seconds 2; Remove-Item -LiteralPath '" +
                        root.Replace("'", "''", StringComparison.Ordinal) + "' -Recurse -Force";
                    Process.Start(new ProcessStartInfo("powershell.exe")
                    {
                        Arguments = "-NoProfile -NonInteractive -EncodedCommand " +
                            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(cleanup)),
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        UseShellExecute = false
                    });
                }
                Console.WriteLine("ShareCon uninstalled. User settings were kept.");
                return 0;
            }
            Directory.CreateDirectory(root);
            string staging = Path.Combine(root, "staging");
            string current = Path.Combine(root, "app");
            string backup = Path.Combine(root, "previous");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("ShareCon.Payload.zip")
                ?? throw new InvalidDataException("Installer payload is missing"))
            using (var zip = new ZipArchive(payload))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string target = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!target.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Unsafe payload entry");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: true);
                }
            }
            if (!File.Exists(Path.Combine(staging, "ShareCon.App.exe")) ||
                !File.Exists(Path.Combine(staging, "wwwroot", "index.html")))
                throw new InvalidDataException("Incomplete payload");
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(current)) Directory.Move(current, backup);
            try { Directory.Move(staging, current); }
            catch
            {
                if (Directory.Exists(backup) && !Directory.Exists(current)) Directory.Move(backup, current);
                throw;
            }
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (!test)
            {
                string installerDir = Path.Combine(root, "installer");
                Directory.CreateDirectory(installerDir);
                foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "ShareCon.Setup.*"))
                {
                    string destination = Path.Combine(installerDir, Path.GetFileName(file));
                    if (!string.Equals(file, destination, StringComparison.OrdinalIgnoreCase))
                        File.Copy(file, destination, overwrite: true);
                }
                string uninstaller = Path.Combine(installerDir, "ShareCon.Setup.exe");
                using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
                key.SetValue("DisplayName", "ShareCon");
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "ShareCon contributors");
                key.SetValue("InstallLocation", root);
                key.SetValue("UninstallString", $"\"{uninstaller}\" /uninstall");
                key.SetValue("QuietUninstallString", $"\"{uninstaller}\" /uninstall /quiet");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                CreateShortcut(Path.Combine(current, "ShareCon.App.exe"));
            }
            Console.WriteLine($"ShareCon {Version} installed to {root}");
            if (launch) Process.Start(new ProcessStartInfo(Path.Combine(current, "ShareCon.App.exe")) { UseShellExecute = true });
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static string? ValueAfter(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"Missing {name} value");
    }

    private static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "ShareCon.lnk");

    private static void CreateShortcut(string executable)
    {
        // WScript.Shell creates a normal Start Menu link for the signed-in user.
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        object link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [ShortcutPath])!;
        link.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, [executable]);
        link.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, [Path.GetDirectoryName(executable)!]);
        link.GetType().InvokeMember("Description", BindingFlags.SetProperty, null, link, ["ShareCon desktop input sharing"]);
        link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
    }

    private static void DeleteShortcut()
    {
        if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
    }
}
