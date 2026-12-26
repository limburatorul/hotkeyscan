using System.Diagnostics;
using System.Text;
using HotkeyScan;

// The card reader on synthetic apps\ folders: Tests.exe [scratch folder]. Nothing here reads the real
// %APPDATA%\ProtagonistLabs, registers a hotkey or opens a window.
var root = Path.Combine(args.Length > 0 ? args[0] : Path.GetTempPath(), "hotkeyscan-cards-" + DateTime.Now.Ticks);
var exe = Path.Combine(root, "App.exe");
Directory.CreateDirectory(root);
File.WriteAllText(exe, "not really an exe; only its existence is checked");
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) failures++; }

string Folder(string name, params (string File, string Json)[] cards)
{
    var dir = Path.Combine(root, name);
    Directory.CreateDirectory(dir);
    foreach (var (file, json) in cards) File.WriteAllText(Path.Combine(dir, file), json);
    return dir;
}
string Card(string name, string combo, string does, bool registered = true, string? exePath = null, int schema = 1) =>
    $$"""{"schema":{{schema}},"id":"x","name":"{{name}}","exe":{{System.Text.Json.JsonSerializer.Serialize(exePath ?? exe)}},"hotkeys":[{"combo":"{{combo}}","does":"{{does}}","registered":{{(registered ? "true" : "false")}}}]}""";

var lume = ("lume.json", Card("Lume", "Space+Alt", "Show or hide Lume"));   // modifiers after the key on purpose
var frost = ("frostpane.json", Card("Frostpane", "Win+Alt+Space", "Peek at the desktop", registered: false));

// two apps on one combination
var two = AppScan.Studio(Folder("two", lume, ("frostpane.json", Card("Frostpane", "alt+space", "Peek at the desktop", registered: false))));
var clashes = AppScan.Clashes(two);
Check(two.Count == 2 && two.All(d => d.Combo.ToString() == "Alt+Space" && d.Source == AppScan.CardSource),
      "Space+Alt and alt+space are read as the same Alt+Space");
Check(clashes.Count == 1 && clashes.Values.Single() == "Frostpane and Lume both use Alt+Space — change it in one of them",
      "two apps on Alt+Space give one line: " + clashes.Values.SingleOrDefault());
Check(two.Single(d => d.App == "Lume").Registered == true && two.Single(d => d.App == "Frostpane").Registered == false,
      "registered is carried through as declared");

// three apps
var three = AppScan.Studio(Folder("three", lume, ("frostpane.json", Card("Frostpane", "Alt+Space", "Peek")),
                                  ("autoclicker.json", Card("Auto Clicker", "Alt+Space", "Starts and stops clicking"))));
Check(AppScan.Clashes(three).Values.SingleOrDefault() == "Auto Clicker, Frostpane and Lume all use Alt+Space — change it in all but one of them",
      "three apps give one line: " + AppScan.Clashes(three).Values.SingleOrDefault());

// the real three, no conflict
var none = AppScan.Studio(Folder("none", lume, frost, ("autoclicker.json", Card("Auto Clicker", "F6", "Starts and stops clicking"))));
Check(none.Count == 3 && AppScan.Clashes(none).Count == 0, "Alt+Space, Win+Alt+Space and F6: three hotkeys, no clash");
Check(none.Any(d => d.App == "Auto Clicker" && d.Combo == new Combo(KeyMods.None, 0x75)), "a bare F6 is read");

// one app declaring the same combination twice is not a clash with itself
var self = AppScan.Studio(Folder("self", ("lume.json",
    $$"""{"schema":1,"name":"Lume","exe":{{System.Text.Json.JsonSerializer.Serialize(exe)}},"hotkeys":[{"combo":"Alt+Space","does":"a"},{"combo":"Alt+Space","does":"b"}]}""")));
Check(self.Count == 2 && AppScan.Clashes(self).Count == 0 && self.All(d => d.Registered == null), "one app twice on a combo is no clash; no registered field is null");

// hostile cards: none of them may throw, and only the BOM one is read
var junk = new string('x', 8 * 1024 * 1024);
var many = string.Join(",", Enumerable.Range(1, 20).Select(i => $$"""{"combo":"Ctrl+Alt+{{(char)('A' + i)}}","does":"d{{i}}"}"""));
var hostile = Folder("hostile",
    ("schema2.json", Card("Schema Two", "Ctrl+Alt+1", "x", schema: 2)),
    ("unc.json", Card("Unc", "Ctrl+Alt+2", "x", exePath: @"\\host\share\App.exe")),
    ("slashes.json", Card("Slashes", "Ctrl+Alt+3", "x", exePath: "//host/share/App.exe")),
    // device-path spellings of the exe that does exist: only the local-path rule turns these away
    ("device.json", Card("Device", "Ctrl+Alt+4", "x", exePath: @"\\?\" + exe)),
    ("device2.json", Card("Device Two", "Ctrl+Alt+4", "x", exePath: @"\\.\" + exe)),
    ("device3.json", Card("Device Three", "Ctrl+Alt+4", "x", exePath: "//?/" + exe)),
    ("relative.json", Card("Relative", "Ctrl+Alt+5", "x", exePath: "App.exe")),
    ("missing.json", Card("Missing", "Ctrl+Alt+6", "x", exePath: Path.Combine(root, "gone.exe"))),
    ("junk.json", junk),
    ("twenty.json", $$"""{"schema":1,"name":"Twenty","exe":{{System.Text.Json.JsonSerializer.Serialize(exe)}},"hotkeys":[{{many}}]}"""),
    ("array.json", "[1,2,3]"),
    ("types.json", $$"""{"schema":"1","name":"Types","exe":{{System.Text.Json.JsonSerializer.Serialize(exe)}},"hotkeys":[]}"""),
    ("entries.json", $$"""{"schema":1,"name":"Entries","exe":{{System.Text.Json.JsonSerializer.Serialize(exe)}},"hotkeys":[{"combo":7,"does":"number combo"},{"combo":"Ctrl+Banana","does":"unknown key"},{"combo":"Ctrl+Alt+7","does":"{{new string('d', 201)}}"},{"combo":"Ctrl+Alt+8","does":""},"just a string",null,{"combo":"Ctrl+Alt+9","does":"kept","registered":"yes"}]}"""),
    ("deep.json", new string('[', 10000)),
    ("notjson.txt", Card("Txt", "Ctrl+Alt+0", "x")));
File.WriteAllText(Path.Combine(hostile, "bom.json"), Card("Bom", "Ctrl+Shift+B", "with a BOM"), new UTF8Encoding(true));
var watch = Stopwatch.StartNew();
List<Declared>? read = null;
try { read = AppScan.Studio(hostile); } catch (Exception e) { Check(false, "hostile folder threw " + e.GetType().Name); }
watch.Stop();
Check(read != null && read.Select(d => d.App).Distinct().OrderBy(n => n).SequenceEqual(new[] { "Bom", "Entries" }),
      "hostile folder: only the BOM card and the one good entry survive (" + string.Join(", ", read?.Select(d => $"{d.App}:{d.Combo}") ?? []) + ")");
Check(read?.SingleOrDefault(d => d.App == "Entries") is { What: "kept", Registered: null }, "registered: \"yes\" is not a bool, so it is unknown");
Check(watch.ElapsedMilliseconds < 2000, $"UNC and device exes refused without touching the network: {watch.ElapsedMilliseconds} ms for the whole folder");
Check(AppScan.Studio(Path.Combine(root, "no such folder")).Count == 0, "a missing apps folder is no hotkeys");

// Works with falls back to the Uninstall entries for a sister with no card yet; a name nobody installed is not found.
Check(!Ecosystem.HasUninstallEntry("No Such App 9"), "uninstall entries: an app nobody installed is not found");

// What's new reads whatsnew.txt from the exe: every release header parses, newest first.
using (var notes = new StreamReader(typeof(Updater).Assembly.GetManifestResourceStream("HotkeyScan.whatsnew.txt")!))
{
    var heads = notes.ReadToEnd().Split('\n').Where(l => l.StartsWith("## ")).Select(l => l[3..].Split(" | ", 3)).ToList();
    bool parsed = heads.Count > 0 && heads.All(h => h.Length == 3 && Version.TryParse(h[0].Trim(), out _)
        && DateTime.TryParseExact(h[1].Trim(), "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out _));
    Check(parsed, "what's new: every release header parses");
    Check(parsed && heads.Zip(heads.Skip(1)).All(p => Version.Parse(p.First[0].Trim()) > Version.Parse(p.Second[0].Trim())), "what's new: newest first");
}

// The waiting version: the whole bar, one line after Later, whole again for a newer one. Nothing floats.
{
    var shown = new Offered();
    Check(shown.Found(new Version(9, 9, 9)) && shown.Version is not null && !shown.Folded, "a downloaded version shows as the bar");
    shown.Later();
    Check(shown.Folded && !shown.Found(new Version(9, 9, 9)) && shown.Folded && shown.Version == new Version(9, 9, 9), "Later folds it, and the small entry stays");
    Check(shown.Found(new Version(9, 9, 10)) && !shown.Folded, "a newer version comes back whole");
}

// The updater against a release served on this PC: nothing is asked of GitHub and no real exe is touched.
{
    var dir = Path.Combine(root, "update");
    Directory.CreateDirectory(dir);
    var app = Path.Combine(dir, "HotkeyScan.exe");
    var newer = Encoding.UTF8.GetBytes("the new HotkeyScan");
    var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(newer)).ToLowerInvariant();
    int downloads = 0;
    byte[]? served = newer;   // null: the download fails
    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    probe.Start(); int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
    var web = new System.Net.HttpListener();
    var url = $"http://localhost:{port}/";
    web.Prefixes.Add(url);
    web.Start();
    _ = Task.Run(async () =>
    {
        while (web.IsListening)
        {
            var c = await web.GetContextAsync();
            byte[] body = [];
            if (c.Request.Url!.AbsolutePath == "/latest")
                body = Encoding.UTF8.GetBytes($$"""{"tag_name":"v9.9.9","body":"## Notes\n- **Faster** scans, see [here](https://x).","assets":[{"name":"HotkeyScan.exe","size":{{newer.Length}},"digest":"sha256:{{sha}}","browser_download_url":"{{url}}exe"}]}""");
            else { Interlocked.Increment(ref downloads); if (served is null) c.Response.StatusCode = 500; else body = served; }
            c.Response.ContentLength64 = body.Length;
            await c.Response.OutputStream.WriteAsync(body);
            c.Response.Close();
        }
    });
    string? started = null;
    Updater.Feed = url + "latest";
    Updater.Exe = () => app;
    Updater.Start = e => started = e;
    // each "start of the app" forgets what this run remembered
    void NewStart() => typeof(Updater).GetField("waiting", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
    void Old() { File.WriteAllText(app, "the old one"); File.Delete(app + ".old"); NewStart(); }
    bool IsNew() => File.ReadAllBytes(app).SequenceEqual(newer);

    Old(); served = null;
    Check(await Updater.UpdateInPlace() is null && !IsNew() && !File.Exists(app + ".part"), "a failed download says nothing and leaves the exe");
    served = newer;
    var first = Updater.UpdateInPlace();
    var second = Updater.UpdateInPlace();
    Check(ReferenceEquals(first, second) && await first == new Version(9, 9, 9) && downloads == 2 && IsNew(),
          "tried again: downloaded once without a question, two checks share one download, swapped in");
    Check(Updater.Notes == "Faster scans, see here.", "the notice's line comes from the release notes: " + Updater.Notes);
    Check(await Updater.UpdateInPlace() == new Version(9, 9, 9) && downloads == 2, "next check: still offered, not downloaded again");
    NewStart();
    Check(await Updater.UpdateInPlace() == new Version(9, 9, 9) && downloads == 2, "after a restart the file in place is reused");
    Check(Updater.Restart() && started == app, "Install starts the verified exe");
    Old(); await Updater.UpdateInPlace();   // a fresh swap, the old exe still beside it
    started = null; File.WriteAllText(app, "somebody else's bytes!");
    Check(!Updater.Restart() && started is null && File.ReadAllText(app) == "the old one", "changed after the download: not run, the old exe is back");
    Check(await Updater.UpdateInPlace() == new Version(9, 9, 9) && downloads == 4 && IsNew(), "and it is downloaded again");
    Old(); served = Encoding.UTF8.GetBytes("the new HotkeyScaN");
    Check(await Updater.UpdateInPlace() is null && !IsNew() && !File.Exists(app + ".part") && !Updater.Restart() && started is null,
          "wrong checksum: deleted, nothing to offer, nothing run");
    Updater.Exe = () => null; Old(); served = newer;
    Check(await Updater.UpdateInPlace() is null && downloads == 5, "a Store or source copy downloads nothing");
    web.Stop();
}

Directory.Delete(root, true);
Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
