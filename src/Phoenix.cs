// Phoenix: an open-source screen caster for Android phones, over Wi-Fi, on Windows.
// SPDX-License-Identifier: Apache-2.0
// Uses scrcpy and adb (https://github.com/Genymobile/scrcpy) from the "scrcpy" folder beside this program.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("Phoenix")]
[assembly: AssemblyProduct("Phoenix")]
[assembly: AssemblyVersion("2.0.0.0")]

// ---------- adb ----------
class MdnsService { public string Name, Kind, Address; }
class AdbDevice { public string Id, State; }

static class Adb
{
    public static readonly string ToolDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scrcpy");
    public static string Exe { get { return Path.Combine(ToolDir, "adb.exe"); } }
    public static string Scrcpy { get { return Path.Combine(ToolDir, "scrcpy.exe"); } }

    public static string Quote(string s) { return "\"" + s.Replace("\"", "'").TrimEnd('\\') + "\""; }

    // The server must be started without redirected output: it would inherit the pipes and keep them open.
    public static void StartServer()
    {
        var psi = new ProcessStartInfo(Exe, "start-server") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ToolDir };
        using (var p = Process.Start(psi)) p.WaitForExit(15000);
    }

    public static string Run(int timeoutMs, params string[] args)
    {
        var sb = new StringBuilder();
        var psi = new ProcessStartInfo(Exe, string.Join(" ", args.Select(Quote).ToArray()))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ToolDir,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using (var closed = new CountdownEvent(2))
        using (var p = new Process { StartInfo = psi })
        {
            DataReceivedEventHandler h = (s, e) =>
            {
                if (e.Data == null) { try { closed.Signal(); } catch { } }
                else lock (sb) sb.AppendLine(e.Data);
            };
            p.OutputDataReceived += h; p.ErrorDataReceived += h;
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } }
            else closed.Wait(1000);
            lock (sb) return sb.ToString();
        }
    }

    public static List<AdbDevice> Devices()
    {
        var list = new List<AdbDevice>();
        foreach (Match m in Regex.Matches(Run(8000, "devices"), @"^(.+?)\t(device|offline|unauthorized|connecting|authorizing)\s*$", RegexOptions.Multiline))
            list.Add(new AdbDevice { Id = m.Groups[1].Value, State = m.Groups[2].Value });
        return list;
    }

    public static List<MdnsService> Services()
    {
        var list = new List<MdnsService>();
        foreach (Match m in Regex.Matches(Run(8000, "mdns", "services"), @"^(.+?)\s+_adb-tls-(pairing|connect)\._tcp\S*\s+(\S+:\d+)(?!\S)", RegexOptions.Multiline))
            list.Add(new MdnsService { Name = m.Groups[1].Value, Kind = m.Groups[2].Value, Address = m.Groups[3].Value });
        return list;
    }

    // Returns the phone's serial number when pairing worked; otherwise null and a plain message.
    public static bool Pair(string address, string code, out string serial, out string message)
    {
        serial = null;
        string o = Run(20000, "pair", address, code);
        if (o.IndexOf("Successfully paired", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var m = Regex.Match(o, @"guid=adb-(.+)-[^-\]]+\]");
            if (m.Success) serial = m.Groups[1].Value;
            message = "Paired."; return true;
        }
        message = Regex.IsMatch(o, "password|dropped", RegexOptions.IgnoreCase)
            ? "The code didn't match, or the phone closed its pop-up. Open the pop-up again and use the new code."
            : "The computer couldn't reach the phone. Check that both are on the same Wi-Fi and the pop-up is still open.";
        return false;
    }

    public static bool Connect(string address)
    {
        return Regex.IsMatch(Run(9000, "connect", address), @"^(already )?connected to", RegexOptions.Multiline | RegexOptions.IgnoreCase);
    }
}

// ---------- saved phones ----------
class Phone
{
    public string Serial, Name;
    public string AdbId;            // set while connected
    public Process Screen;
    public volatile bool Shown;    // the picture has arrived
    public DateTime Started;
    public bool Reopen;            // closed only to apply a new picture setting
    public string State { get { return IsOpen ? (Shown || (DateTime.UtcNow - Started).TotalSeconds > 6 ? "open" : "opening") : AdbId != null ? "ready" : "off"; } }
    public bool IsOpen { get { try { return Screen != null && !Screen.HasExited; } catch { return false; } } }
}

class Settings
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Phoenix");
    static readonly string FilePath = Path.Combine(Dir, "phones.txt");
    public List<Phone> Phones = new List<Phone>();
    public HashSet<string> Removed = new HashSet<string>();
    public bool AutoOpen, DarkPhone;
    public string Quality = "smooth";
    public string Error;

    public static Settings Load()
    {
        var s = new Settings();
        // Keep the phones saved by versions from before the app was renamed.
        string older = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneScreens", "phones.txt");
        try { if (!File.Exists(FilePath) && File.Exists(older)) { Directory.CreateDirectory(Dir); File.Copy(older, FilePath); } }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try
        {
            foreach (var line in File.ReadAllLines(FilePath))
            {
                var p = line.Split('\t');
                if (p[0] == "phone" && p.Length >= 3) s.Phones.Add(new Phone { Serial = p[1], Name = p[2] });
                else if (p[0] == "removed" && p.Length >= 2) s.Removed.Add(p[1]);
                else if (p[0] == "autoopen") s.AutoOpen = true;
                else if (p[0] == "dark") s.DarkPhone = true;
                else if (p[0] == "quality" && p.Length >= 2 && Core.Qualities.ContainsKey(p[1])) s.Quality = p[1];
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return s;
    }

    public void Save()
    {
        var lines = Phones.Select(p => "phone\t" + p.Serial + "\t" + p.Name).Concat(Removed.Select(r => "removed\t" + r)).ToList();
        if (AutoOpen) lines.Add("autoopen");
        if (DarkPhone) lines.Add("dark");
        lines.Add("quality\t" + Quality);
        try { Directory.CreateDirectory(Dir); File.WriteAllLines(FilePath, lines.ToArray()); }
        catch (Exception e) { Error = "Your phones couldn't be saved: " + e.Message; }
    }
}

// ---------- QR code (version 3, level L, mask 0: up to 53 bytes) ----------
static class Qr
{
    const int N = 29;
    public static bool[,] Encode(string text)
    {
        byte[] data = Encoding.ASCII.GetBytes(text);
        if (data.Length > 53) throw new ArgumentException("Text too long for QR code");
        var bits = new List<bool>();
        Action<int, int> put = (v, n) => { for (int i = n - 1; i >= 0; i--) bits.Add(((v >> i) & 1) == 1); };
        put(4, 4); put(data.Length, 8);
        foreach (byte b in data) put(b, 8);
        put(0, Math.Min(4, 440 - bits.Count));
        while (bits.Count % 8 != 0) bits.Add(false);
        for (int pad = 0xEC; bits.Count < 440; pad ^= 0xEC ^ 0x11) put(pad, 8);

        var cw = new byte[70];
        for (int i = 0; i < 440; i++) if (bits[i]) cw[i / 8] |= (byte)(0x80 >> (i % 8));
        byte[] gen = Generator(15), rem = new byte[15];
        for (int i = 0; i < 55; i++)
        {
            byte f = (byte)(cw[i] ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, 14); rem[14] = 0;
            for (int j = 0; j < 15; j++) rem[j] ^= Mul(gen[j], f);
        }
        Array.Copy(rem, 0, cw, 55, 15);

        var m = new bool[N, N]; var used = new bool[N, N];   // [row, column]
        Action<int, int, bool> set = (r, c, v) => { if (r >= 0 && c >= 0 && r < N && c < N) { m[r, c] = v; used[r, c] = true; } };
        foreach (var o in new[] { new[] { 3, 3 }, new[] { 3, N - 4 }, new[] { N - 4, 3 } })
            for (int y = -4; y <= 4; y++) for (int x = -4; x <= 4; x++)
            { int d = Math.Max(Math.Abs(x), Math.Abs(y)); set(o[0] + y, o[1] + x, d != 2 && d != 4); }
        for (int y = -2; y <= 2; y++) for (int x = -2; x <= 2; x++)
            set(22 + y, 22 + x, Math.Max(Math.Abs(x), Math.Abs(y)) != 1);
        for (int i = 8; i < N - 8; i++) { set(6, i, i % 2 == 0); set(i, 6, i % 2 == 0); }
        const int fmt = 0x77C4;                              // level L, mask 0
        for (int i = 0; i < 15; i++)
        {
            bool b = ((fmt >> i) & 1) == 1;
            if (i < 6) set(i, 8, b); else if (i < 8) set(i + 1, 8, b); else if (i == 8) set(8, 7, b); else set(8, 14 - i, b);
            if (i < 8) set(8, N - 1 - i, b); else set(N - 15 + i, 8, b);
        }
        set(N - 8, 8, true);

        int k = 0; bool up = true;
        for (int right = N - 1; right >= 1; right -= 2, up = !up)
        {
            if (right == 6) right = 5;
            for (int v = 0; v < N; v++) for (int j = 0; j < 2; j++)
            {
                int c = right - j, r = up ? N - 1 - v : v;
                if (used[r, c]) continue;
                bool b = k < 560 && ((cw[k / 8] >> (7 - k % 8)) & 1) == 1; k++;
                m[r, c] = b ^ ((r + c) % 2 == 0);
            }
        }
        return m;
    }
    static byte Mul(byte a, byte b)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >> 7) * 0x11D); z ^= ((b >> i) & 1) * a; }
        return (byte)z;
    }
    static byte[] Generator(int deg)
    {
        var g = new byte[deg]; g[deg - 1] = 1; byte root = 1;
        for (int i = 0; i < deg; i++)
        {
            for (int j = 0; j < deg; j++) { g[j] = Mul(g[j], root); if (j + 1 < deg) g[j] ^= g[j + 1]; }
            root = Mul(root, 2);
        }
        return g;
    }
    public static string Cells(string text) { var m = Encode(text); var sb = new StringBuilder(); foreach (bool b in m) sb.Append(b ? '1' : '0'); return sb.ToString(); }
}

// ---------- phones: everything below is guarded by "gate" ----------
class Core
{
    // Less picture data means less delay on Wi-Fi. Sound stays on the phone, and mouse movement is only sent while clicking.
    public static readonly Dictionary<string, string[]> Qualities = new Dictionary<string, string[]>
    {
        { "smooth", new[] { "--max-size=1024", "--max-fps=60", "--video-bit-rate=4M" } },
        { "balanced", new[] { "--max-size=1280", "--max-fps=60", "--video-bit-rate=6M" } },
        { "sharp", new[] { "--max-size=1920", "--max-fps=60", "--video-bit-rate=8M" } }
    };
    readonly object gate = new object();
    readonly Settings settings = Settings.Load();
    readonly Dictionary<string, string> serialOf = new Dictionary<string, string>();   // adb id -> serial; watcher thread only
    readonly Dictionary<string, DateTime> tried = new Dictionary<string, DateTime>();  // watcher thread only
    readonly HashSet<string> stopping = new HashSet<string>();
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    volatile bool closing;
    string status = "Starting\u2026", note = ""; int noteId;
    PairSession pair;

    class PairSession { public string Name, Secret, Message = "Waiting for the phone\u2026", Auto = ""; public volatile bool Busy, Done, Ended; }

    public void Start() { new Thread(Watch) { IsBackground = true }.Start(); }
    public void Stop()
    {
        closing = true; wake.Set();
        bool open; lock (gate) open = settings.Phones.Any(p => p.IsOpen);
        if (!open) try { Adb.Run(3000, "kill-server"); } catch { }
    }
    void Note(string m) { lock (gate) { note = m; noteId++; } }
    void Save() { settings.Save(); if (settings.Error != null) { Note(settings.Error); settings.Error = null; } }

    void Watch()
    {
        try { Adb.StartServer(); }
        catch (Exception e) { lock (gate) status = "The phone tool didn't start: " + e.Message; return; }
        while (!closing)
        {
            try { Poll(); } catch (Exception e) { lock (gate) status = "Problem: " + e.Message; }
            wake.WaitOne(3000);
        }
    }

    void Poll()
    {
        var devices = Adb.Devices();
        foreach (var gone in serialOf.Keys.Where(k => !devices.Any(d => d.Id == k && d.State == "device")).ToList()) serialOf.Remove(gone);
        foreach (var d in devices.Where(d => d.State == "offline" && (d.Id.Contains(":") || d.Id.Contains("._tcp")))) Adb.Run(5000, "disconnect", d.Id);
        var models = new Dictionary<string, string>();
        foreach (var d in devices.Where(d => d.State == "device" && !serialOf.ContainsKey(d.Id)))
        {
            string sn = Adb.Run(8000, "-s", d.Id, "shell", "getprop", "ro.serialno").Trim();
            if (!Regex.IsMatch(sn, @"^[\w.\-]+$")) continue;
            serialOf[d.Id] = sn;
            string model = Adb.Run(8000, "-s", d.Id, "shell", "getprop", "ro.product.model").Trim();
            if (model.Length > 0 && model.Length < 60 && !model.Contains("\n") && !model.Contains("\t")) models[sn] = model;
        }
        var online = serialOf.GroupBy(k => k.Value).ToDictionary(g => g.Key, g => g.OrderBy(k => k.Key).First().Key);
        string[] missing, removed;
        lock (gate) { missing = Apply(online, models, devices.Any(d => d.State == "unauthorized")); removed = settings.Removed.ToArray(); }

        // Phones paired earlier (also from a Terminal) are found here too: pairing is stored for this Windows user, not per program.
        foreach (var s in Adb.Services().Where(s => s.Kind == "connect"))
        {
            var m = Regex.Match(s.Name, @"^adb-(.+)-[^-]+$");
            if (!m.Success || online.ContainsKey(m.Groups[1].Value) || removed.Contains(m.Groups[1].Value)) continue;
            bool known = missing.Contains(m.Groups[1].Value); DateTime last;
            if (!known && tried.TryGetValue(s.Address, out last) && (DateTime.UtcNow - last).TotalSeconds < 20) continue;
            tried[s.Address] = DateTime.UtcNow;
            if (Adb.Connect(s.Address)) wake.Set();
        }
    }

    string[] Apply(Dictionary<string, string> online, Dictionary<string, string> models, bool unauthorized)
    {
        bool changed = false; var fresh = new List<Phone>();
        foreach (var sn in online.Keys)
            if (!settings.Removed.Contains(sn) && !settings.Phones.Any(p => p.Serial == sn))
            { settings.Phones.Add(new Phone { Serial = sn, Name = models.ContainsKey(sn) ? models[sn] : "Phone " + (settings.Phones.Count + 1) }); changed = true; }
        foreach (var p in settings.Phones)
        {
            string id; online.TryGetValue(p.Serial, out id);
            if (id != null && p.AdbId == null) fresh.Add(p);
            p.AdbId = id;
            if (p.Name == "New phone" && models.ContainsKey(p.Serial)) { p.Name = models[p.Serial]; changed = true; }
        }
        if (changed)
        {
            foreach (var g in settings.Phones.GroupBy(p => p.Name).Where(g => g.Count() > 1).ToList())
            { int n = 1; foreach (var p in g.Skip(1)) p.Name = p.Name + " (" + (++n) + ")"; }
            Save();
        }
        if (settings.AutoOpen) foreach (var p in fresh.Where(p => !p.IsOpen)) Open(p);
        int ready = settings.Phones.Count(p => p.AdbId != null), all = settings.Phones.Count;
        status = unauthorized ? "A phone is asking for permission. Look at the phone and tap Allow."
            : all == 0 ? "Looking for phones. If Windows asks about network access for adb, choose Allow."
            : ready == all ? (all == 1 ? "Your phone is connected." : (all == 2 ? "Both" : "All " + all) + " phones are connected.")
            : ready + " of " + all + " phones connected. Still looking for the rest.";
        return settings.Phones.Where(p => p.AdbId == null).Select(p => p.Serial).ToArray();
    }

    // Called with the lock held.
    void Open(Phone p)
    {
        if (p.AdbId == null || p.IsOpen) return;
        var wa = Screen.PrimaryScreen.WorkingArea; int slot = settings.Phones.IndexOf(p);   // each phone gets its own place, left to right
        int h = (int)(wa.Height * 0.88), step = h / 2 + 16, x = wa.Left + 12 + slot * step;
        if (x + step > wa.Right) x = wa.Left + 12 + slot * 40;
        var args = new List<string> { "-s", p.AdbId, "--window-title=" + p.Name, "--window-x=" + x, "--window-y=" + (wa.Top + 40),
            "--window-height=" + h, "--no-audio", "--no-mouse-hover" };
        args.AddRange(Qualities[settings.Quality]);
        if (settings.DarkPhone) args.Add("--turn-screen-off");
        var psi = new ProcessStartInfo(Adb.Scrcpy, string.Join(" ", args.Select(Adb.Quote).ToArray()))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Adb.ToolDir, RedirectStandardError = true, RedirectStandardOutput = true };
        psi.EnvironmentVariables["ADB"] = Adb.Exe;
        var log = new StringBuilder();
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Shown = false; p.Started = DateTime.UtcNow;
        DataReceivedEventHandler h2 = (s, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.Contains("Renderer:")) p.Shown = true;
            lock (log) if (log.Length < 20000) log.AppendLine(e.Data);
        };
        proc.OutputDataReceived += h2; proc.ErrorDataReceived += h2;
        // .NET raises Exited while holding a lock on the process, which State() also needs while it holds "gate".
        // Taking "gate" here directly could freeze the app, so the work moves to another thread.
        proc.Exited += (s, e) => Task.Run(() =>
        {
            int exit = 0; try { exit = proc.ExitCode; } catch { }
            Thread.Sleep(200);
            lock (gate) if (stopping.Remove(p.Serial)) { if (p.Reopen && settings.Phones.Contains(p)) Open(p); p.Reopen = false; return; }
            if (exit == 0) return;
            string text; lock (log) text = log.ToString();
            if (exit == 2 || text.Contains("Device disconnected")) { Note(p.Name + " disconnected. It will reconnect when it's back on Wi-Fi."); wake.Set(); return; }
            var errors = text.Split('\n').Where(l => l.Contains("ERROR")).Select(l => l.Trim()).Take(4).ToArray();
            Note("The screen for " + p.Name + " didn't open.\n\n" + string.Join("\n", errors) + "\n\nUnlock the phone and try again. If it keeps happening, send a picture of this message.");
        });
        try { proc.Start(); proc.BeginErrorReadLine(); proc.BeginOutputReadLine(); p.Screen = proc; }
        catch (Exception e) { Note("The screen couldn't open: " + e.Message); }
    }

    void CloseScreen(Phone p)
    {
        if (!p.IsOpen) return;
        stopping.Add(p.Serial);
        try { if (!p.Screen.CloseMainWindow()) p.Screen.Kill(); } catch { }
    }

    // ----- pairing -----
    static string Rand(int n)
    {
        const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var b = new byte[n]; using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b);
        return new string(b.Select(x => abc[x % abc.Length]).ToArray());
    }

    string PairStart()
    {
        var s = new PairSession { Name = "studio-" + Rand(8), Secret = Rand(10) };
        lock (gate) { if (pair != null) pair.Ended = true; pair = s; }
        Task.Run(() =>
        {
            while (!closing && !s.Ended && !s.Done)
            {
                try
                {
                    var found = s.Busy ? new List<MdnsService>() : Adb.Services().Where(x => x.Kind == "pairing").ToList();
                    var mine = found.FirstOrDefault(x => x.Name == s.Name || x.Name.StartsWith(s.Name + " "));
                    var other = found.FirstOrDefault(x => x.Name.StartsWith("adb-"));
                    if (mine != null) DoPair(s, mine.Address, s.Secret);
                    else if (other != null) s.Auto = other.Address;
                }
                catch (Exception e) { s.Message = "Problem: " + e.Message; }
                Thread.Sleep(1000);
            }
        });
        return Qr.Cells("WIFI:T:ADB;S:" + s.Name + ";P:" + s.Secret + ";;");
    }

    void DoPair(PairSession s, string addr, string secret)
    {
        lock (gate) { if (s.Busy || s.Done || s.Ended) return; s.Busy = true; }
        s.Message = "Found the phone. Pairing\u2026";
        string serial = null, msg; bool ok;
        try { ok = Adb.Pair(addr, secret, out serial, out msg); } catch (Exception e) { ok = false; msg = e.Message; }
        if (ok)
        {
            lock (gate)
            {
                if (serial != null)
                {
                    settings.Removed.Remove(serial);
                    if (!settings.Phones.Any(p => p.Serial == serial)) settings.Phones.Add(new Phone { Serial = serial, Name = "New phone" });
                }
                else settings.Removed.Clear();
                Save(); s.Done = true;
            }
            Note("Paired. Connecting\u2026"); wake.Set();
        }
        s.Message = msg; s.Busy = false;
    }

    // ----- requests from the window -----
    static bool ValidAddress(string s)
    {
        var m = Regex.Match(s, @"^(\d{1,3}(?:\.\d{1,3}){3}):(\d{1,5})$"); IPAddress ip;
        return m.Success && IPAddress.TryParse(m.Groups[1].Value, out ip) && int.Parse(m.Groups[2].Value) <= 65535;
    }

    public string Handle(string action, Func<string, string> arg)
    {
        if (action == "pairstart") return PairStart();
        if (action == "connect")
        {
            string a = arg("address"); if (!ValidAddress(a)) return "bad address";
            Task.Run(() =>
            {
                bool ok = false, pairingPort = false;
                try { ok = Adb.Connect(a); if (!ok) pairingPort = Adb.Services().Any(x => x.Kind == "pairing" && x.Address == a); } catch { }
                if (ok) wake.Set();
                else if (pairingPort) Note("That address is from the pairing pop-up. Close the pop-up on the phone and use the \"IP address & Port\" on the main Wireless debugging page. The number after the colon is different.");
                else Note("The phone didn't answer at " + a + ".\n\nCheck that it's on the same Wi-Fi and that you used the main Wireless debugging page, not the pairing pop-up. If it still fails, add the phone again.");
            });
            return "ok";
        }
        string forget = null;
        lock (gate)
        {
            if (action == "pairstop") { if (pair != null) pair.Ended = true; pair = null; return "ok"; }
            if (action == "paircode")
            {
                var s = pair; string c = arg("code"), a = arg("address");
                if (s == null || !Regex.IsMatch(c, @"^\d{6}$") || !ValidAddress(a)) return "bad code";
                Task.Run(() => DoPair(s, a, c)); return "ok";
            }
            if (action == "openall") { foreach (var q in settings.Phones.ToList()) Open(q); return "ok"; }
            if (action == "set")
            {
                bool on = arg("on") == "1";
                if (arg("key") == "quality")
                {
                    if (!Qualities.ContainsKey(arg("on"))) return "bad value";
                    settings.Quality = arg("on"); Save();
                    foreach (var q in settings.Phones.Where(q => q.IsOpen)) { q.Reopen = true; CloseScreen(q); }
                    return "ok";
                }
                if (arg("key") == "autoopen") settings.AutoOpen = on; else if (arg("key") == "dark") settings.DarkPhone = on; else return "bad key";
                Save(); return "ok";
            }
            var p = settings.Phones.FirstOrDefault(x => x.Serial == arg("id"));
            if (p == null) return "no phone";
            if (action == "open") Open(p);
            else if (action == "close") { p.Reopen = false; CloseScreen(p); }
            else if (action == "rename")
            {
                string n = Regex.Replace(arg("name"), @"[\x00-\x1f]", " ").Trim();
                if (n.Length > 0) { p.Name = n.Length > 60 ? n.Substring(0, 60) : n; Save(); }
            }
            else if (action == "remove") { CloseScreen(p); settings.Phones.Remove(p); settings.Removed.Add(p.Serial); Save(); forget = p.AdbId; }
            else return "unknown";
        }
        if (forget != null) Task.Run(() => { try { Adb.Run(5000, "disconnect", forget); } catch { } });
        return "ok";
    }

    static string J(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in s) if (c == '"' || c == '\\') sb.Append('\\').Append(c); else if (c < 32 || c == 0x2028 || c == 0x2029) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c);
        return sb.Append('"').ToString();
    }
    static string B(bool b) { return b ? "true" : "false"; }

    public string State()
    {
        lock (gate)
            return "{\"status\":" + J(status) + ",\"autoopen\":" + B(settings.AutoOpen) + ",\"dark\":" + B(settings.DarkPhone) + ",\"quality\":" + J(settings.Quality)
                + ",\"note\":" + J(note) + ",\"noteId\":" + noteId
                + ",\"pair\":" + J(pair == null ? "" : pair.Message) + ",\"pairAddress\":" + J(pair == null ? "" : pair.Auto) + ",\"paired\":" + B(pair != null && pair.Done)
                + ",\"phones\":[" + string.Join(",", settings.Phones.Select(p => "{\"id\":" + J(p.Serial) + ",\"name\":" + J(p.Name) + ",\"state\":\"" + p.State + "\"}").ToArray()) + "]}";
    }
}

// ---------- the window's page: served only to this computer, at an address with a secret in it ----------
class PageServer
{
    readonly Core core; readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    readonly string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    int live; long lastSeen; public volatile bool EverConnected;
    readonly Stopwatch clock = Stopwatch.StartNew();
    int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
    public string Url { get { return "http://127.0.0.1:" + Port + "/" + token + "/"; } }
    public bool Gone { get { return EverConnected && Thread.VolatileRead(ref live) == 0 && clock.ElapsedMilliseconds - Interlocked.Read(ref lastSeen) > 2500; } }

    public PageServer(Core c)
    {
        core = c; listener.Start();
        new Thread(() => { while (true) { TcpClient k; try { k = listener.AcceptTcpClient(); } catch { return; } new Thread(() => { try { Serve(k); } catch { } finally { k.Close(); } }) { IsBackground = true }.Start(); } }) { IsBackground = true }.Start();
    }

    static string ReadLine(Stream s, ref int budget)
    {
        var sb = new StringBuilder(); int b;
        while ((b = s.ReadByte()) >= 0 && b != '\n') { if (--budget < 0) throw new IOException("too long"); if (b != '\r') sb.Append((char)b); }
        return sb.ToString();
    }

    static void Send(Stream s, string code, string type, byte[] body)
    {
        var h = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n"
            + "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; font-src 'self'; img-src 'self'; connect-src 'self'; frame-ancestors 'none'\r\n\r\n");
        s.Write(h, 0, h.Length); s.Write(body, 0, body.Length); s.Flush();
    }
    static byte[] Res(string name)
    {
        using (var r = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) { var m = new MemoryStream(); r.CopyTo(m); return m.ToArray(); }
    }

    void Serve(TcpClient k)
    {
        k.NoDelay = true; k.ReceiveTimeout = 10000; k.SendTimeout = 10000;
        var s = new BufferedStream(k.GetStream()); int budget = 32768;
        var first = ReadLine(s, ref budget).Split(' '); string line, host = ""; int length = 0;
        while ((line = ReadLine(s, ref budget)) != "")
        {
            int i = line.IndexOf(':'); if (i < 0) continue;
            string n = line.Substring(0, i).ToLowerInvariant(), v = line.Substring(i + 1).Trim();
            if (n == "host") host = v; else if (n == "content-length") int.TryParse(v, out length);
        }
        var o = k.GetStream(); string root = "/" + token + "/";
        if (first.Length < 2 || host != "127.0.0.1:" + Port || !first[1].StartsWith(root, StringComparison.Ordinal)) { Send(o, "404 Not Found", "text/plain", new byte[0]); return; }
        string path = first[1].Substring(root.Length);
        if (first[0] == "POST" && path.StartsWith("api/") && length >= 0 && length < 8192)
        {
            var buf = new byte[length]; for (int at = 0, n; at < length; at += n) if ((n = s.Read(buf, at, length - at)) <= 0) return;
            var form = Encoding.UTF8.GetString(buf).Split('&').Select(x => x.Split('=')).Where(x => x.Length == 2)
                .GroupBy(x => x[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')));
            Send(o, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(core.Handle(path.Substring(4), a => form.ContainsKey(a) ? form[a] : "")));
        }
        else if (first[0] != "GET") Send(o, "405 Method Not Allowed", "text/plain", new byte[0]);
        else if (path == "") Send(o, "200 OK", "text/html; charset=utf-8", Res("ui.html"));
        else if (path == "font.woff2") Send(o, "200 OK", "font/woff2", Res("font.woff2"));
        else if (path == "icon.svg") Send(o, "200 OK", "image/svg+xml", Res("icon.svg"));
        else if (path == "events") Events(o);
        else Send(o, "404 Not Found", "text/plain", new byte[0]);
    }

    // Live updates. This connection also tells us whether the window is still open.
    void Events(Stream o)
    {
        if (!EverConnected) Program.Log("Window connected");
        Interlocked.Increment(ref live); EverConnected = true;
        try
        {
            var h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\nretry: 500\n\n");
            o.Write(h, 0, h.Length); string last = null;
            for (int i = 0; ; i++)
            {
                string now = core.State(), send = now != last ? "data: " + now + "\n\n" : i % 5 == 0 ? ":\n\n" : null; last = now;
                if (send != null) { var b = Encoding.UTF8.GetBytes(send); o.Write(b, 0, b.Length); o.Flush(); }
                Thread.Sleep(200);
            }
        }
        finally { Interlocked.Exchange(ref lastSeen, clock.ElapsedMilliseconds); Interlocked.Decrement(ref live); }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static string FindBrowser()
    {
        string set = Environment.GetEnvironmentVariable("PHOENIX_BROWSER"); if (!string.IsNullOrEmpty(set)) return set;
        foreach (var exe in new[] { "msedge.exe", "chrome.exe" })
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                try
                {
                    using (var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe))
                    { var v = key == null ? null : key.GetValue(null) as string; if (v != null && File.Exists(v.Trim('"'))) return v.Trim('"'); }
                }
                catch { }
            string rel = exe == "msedge.exe" ? @"Microsoft\Edge\Application\msedge.exe" : @"Google\Chrome\Application\chrome.exe";
            foreach (var root in new[] { "ProgramFiles(x86)", "ProgramFiles", "LOCALAPPDATA" })
            { var r = Environment.GetEnvironmentVariable(root); if (r != null && File.Exists(Path.Combine(r, rel))) return Path.Combine(r, rel); }
        }
        return null;
    }

    static void OpenWindow(string url)
    {
        string browser = FindBrowser();
        Log("Browser: " + (browser ?? "default"));
        if (browser != null)
            try
            {
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix", "window");
                Directory.CreateDirectory(data);
                Process.Start(new ProcessStartInfo(browser, "--app=" + url + " --user-data-dir=" + Adb.Quote(data) +
                    " --window-size=940,840 --no-first-run --no-default-browser-check --disable-sync --disable-background-mode --disable-extensions") { UseShellExecute = false });
                return;
            }
            catch (Exception e) { Log("Browser failed: " + e.Message); }
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    // A short record of the last start, to find out why a window didn't appear. It holds no phone details.
    public static void Log(string m)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "log.txt"), DateTime.Now.ToString("HH:mm:ss ") + m + Environment.NewLine);
        }
        catch { }
    }

    [STAThread]
    static void Main()
    {
        try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix", "log.txt")); } catch { }
        Log("Start " + Environment.OSVersion + ", .NET " + Environment.Version);
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Log("Crash: " + e.ExceptionObject);
        try { Run(); }
        catch (Exception e) { Log("Error: " + e); MessageBox.Show("Phoenix couldn't start: " + e.Message, "Phoenix"); }
        Log("End");
    }

    static void Run()
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        bool first;
        // The name from before the rename, so an older copy and this one never run together.
        using (var mutex = new Mutex(true, "PhoneScreensApp", out first))
        {
            // A window that was just closed needs a moment to finish.
            if (!first) try { first = mutex.WaitOne(6000); } catch (AbandonedMutexException) { first = true; }
            if (!first) { MessageBox.Show("Phoenix, or its older version Phone Screens, is already open. Look for it on the taskbar.", "Phoenix"); return; }
            if (!File.Exists(Adb.Exe) || !File.Exists(Adb.Scrcpy))
            { MessageBox.Show("The \"scrcpy\" folder is missing. Keep it in the same folder as this program.", "Phoenix"); return; }
            var core = new Core(); var page = new PageServer(core); core.Start();
            try { OpenWindow(page.Url); }
            catch (Exception e) { MessageBox.Show("The window couldn't open: " + e.Message, "Phoenix"); core.Stop(); return; }
            var wait = Stopwatch.StartNew(); bool retried = false;
            while (!page.Gone)
            {
                Thread.Sleep(300);
                if (!page.EverConnected && !retried && wait.Elapsed.TotalSeconds > 25)
                { retried = true; try { Process.Start(new ProcessStartInfo(page.Url) { UseShellExecute = true }); } catch { } }
                if (!page.EverConnected && wait.Elapsed.TotalSeconds > 90) { MessageBox.Show("The window didn't open. Close this message and try again.", "Phoenix"); break; }
            }
            core.Stop();
            mutex.ReleaseMutex();
        }
    }
}
