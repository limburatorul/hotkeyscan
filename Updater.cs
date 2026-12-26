using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HotkeyScan;

/// HotkeyScan is one portable .exe, so it updates itself in place: the newest GitHub release's
/// HotkeyScan.exe is downloaded beside the running one, checked against the size and SHA-256 GitHub
/// published for it, and swapped in. Windows lets a running .exe be renamed, so the old one steps
/// aside as HotkeyScan.exe.old (deleted at the next start) and nothing has to close: the next start
/// is the new version, or Restart() starts it at once when the user presses Install. A folder it may
/// not write to (Program Files) is left alone.
internal sealed class Offered
{
    public Version? Version { get; private set; }

    /// After Later: the bar is one line until the version is installed or a newer one arrives.
    public bool Folded { get; private set; }

    /// True for a version the window does not show yet.
    public bool Found(Version version)
    {
        if (version == Version) return false;
        (Version, Folded) = (version, false);
        return true;
    }

    public void Later() => Folded = true;

    public void Forget() => Version = null;
}

internal static class Updater
{
    private const string Asset = "HotkeyScan.exe";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Where releases are read from, which file is replaced and how it is started; the tests put their own here.</summary>
    internal static string Feed = "https://api.github.com/repos/limburatorul/hotkeyscan/releases/latest";
    internal static Func<string?> Exe = Published;
    internal static Action<string> Start = exe => Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose();

    private static Version? waiting;
    private static long size;
    private static string sha = "";
    private static Task<Version?>? running;

    public static Version Current => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);

    /// <summary>A line from the waiting release's notes, for the notice.</summary>
    public static string Notes { get; private set; } = "";

    /// <summary>The version now waiting for the next start, or null when there was nothing to do.
    /// A second call while one runs gets the same one, so nothing is downloaded twice at once.</summary>
    public static Task<Version?> UpdateInPlace() => running is { IsCompleted: false } ? running : running = Run();

    /// Only the published single-file exe replaces itself (under any name the user saved it as);
    /// run from source or a build folder, Location is the HotkeyScan.dll beside it.
    private static string? Published()
    {
        if (Win32.Store) return null;   // the Microsoft Store updates its own copy
#pragma warning disable IL3000   // empty in a single-file app: exactly what is tested here
        return typeof(Updater).Assembly.Location == "" ? Environment.ProcessPath : null;
#pragma warning restore IL3000
    }

    private static async Task<Version?> Run()
    {
        // Already swapped in: the running copy is now the .old file, so a second download could never be
        // swapped in and would only cost another 66 MB every check. Nothing more until the next start.
        if (waiting is not null) return waiting;
        if (Exe() is not { } exe) return null;
        var fresh = exe + ".part";
        Delete(exe + ".old");
        Delete(fresh);   // cut off by closing the app
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Feed);
            request.Headers.UserAgent.ParseAdd("HotkeyScan");
            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            if (!Version.TryParse((root.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V'), out var latest) || latest <= Current) return null;

            var asset = root.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => a.GetProperty("name").GetString() == Asset);
            if (asset.ValueKind != JsonValueKind.Object) return null;
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (digest?.StartsWith("sha256:") != true) return null;   // nothing to check it against: not run
            (size, sha) = (asset.GetProperty("size").GetInt64(), digest[7..]);
            Notes = FirstLine(root.TryGetProperty("body", out var body) ? body.GetString() : null);

            // Another copy of the app already put this release in place: not downloaded again.
            if (Verified(exe)) return waiting = latest;

            await using (var source = await Http.GetStreamAsync(asset.GetProperty("browser_download_url").GetString()))
            await using (var file = File.Create(fresh))
                await source.CopyToAsync(file);

            // The size catches a cut-off download, the checksum everything else; a copy that differs is never run.
            if (!Verified(fresh)) { Delete(fresh); return null; }

            File.Move(exe, exe + ".old", overwrite: true);
            try { File.Move(fresh, exe); }
            catch { File.Move(exe + ".old", exe); throw; }   // never leave the folder without its .exe
            return waiting = latest;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException
                                       or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Offline, rate-limited, or a folder it may not write to: try again next time.
            Delete(fresh);
            return null;
        }
    }

    /// <summary>Starts the swapped-in version, checked once more first. False when it isn't the file that was
    /// verified any more: the old one is put back, nothing is started and the next check downloads again.</summary>
    public static bool Restart()
    {
        if (waiting is null || Exe() is not { } exe) return false;
        try
        {
            if (Verified(exe)) { Start(exe); return true; }
            if (File.Exists(exe + ".old")) File.Move(exe + ".old", exe, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        waiting = null;
        return false;
    }

    private static bool Verified(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != size) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file)).Equals(sha, StringComparison.OrdinalIgnoreCase);
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The first line of the release notes that says something, without its Markdown.</summary>
    internal static string FirstLine(string? body)
    {
        var line = (body ?? "").Split('\n').Select(l => l.Trim().TrimStart('-', ' '))
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#') && !l.Contains("sha256:")) ?? "";
        line = Regex.Replace(line, @"\[([^\]]*)\]\([^)]*\)", "$1").Replace("**", "").Replace("`", "");
        return line.Length > 180 ? line[..line.LastIndexOf(' ', 180)] + "…" : line;
    }
}
