// Phoenix: an open-source screen caster for Android phones, over Wi-Fi, on Windows.
// SPDX-License-Identifier: Apache-2.0
// Uses scrcpy and adb (https://github.com/Genymobile/scrcpy) from the "scrcpy" folder beside this program.
using System;
using System.Collections.Concurrent;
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
    public string Serial, Name, Address;   // the address it last answered at
    public string AdbId;            // set while connected
    public Process Screen;
    public Link Link;              // null when the screen was opened without shared control
    public bool Direct;            // the shared-control route failed once, so open it the plain way
    public int Lifts; public bool Lifted, Raised; public DateTime LiftedAt;   // bringing its window to the front once
    public string Title;           // what the window is called now
    public volatile bool Shown;    // the picture has arrived
    public DateTime Started;
    public bool Reopen;            // closed only to apply a new picture setting
    public string State { get { return IsOpen ? (Shown || (DateTime.UtcNow - Started).TotalSeconds > 6 ? "open" : "opening") : AdbId != null ? "ready" : "off"; } }
    public bool Inside;            // shown in Phoenix's own window instead of a scrcpy window
    public Link Starting;          // on its way to being shown inside; there is no process yet
    public bool IsOpen { get { try { return Starting != null || (Screen != null && !Screen.HasExited); } catch { return false; } } }
}

class Settings
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Phoenix");
    static readonly string FilePath = Path.Combine(Dir, "phones.txt");
    public List<Phone> Phones = new List<Phone>();
    public HashSet<string> Removed = new HashSet<string>();
    public bool AutoOpen, DarkPhone, Compare = true, Inside = true;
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
                if (p[0] == "phone" && p.Length >= 3) s.Phones.Add(new Phone { Serial = p[1], Name = p[2], Address = p.Length > 3 && p[3] != "" ? p[3] : null });
                else if (p[0] == "removed" && p.Length >= 2) s.Removed.Add(p[1]);
                else if (p[0] == "autoopen") s.AutoOpen = true;
                else if (p[0] == "dark") s.DarkPhone = true;
                else if (p[0] == "nocompare") s.Compare = false;
                else if (p[0] == "windows") s.Inside = false;
                else if (p[0] == "quality" && p.Length >= 2 && Core.Qualities.ContainsKey(p[1])) s.Quality = p[1];
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return s;
    }

    public void Save()
    {
        var lines = Phones.Select(p => "phone\t" + p.Serial + "\t" + p.Name + "\t" + p.Address).Concat(Removed.Select(r => "removed\t" + r)).ToList();
        if (AutoOpen) lines.Add("autoopen");
        if (DarkPhone) lines.Add("dark");
        if (!Compare) lines.Add("nocompare");
        if (!Inside) lines.Add("windows");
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

// ---------- shared control ----------
// scrcpy reaches a phone through an adb tunnel. Phoenix sits in the middle of that tunnel, so it can read the clicks and
// typing scrcpy sends to one phone and repeat them on the others. Formats are from scrcpy 5.2 (control_msg.c, demuxer.c).
class Link
{
    readonly Hub hub; readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    readonly BlockingCollection<byte[]> toDevice = new BlockingCollection<byte[]>();
    readonly Dictionary<string, Held> held = new Dictionary<string, Held>();   // finger or key that is down -> who got it
    readonly List<TcpClient> sockets = new List<TcpClient>();
    TcpClient control; volatile bool closed;
    public readonly int TunnelPort, AdbPort;
    public volatile bool Confirmed, Ready;
    volatile int width, height;
    class Held { public Link[] Others; public byte[] Release; }

    public readonly bool Inside; public Action OnPicture = () => { };
    readonly List<Viewer> viewers = new List<Viewer>(); byte[] session, config; DateTime asked = DateTime.MinValue;
    public bool Closed { get { return closed; } }

    public Link(Hub h, bool inside)
    {
        hub = h; Inside = inside; if (!inside) listener.Start(); TunnelPort = inside ? 0 : ((IPEndPoint)listener.LocalEndpoint).Port;
        var free = new TcpListener(IPAddress.Loopback, 0); free.Start(); AdbPort = ((IPEndPoint)free.LocalEndpoint).Port; free.Stop();
        if (!inside) Run(Accept);
    }
    static void Run(Action a) { new Thread(() => { try { a(); } catch { } }) { IsBackground = true }.Start(); }

    TcpClient Track(TcpClient c)
    {
        c.NoDelay = true;
        lock (sockets) { if (closed) { c.Close(); throw new IOException("closed"); } sockets.Add(c); }
        return c;
    }
    TcpClient Dial() { var c = new TcpClient(AddressFamily.InterNetwork); c.Connect(IPAddress.Loopback, AdbPort); return Track(c); }

    void Accept()
    {
        while (true)
        {
            var client = Track(listener.AcceptTcpClient());
            if (Confirmed) { Control(client); listener.Stop(); return; }
            // Until the phone is listening, adb drops the connection and scrcpy tries again.
            try { Video(client, Dial()); } catch { client.Close(); }
        }
    }

    // The first connection carries the picture. It starts with one byte that says the phone is there.
    void Video(TcpClient client, TcpClient device)
    {
        var from = device.GetStream(); var to = client.GetStream();
        int first = from.ReadByte();
        if (first < 0) { device.Close(); client.Close(); return; }
        control = Dial();          // the phone expects the control connection next; open it before scrcpy removes the tunnel
        Confirmed = true;
        to.WriteByte((byte)first);
        Run(() => { try { Picture(from, to); } finally { Close(); } });
        Run(() => { try { var b = new byte[64]; while (to.Read(b, 0, b.Length) > 0) { } } finally { Close(); } });
    }

    // Passes the picture through untouched, and notes its size each time it changes.
    void Picture(Stream from, Stream to)
    {
        var buf = new byte[65536];
        Copy(from, to, buf, 68);                                    // phone name, codec
        while (true)
        {
            Fill(from, buf, 0, 12); to.Write(buf, 0, 12);
            if ((buf[0] & 0x80) != 0) { width = I32(buf, 4); height = I32(buf, 8); }
            else Copy(from, to, buf, I32(buf, 8));
        }
    }

    void Control(TcpClient client)
    {
        var fromPhone = control.GetStream(); var fromPc = new BufferedStream(client.GetStream(), 8192); var toPc = client.GetStream();
        Run(() => { try { var b = new byte[65536]; int n; while ((n = fromPhone.Read(b, 0, b.Length)) > 0) toPc.Write(b, 0, n); } finally { Close(); } });
        Run(() => { try { foreach (var m in toDevice.GetConsumingEnumerable()) fromPhone.Write(m, 0, m.Length); } finally { Close(); } });
        Ready = true; hub.Add(this);
        Run(() =>
        {
            try
            {
                while (true)
                {
                    var m = ReadMessage(fromPc);
                    if (m == null) break;
                    Send(m);
                    Repeat(m);
                }
            }
            finally { Close(); }
        });
    }

    // ----- shown inside Phoenix's window: no scrcpy window, the page draws the picture and sends the clicks -----
    // Called once the phone has been told to start. Returns false when it never answers.
    public bool Dialled(Func<bool> waiting)
    {
        TcpClient video = null;
        for (var t = Stopwatch.StartNew(); t.Elapsed.TotalSeconds < 15 && waiting() && !closed; Thread.Sleep(80))
            try
            {
                video = Dial(); video.ReceiveTimeout = 5000;
                if (video.GetStream().ReadByte() >= 0) break;
                video.Close(); video = null;
            }
            catch { if (video != null) video.Close(); video = null; }
        if (video == null) return false;
        video.ReceiveTimeout = 0; control = Dial(); Confirmed = true;
        var from = video.GetStream(); var phone = control.GetStream();
        Run(() => { try { Frames(from); } finally { Close(); } });
        Run(() => { try { Replies(phone); } finally { Close(); } });
        Run(() => { try { foreach (var m in toDevice.GetConsumingEnumerable()) phone.Write(m, 0, m.Length); } finally { Close(); } });
        Ready = true; hub.Add(this);
        return true;
    }

    void Frames(Stream from)
    {
        Fill(from, new byte[68], 0, 68);                            // phone name, codec
        var head = new byte[12];
        while (true)
        {
            Fill(from, head, 0, 12); bool size = (head[0] & 0x80) != 0; int n = size ? 0 : I32(head, 8);
            if (n < 0 || n > 1 << 25) throw new IOException("bad picture size");
            var f = new byte[12 + n]; Array.Copy(head, f, 12); Fill(from, f, 12, n);
            lock (viewers)
            {
                if (size) { width = I32(head, 4); height = I32(head, 8); session = f; config = null; }
                else if ((head[0] & 0x40) != 0) config = f;
                foreach (var v in viewers) if (!v.Offer(f)) Fresh();
            }
            if (!size && (head[0] & 0x40) == 0) OnPicture();
        }
    }

    // What the phone sends back. Text copied there goes to the window, so it can be pasted on the computer.
    void Replies(Stream from)
    {
        while (true)
        {
            int type = from.ReadByte(); var n = new byte[8]; if (type < 0) return;
            if (type == 0)
            {
                Fill(from, n, 0, 4); int len = I32(n, 0); if (len < 0 || len > 1 << 18) throw new IOException("bad length");
                var text = new byte[len]; Fill(from, text, 0, len);
                if (hub.Lead == this) lock (viewers) foreach (var v in viewers) v.Say(text);
            }
            else if (type == 1) Fill(from, n, 0, 8);
            else if (type == 2) { Fill(from, n, 0, 4); int len = U16(n, 2); Fill(from, new byte[len], 0, len); }
            else throw new IOException("unknown reply " + type);
        }
    }

    // Asks for a complete picture, which a window needs when it opens or has fallen behind.
    void Fresh() { lock (viewers) { if ((DateTime.UtcNow - asked).TotalSeconds < 1) return; asked = DateTime.UtcNow; } Send(new byte[] { 17 }); }

    public void Watch(Viewer v)
    {
        lock (viewers) { if (closed) { v.Close(); return; } if (session != null) v.Offer(session); if (config != null) v.Offer(config); viewers.Add(v); asked = DateTime.MinValue; }
        Fresh();
    }
    public void Unwatch(Viewer v) { lock (viewers) viewers.Remove(v); }

    // One click, key or text from the window, already in scrcpy's own format. Anything else is refused.
    public void FromPage(byte[] m)
    {
        if (m.Length == 1 && m[0] == 17) { Fresh(); return; }
        if (m.Length == 0 || (m[0] > 7 && m[0] != 9 && m[0] != 11) || m[0] == 7 + 1) throw new IOException("not allowed");
        var s = new MemoryStream(m); if (ReadMessage(s) == null || s.Position != m.Length) throw new IOException("bad message");
        if (m[0] == 2 || m[0] == 3) { int at = m[0] == 2 ? 18 : 9; if (U16(m, at) != width || U16(m, at + 2) != height) { if (m[0] == 3 || m[1] == 0) return; Put32(m, at, width << 16 | height); } }
        lock (held) { Send(m); Repeat(m); }
    }
    public void Dark() { Send(new byte[] { 10, 0 }); }

    void Send(byte[] m) { try { toDevice.Add(m); } catch (InvalidOperationException) { } }

    // Sizes of every message scrcpy 5.2 can send. An unknown one ends the connection: guessing could send wrong clicks.
    static byte[] ReadMessage(Stream s)
    {
        int type = s.ReadByte(); if (type < 0) return null;
        var m = new MemoryStream(); m.WriteByte((byte)type);
        switch (type)
        {
            case 0: More(s, m, 13); break;                                      // key
            case 1: case 22: More(s, m, Big(More(s, m, 4))); break;             // text, file to scan
            case 2: More(s, m, 31); break;                                      // touch
            case 3: More(s, m, 20); break;                                      // scroll
            case 4: case 8: case 10: case 18: More(s, m, 1); break;             // back, read clipboard, phone screen on/off, torch
            case 5: case 6: case 7: case 11: case 15: case 17: case 19: case 20: break;
            case 9: More(s, m, 9); More(s, m, Big(More(s, m, 4))); break;       // set clipboard
            case 12: More(s, m, 6); More(s, m, Big(More(s, m, 1))); More(s, m, Big(More(s, m, 2))); break;
            case 13: More(s, m, 2); More(s, m, Big(More(s, m, 2))); break;
            case 14: More(s, m, 2); break;
            case 16: More(s, m, Big(More(s, m, 1))); break;
            case 21: More(s, m, 4); break;
            default: throw new IOException("unknown message " + type);
        }
        return m.ToArray();
    }

    void Repeat(byte[] m)
    {
        if (m[0] <= 7 && !(m[0] == 2 && (m[1] == 7 || m[1] == 2))) hub.Input(this);
        switch (m[0])
        {
            case 0: Press("key" + I32(m, 2), m, m[1], 1); break;
            case 4: Press("back", m, m[1], 1); break;
            case 2:
                if (m[1] <= 3) Press("finger" + BitConverter.ToInt64(m, 2), m, m[1], 1);   // down, up, move, cancel; not hovering
                break;
            case 9:
                if (m[9] == 0) break;                                           // only when pasting
                var paste = (byte[])m.Clone(); Array.Clear(paste, 1, 8);        // no reply wanted
                foreach (var o in hub.Others(this)) o.Send(paste);
                break;
            case 1: case 3: case 5: case 6: case 7: case 11:
                foreach (var o in hub.Others(this)) Forward(o, m);
                break;
        }
    }

    // Whoever got the press also gets the release, even if shared control is switched off in between.
    void Press(string what, byte[] m, int action, int up)
    {
        Held h; held.TryGetValue(what, out h);
        if (action == 0 && h == null)
        {
            var others = hub.Others(this).Where(o => m[0] != 2 || SameWay(o)).ToArray();
            if (others.Length == 0) return;
            held[what] = h = new Held { Others = others };
        }
        if (h == null) return;
        h.Release = (byte[])m.Clone(); h.Release[1] = (byte)up;
        foreach (var o in h.Others) if (action != 2 || o.toDevice.Count < 100) Forward(o, m);
        if (action == 1 || action == 3) held.Remove(what);
    }

    bool SameWay(Link o)
    {
        if (width == 0 || o.width == 0) return false;
        if ((width > height) == (o.width > o.height)) return true;
        hub.Turned(); return false;
    }

    // The same place on the other phone: positions are scaled to its picture, which it checks.
    void Forward(Link o, byte[] m)
    {
        int at = m[0] == 2 ? 10 : m[0] == 3 ? 1 : -1;
        if (at < 0) { o.Send(m); return; }
        int w = U16(m, at + 8), h = U16(m, at + 10), ow = o.width, oh = o.height;
        if (w == 0 || h == 0 || ow == 0 || oh == 0 || (m[0] == 3 && !SameWay(o))) return;
        var c = (byte[])m.Clone();
        Put32(c, at, (int)Math.Round((double)I32(m, at) * ow / w)); Put32(c, at + 4, (int)Math.Round((double)I32(m, at + 4) * oh / h));
        c[at + 8] = (byte)(ow >> 8); c[at + 9] = (byte)ow; c[at + 10] = (byte)(oh >> 8); c[at + 11] = (byte)oh;
        o.Send(c);
    }

    public void Close()
    {
        lock (sockets) { if (closed) return; closed = true; }
        Ready = false; hub.Remove(this);
        try { listener.Stop(); } catch { }
        Viewer[] seen; lock (viewers) { seen = viewers.ToArray(); viewers.Clear(); } foreach (var v in seen) v.Close();
        try { foreach (var h in held.Values.ToArray()) foreach (var o in h.Others) Forward(o, h.Release); } catch { }
        toDevice.CompleteAdding();
        lock (sockets) foreach (var s in sockets) try { s.Close(); } catch { }
    }

    static int I32(byte[] b, int i) { return b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]; }
    static int U16(byte[] b, int i) { return b[i] << 8 | b[i + 1]; }
    static void Put32(byte[] b, int i, int v) { b[i] = (byte)(v >> 24); b[i + 1] = (byte)(v >> 16); b[i + 2] = (byte)(v >> 8); b[i + 3] = (byte)v; }
    static int Big(byte[] b) { int v = 0; foreach (byte x in b) v = v << 8 | x; if (v < 0 || v > 1 << 18) throw new IOException("bad length"); return v; }
    static byte[] More(Stream s, MemoryStream m, int n) { var b = new byte[n]; Fill(s, b, 0, n); m.Write(b, 0, n); return b; }
    static void Fill(Stream s, byte[] b, int at, int n) { while (n > 0) { int r = s.Read(b, at, n); if (r <= 0) throw new EndOfStreamException(); at += r; n -= r; } }
    static void Copy(Stream from, Stream to, byte[] buf, int n)
    {
        while (n > 0) { int r = from.Read(buf, 0, Math.Min(n, buf.Length)); if (r <= 0) throw new EndOfStreamException(); to.Write(buf, 0, r); n -= r; }
    }
}

// One phone's picture on its way to the window, over a WebSocket. When the window falls behind, old pictures are
// dropped up to the next complete one, so it never lags further and further.
class Viewer
{
    readonly Stream to; readonly TcpClient socket; readonly Queue<KeyValuePair<int, byte[]>> queue = new Queue<KeyValuePair<int, byte[]>>(); bool closed, skip; int pictures;
    public Viewer(TcpClient c) { socket = c; to = c.GetStream(); new Thread(Pump) { IsBackground = true }.Start(); }

    void Put(int kind, byte[] b) { queue.Enqueue(new KeyValuePair<int, byte[]>(kind, b)); Monitor.Pulse(queue); }
    // False when a complete picture is needed.
    public bool Offer(byte[] f)
    {
        bool picture = (f[0] & 0xC0) == 0, whole = picture && (f[0] & 0x20) != 0;
        lock (queue)
        {
            if (closed) return true;
            if (!picture) { Put(2, f); return true; }
            if (whole) skip = false; else if (!skip && pictures > 20) skip = true;
            if (skip) return false;
            pictures++; Put(2, f); return true;
        }
    }
    public void Say(byte[] text) { lock (queue) if (!closed) Put(1, text); }
    public void Pong(byte[] b) { lock (queue) if (!closed) Put(10, b); }
    public void Close() { lock (queue) { closed = true; Monitor.Pulse(queue); } try { socket.Close(); } catch { } }

    void Pump()
    {
        try
        {
            while (true)
            {
                KeyValuePair<int, byte[]> x;
                lock (queue) { while (queue.Count == 0 && !closed) Monitor.Wait(queue); if (closed) return; x = queue.Dequeue(); if (x.Key == 2 && (x.Value[0] & 0xC0) == 0) pictures--; }
                int n = x.Value.Length; var h = new List<byte> { (byte)(0x80 | x.Key) };
                if (n < 126) h.Add((byte)n); else if (n < 65536) { h.Add(126); h.Add((byte)(n >> 8)); h.Add((byte)n); }
                else { h.Add(127); for (int i = 7; i >= 0; i--) h.Add((byte)((long)n >> (8 * i))); }
                var all = new byte[h.Count + n]; h.CopyTo(all); Buffer.BlockCopy(x.Value, 0, all, h.Count, n);
                to.Write(all, 0, all.Length);
            }
        }
        catch { }
        finally { Close(); }
    }

    // Reads what the window sends until it closes. Every message fits in one frame.
    public void Listen(Stream from, Action<byte[]> got)
    {
        while (true)
        {
            int a = from.ReadByte(), b = from.ReadByte(); if (b < 0 || (a & 0xF) == 8) return;
            if ((b & 0x80) == 0 || (a & 0x80) == 0) throw new IOException("bad frame");
            long n = b & 0x7F; int more = n == 126 ? 2 : n == 127 ? 8 : 0; if (more > 0) { n = 0; foreach (byte x in Take(from, more)) n = n << 8 | x; }
            if (n < 0 || n > (1 << 18) + 64) throw new IOException("too long");
            var mask = Take(from, 4); var m = Take(from, (int)n); for (int i = 0; i < m.Length; i++) m[i] ^= mask[i & 3];
            if ((a & 0xF) == 2) got(m); else if ((a & 0xF) == 9) Pong(m);
        }
    }
    static byte[] Take(Stream s, int n) { var b = new byte[n]; for (int at = 0, r; at < n; at += r) if ((r = s.Read(b, at, n - at)) <= 0) throw new EndOfStreamException(); return b; }
}

class Hub
{
    readonly List<Link> links = new List<Link>();
    volatile bool together; public volatile bool Paused; DateTime turned;
    public volatile Func<bool> Watched = () => false;      // is Phoenix's own window open?
    // Never on without its switch in sight: it stops the moment the window closes, and only a quick reload brings it back.
    public bool Together { get { return together && Watched(); } set { together = value; } }
    public volatile Link Lead;                 // the phone that was last clicked or typed on
    public int Inputs;                         // goes up with every click and key, so a check can tell it's out of date
    public volatile string CheckName;          // the phone to look at, while there's a mismatch
    public volatile bool MatchAgain;
    public DateTime LastInput = DateTime.MinValue;
    public void Input(Link l) { Lead = l; LastInput = DateTime.UtcNow; Interlocked.Increment(ref Inputs); }
    public void Resume() { Paused = false; CheckName = null; MatchAgain = false; }
    public bool On { get { return Together && !Paused; } }
    public void Add(Link l) { lock (links) links.Add(l); }
    public void Remove(Link l) { lock (links) links.Remove(l); }
    public Link[] Others(Link me) { if (!On) return new Link[0]; lock (links) return links.Where(l => l != me && l.Ready).ToArray(); }
    public int Count { get { lock (links) return links.Count; } }
    public int Windows { get { lock (links) return links.Count(l => !l.Inside); } }
    public void Turned() { turned = DateTime.UtcNow; }
    public bool JustTurned { get { return (DateTime.UtcNow - turned).TotalSeconds < 5; } }
}

// ---------- do the phones still show the same thing? ----------
// Compares which app and page is open, then the page's building blocks: which buttons and areas exist, and where.
// Words and pictures are ignored, because each phone has its own chats and names. The one exception is the box being typed in.
// Everything is compared in memory and nothing is kept.
class Page
{
    public const string Looks = "its page looks different";
    public string App = "", Where = "", Typed; public Dictionary<string, List<float[]>> Parts;

    // Which app and window has the focus. Null while the phone is between pages.
    public static Page Focus(string adbId, string home)
    {
        string o = Adb.Run(5000, "-s", adbId, "shell", "dumpsys window | grep -E 'mCurrentFocus|mFocusedApp'");
        var p = new Page();
        foreach (Match m in Regex.Matches(o, @"mFocusedApp=.*?\su\d+\s([\w.]+)/([\w.$]+)")) { p.App = m.Groups[1].Value; p.Where = m.Groups[2].Value.Replace(p.App, ""); }
        string focus = null;
        foreach (Match m in Regex.Matches(o, @"mCurrentFocus=Window\{\S+\s+u\d+\s+([^}]+)\}")) focus = m.Groups[1].Value.Trim();
        if (focus == null) return null;
        if (p.App == home) { p.App = "home screen"; p.Where = ""; }
        if (!focus.Contains("/")) p.Where += " + " + Regex.Replace(focus, @"[\d:]+", "");      // pop-up, notification shade, lock screen
        return p;
    }

    public static string Home(string adbId)
    {
        var m = Regex.Match(Adb.Run(5000, "-s", adbId, "shell", "cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.HOME"), @"^([\w.]+)/", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value : "";
    }

    static string Attr(string node, string name) { var m = Regex.Match(node, " " + name + "=\"([^\"]*)\""); return m.Success ? m.Groups[1].Value : ""; }

    // Adds the building blocks. Leaves Parts empty when the phone can't say, for example while a video plays.
    public void Read(string adbId)
    {
        const string file = "/data/local/tmp/phoenix-page.xml";
        string xml = Adb.Run(9000, "-s", adbId, "shell", "uiautomator dump --compressed " + file + " >/dev/null 2>&1 && cat " + file + "; rm -f " + file);
        var nodes = Regex.Matches(xml, "<node [^>]*>"); float w = 0, h = 0;
        var parts = new Dictionary<string, List<float[]>>();
        foreach (Match n in nodes)
        {
            var b = Regex.Match(Attr(n.Value, "bounds"), @"\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]"); if (!b.Success) continue;
            float x1 = int.Parse(b.Groups[1].Value), y1 = int.Parse(b.Groups[2].Value), x2 = int.Parse(b.Groups[3].Value), y2 = int.Parse(b.Groups[4].Value);
            w = Math.Max(w, x2); h = Math.Max(h, y2);
            string pkg = Attr(n.Value, "package"); if (pkg == "com.android.systemui" || Regex.IsMatch(pkg, "inputmethod|keyboard|honeyboard|swiftkey")) continue;
            string id = Attr(n.Value, "resource-id"), cls = Attr(n.Value, "class");
            if (Attr(n.Value, "focused") == "true" && cls.EndsWith("EditText") && Attr(n.Value, "password") != "true") Typed = Attr(n.Value, "text").Trim();
            if (id == "" && Attr(n.Value, "clickable") != "true") continue;
            string key = id != "" ? id : cls; List<float[]> at;
            if (!parts.TryGetValue(key, out at)) parts[key] = at = new List<float[]>();
            at.Add(new[] { (x1 + x2) / 2, (y1 + y2) / 2 });
        }
        if (w == 0 || h == 0 || parts.Count < 4) return;
        foreach (var at in parts.Values) foreach (var c in at) { c[0] /= w; c[1] /= h; }
        Parts = parts;
    }

    // Null when they match, otherwise what differs in plain words.
    public static string Difference(Page lead, Page other)
    {
        if (lead.App != other.App) return "it has a different app open";
        if (lead.Where != other.Where) return "it's on a different page or has a pop-up";
        if (lead.Parts == null || other.Parts == null) return null;
        if (lead.Typed != null && other.Typed != null && lead.Typed != other.Typed) return "the typed text is different";
        float same = 0, all = 0;
        foreach (var k in lead.Parts.Keys.Union(other.Parts.Keys))
        {
            all++;
            List<float[]> a, b; if (!lead.Parts.TryGetValue(k, out a) || !other.Parts.TryGetValue(k, out b)) continue;
            // A part that exists once should also be in about the same place, or clicks would miss it.
            same += a.Count == 1 && b.Count == 1 && Math.Abs(a[0][0] - b[0][0]) + Math.Abs(a[0][1] - b[0][1]) > 0.15f ? 0.3f : 1f;
        }
        return same / all < 0.7f ? Looks : null;
    }
}

// ---------- floating pause button ----------
// Stays above the phone windows while shared control is on, without taking the keyboard away from them.
class FloatButton : Form
{
    readonly Hub hub; readonly Action changed; readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15 };
    readonly float scale; Point down, origin; bool pressed, dragged, placed; float mix, squeeze; DateTime last = DateTime.UtcNow;
    static readonly Color Live = Color.FromArgb(0, 107, 102), LiveText = Color.FromArgb(225, 255, 252), Held = Color.FromArgb(250, 200, 79), HeldText = Color.FromArgb(89, 66, 0), Alert = Color.FromArgb(172, 52, 52);

    FloatButton(Hub h, Action onChange)
    {
        hub = h; changed = onChange;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
        Text = "Phoenix pause button"; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; Cursor = Cursors.Hand; Size = new Size(S(260), S(64)); Location = new Point(-4000, -4000);
        Font = new Font("Segoe UI", 12f, FontStyle.Bold); AccessibleName = "Pause or resume shared control";
        timer.Tick += (s, e) => Step(); timer.Start();
    }
    int S(float v) { return (int)Math.Round(v * scale); }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80; return p; } }   // no focus, no Alt+Tab entry

    public static void Start(Hub hub, Action changed)
    {
        var t = new Thread(() =>
        {
            try { var f = new FloatButton(hub, changed); f.CreateHandle(); Application.Run(new ApplicationContext()); GC.KeepAlive(f); }
            catch (ThreadAbortException) { }
            catch (Exception e) { Program.Log("Floating button: " + e.Message); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start();
    }

    void Step()
    {
        bool want = hub.Together && hub.Windows > 0;     // the main window has its own button for phones shown inside
        if (want && !Visible)
        {
            if (!placed)
            {
                // Just right of the phone windows, where there's room.
                var wa = Screen.PrimaryScreen.WorkingArea; int step = (int)(wa.Height * 0.88) / 2 + 16;
                Location = new Point(Math.Min(wa.Left + 24 + hub.Count * step * 11 / 10, wa.Right - Width - S(24)), wa.Top + (wa.Height - Height) / 2); placed = true;
            }
            mix = hub.Paused ? 1 : 0; Show();
        }
        else if (!want && Visible) Hide();
        if (!Visible) { timer.Interval = 150; last = DateTime.UtcNow; return; }
        timer.Interval = 15;
        float dt = Math.Min(0.05f, (float)(DateTime.UtcNow - last).TotalSeconds); last = DateTime.UtcNow;
        float m = mix + ((hub.Paused ? 1 : 0) - mix) * Math.Min(1, dt * 14), q = squeeze + ((pressed ? 1 : 0) - squeeze) * Math.Min(1, dt * 22);
        if (Math.Abs(m - mix) > 0.002 || Math.Abs(q - squeeze) > 0.002 || Region == null) { mix = m; squeeze = q; Shape(); Invalidate(); }
        string now = Words(); if (now != words) { words = now; Invalidate(); }
    }

    string words;
    string Words() { string c = hub.CheckName; return !hub.Paused ? "Pause sharing" : c == null ? "Resume sharing" : hub.MatchAgain ? "They match, resume" : "Check " + c; }

    // Round when idle, squarer while pressed or paused, like the buttons in the main window.
    System.Drawing.Drawing2D.GraphicsPath Outline()
    {
        float r = Height / 2f - Height * 0.22f * Math.Max(mix, squeeze), d = r * 2; var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(0, 0, d, d, 180, 90); p.AddArc(Width - d, 0, d, d, 270, 90); p.AddArc(Width - d, Height - d, d, d, 0, 90); p.AddArc(0, Height - d, d, d, 90, 90); p.CloseFigure(); return p;
    }
    void Shape() { using (var p = Outline()) { var old = Region; Region = new Region(p); if (old != null) old.Dispose(); } }
    static Color Blend(Color a, Color b, float t) { return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; bool paused = hub.Paused;
        bool check = paused && hub.CheckName != null && !hub.MatchAgain;
        g.Clear(check ? Alert : Blend(Live, Held, mix));
        using (var ink = new SolidBrush(check ? Color.White : Blend(LiveText, HeldText, mix)))
        {
            float x = S(26), y = Height / 2f, u = S(10);
            if (paused) g.FillPolygon(ink, new[] { new PointF(x, y - u), new PointF(x + u * 1.7f, y), new PointF(x, y + u) });
            else { g.FillRectangle(ink, x, y - u, u * 0.6f, u * 2); g.FillRectangle(ink, x + u * 1.1f, y - u, u * 0.6f, u * 2); }
            var f = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
            g.DrawString(Words(), Font, ink, new RectangleF(S(56), 0, Width - S(60), Height), f);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button != MouseButtons.Left) return; pressed = true; dragged = false; down = Control.MousePosition; origin = Location; }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!pressed) return;
        var p = Control.MousePosition; int dx = p.X - down.X, dy = p.Y - down.Y;
        if (dragged || Math.Abs(dx) + Math.Abs(dy) > S(6)) { dragged = true; Location = new Point(origin.X + dx, origin.Y + dy); }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!pressed) return; pressed = false;
        if (!dragged) { if (hub.Paused) hub.Resume(); else hub.Paused = true; changed(); }
    }
    protected override void OnFormClosing(FormClosingEventArgs e) { if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true; base.OnFormClosing(e); }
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
    readonly Dictionary<string, DateTime> offline = new Dictionary<string, DateTime>();   // watcher thread only
    int redialing; DateTime redialed = DateTime.MinValue;
    readonly HashSet<string> stopping = new HashSet<string>();
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    volatile bool closing;
    string status = "Starting\u2026", note = ""; int noteId;
    PairSession pair;
    readonly Hub hub = new Hub();

    class PairSession { public string Name, Secret, Message = "Waiting for the phone\u2026", Auto = ""; public volatile bool Busy, Done, Ended; }

    public bool AnyOpen { get { lock (gate) return settings.Phones.Any(p => p.IsOpen); } }
    public void WindowClosed()
    {
        hub.Together = false; wake.Set();
        lock (gate) foreach (var p in settings.Phones.Where(p => p.Inside)) CloseScreen(p);       // nothing is left to show them
    }
    bool cantShow;        // this browser can't play the phones' pictures, so they open in their own windows

    public Link Shown(string serial) { lock (gate) { var p = settings.Phones.FirstOrDefault(x => x.Serial == serial); return p != null && p.Inside && p.IsOpen ? p.Link : null; } }

    // Called with the lock held. Does what scrcpy does to start its part on the phone, then lets the page take over.
    void OpenInside(Phone p)
    {
        Link link; try { link = new Link(hub, true); } catch { p.Inside = false; OpenWindow(p); return; }
        string id = p.AdbId, scid; bool dark = settings.DarkPhone; var b = new byte[4]; using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b);
        scid = (BitConverter.ToInt32(b, 0) & 0x7FFFFFFF).ToString("x8");
        string options = string.Join(" ", Qualities[settings.Quality].Select(a => a.Substring(2).Replace('-', '_').Replace("4M", "4000000").Replace("6M", "6000000").Replace("8M", "8000000")).ToArray());
        p.Inside = true; p.Starting = link; p.Link = link; p.Shown = false; p.Started = DateTime.UtcNow;
        link.OnPicture = () => { if (!p.Shown && p.Link == link) { p.Shown = true; wake.Set(); } };
        Task.Run(() =>
        {
            string said = ""; Process proc = null; bool ok = false; Func<bool> wanted = () => p.Starting == link;
            try
            {
                string tcp = "tcp:" + link.AdbPort;
                said = Adb.Run(20000, "-s", id, "push", Path.Combine(Adb.ToolDir, "scrcpy-server"), "/data/local/tmp/scrcpy-server.jar");
                if (wanted()) said += Adb.Run(8000, "-s", id, "forward", tcp, "localabstract:scrcpy_" + scid);
                if (wanted())
                {
                    var log = new StringBuilder();
                    proc = new Process { StartInfo = new ProcessStartInfo(Adb.Exe, "-s " + Adb.Quote(id) + " shell CLASSPATH=/data/local/tmp/scrcpy-server.jar app_process / com.genymobile.scrcpy.Server 5.2 scid=" + scid
                        + " log_level=info audio=false tunnel_forward=true " + options)
                        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Adb.ToolDir, RedirectStandardError = true, RedirectStandardOutput = true } };
                    DataReceivedEventHandler h = (s, e) => { if (e.Data != null) lock (log) if (log.Length < 20000) log.AppendLine(e.Data); };
                    proc.OutputDataReceived += h; proc.ErrorDataReceived += h; proc.Start(); proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
                    ok = link.Dialled(() => wanted() && !proc.HasExited);
                    lock (log) said += log;
                }
                Adb.Run(5000, "-s", id, "forward", "--remove", tcp);        // the open connections stay
            }
            catch (Exception e) { said += e.Message; }
            bool keep;
            lock (gate) { keep = ok && wanted(); if (keep) { p.Screen = proc; p.Starting = null; } }
            if (keep)
            {
                if (dark) link.Dark();
                try { while (!proc.HasExited && !link.Closed) Thread.Sleep(100); } catch { }
            }
            link.Close();
            // The phone's side ends by itself once the connection is gone, and puts the phone's settings back.
            try { if (proc != null && !proc.WaitForExit(1500)) proc.Kill(); } catch { }
            lock (gate)
            {
                bool asked = stopping.Remove(p.Serial); if (p.Link != link) return;
                if (p.Starting == link) p.Starting = null;
                p.Link = null; p.Screen = null; p.Inside = false; p.Shown = false;
                if (asked || closing) { if (p.Reopen && settings.Phones.Contains(p)) Open(p); p.Reopen = false; return; }
                if (!settings.Phones.Contains(p)) return;
                if (keep) { Note(p.Name + " disconnected. It will reconnect when it's back on Wi-Fi."); wake.Set(); return; }
                Program.Log("Inside didn't start: " + string.Join(" / ", said.Split('\n').Where(l => l.Contains("ERROR") || l.Contains("error")).Select(l => l.Trim().Replace(id, "phone")).Take(3).ToArray()));
                if (p.AdbId != null) { OpenWindow(p); Note(p.Name + " is opening in its own window instead."); }
            }
        });
    }
    void Open(Phone p)
    {
        if (p.AdbId == null || p.IsOpen) return;
        if (settings.Inside && !cantShow) OpenInside(p); else OpenWindow(p);
    }
    public void WatchedBy(Func<bool> window) { hub.Watched = window; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetWindowText(IntPtr w, string text);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr w, uint which);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr w);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr w, int index);

    // Windows opens a phone's window behind the one in use. Keeping it above everything for a moment, without taking the
    // keyboard, lifts it. Then this checks that it stayed in front, and tries again if not.
    static void Raise(Phone p)
    {
        const uint keep = 0x13; var top = new IntPtr(-1); var normal = new IntPtr(-2);   // don't move, resize or activate
        if (p.Lifted && (DateTime.UtcNow - p.LiftedAt).TotalSeconds < 1) return;
        p.Screen.Refresh(); var w = p.Screen.MainWindowHandle; if (w == IntPtr.Zero) return;
        if (!p.Lifted)
        {
            p.Lifts++;
            SetWindowPos(w, top, 0, 0, 0, 0, keep); p.Lifted = true; p.LiftedAt = DateTime.UtcNow; return;
        }
        SetWindowPos(w, normal, 0, 0, 0, 0, keep); p.Lifted = false;
        // Now it should be above the window in use. Windows that always stay on top don't count.
        var front = GetForegroundWindow(); bool behind = false;
        if (front != IntPtr.Zero && front != w && !IsIconic(front) && (GetWindowLong(front, -20) & 8) == 0)
            for (var above = GetWindow(w, 3); above != IntPtr.Zero; above = GetWindow(above, 3)) if (above == front && IsWindowVisible(front)) { behind = true; break; }
        if (behind && p.Lifts < 4) return;
        p.Raised = true; if (p.Lifts > 1) Program.Log("Phone window lifted " + p.Lifts + " times" + (behind ? ", still behind" : ""));
    }

    // The phones' own windows also say when shared control is on.
    void Titles()
    {
        Phone[] open; lock (gate) open = settings.Phones.Where(p => p.IsOpen && p.Shown && !p.Inside).ToArray();
        foreach (var p in open)
        {
            if (!p.Raised) try { Raise(p); } catch { p.Raised = true; }
            string want = p.Name + (hub.Together && p.Link != null ? hub.Paused ? "  (only this phone)" : "  (controlling all phones)" : "");
            if (want == p.Title) continue;
            try { p.Screen.Refresh(); var w = p.Screen.MainWindowHandle; if (w != IntPtr.Zero && SetWindowText(w, want)) p.Title = want; } catch { }
        }
    }

    // ----- comparing the phones -----
    readonly HashSet<string> accepted = new HashSet<string>();     // mismatches the person looked at and carried on from
    readonly Dictionary<string, string> homes = new Dictionary<string, string>();
    volatile string why = "", shownKey = "";

    void CompareLoop()
    {
        int done = -1, strikes = 0; bool wasWarned = false, fixedIt = false; DateTime last = DateTime.MinValue; string strikeKey = ""; bool deep = false;
        while (!closing)
        {
            Thread.Sleep(250);
            try
            {
                if (!hub.Together || !settings.Compare || (hub.Paused && hub.CheckName == null) || hub.Count < 2) { strikes = 0; done = hub.Inputs; continue; }
                int now = hub.Inputs; double quiet = (DateTime.UtcNow - hub.LastInput).TotalSeconds;
                bool warned = hub.CheckName != null; double idle = (DateTime.UtcNow - last).TotalSeconds;
                if (warned != wasWarned) { wasWarned = warned; deep = false; }   // just resumed: see at once whether they match
                bool glance = false;
                if (strikes == 0 && now == done && deep)
                {
                    // Nothing was clicked since the last full check, but someone may have touched a phone, or a call came in.
                    if (idle < (warned ? 3 : 8)) continue;
                    glance = !warned;
                }
                if (now != done) deep = false;
                if (quiet < 1.2 && strikes == 0 && now - done < 6) continue;    // let pages load, but don't wait forever during fast clicking
                string key, text, name; bool full = quiet >= 1.2 && !glance;
                bool sure = Compare(full, out key, out text, out name); last = DateTime.UtcNow;
                if (hub.Inputs != now && full) { strikes = 0; continue; }       // clicked meanwhile: the answer is out of date
                done = now; deep = full || glance;
                if (!sure) { deep = false; Thread.Sleep(2000); continue; }
                if (key == null)
                {
                    strikes = 0;
                    if (full && hub.CheckName != null) { hub.MatchAgain = true; fixedIt = true; }
                    // They match, so the same mismatch later is a new one. Page looks are a judgement, so "it's fine" stays for those.
                    if (full) lock (accepted) accepted.RemoveWhere(k => !k.Contains("|" + Page.Looks + "|"));
                    continue;
                }
                hub.MatchAgain = false; if (hub.CheckName != null) fixedIt = false;
                if (hub.CheckName != null || accepted.Contains(key)) { strikes = 0; continue; }
                strikes = key == strikeKey ? strikes + 1 : 1; strikeKey = key;
                if (strikes < 2) { Thread.Sleep(1500); continue; }              // one phone may just be slower: look again first
                strikes = 0;
                if (!hub.On) continue;
                Program.Log("Mismatch: " + key.Split('|')[1]);
                why = text; shownKey = key; hub.CheckName = name; hub.Paused = true; wake.Set();
                try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
            }
            catch (Exception e) { Program.Log("Compare: " + e.GetType().Name); Thread.Sleep(3000); }
            finally { if (!hub.Paused && shownKey != "") { if (!fixedIt) lock (accepted) accepted.Add(shownKey); fixedIt = false; shownKey = ""; why = ""; } }
        }
    }

    // False when a phone couldn't say. "key" is null when all phones match the one being used.
    bool Compare(bool full, out string key, out string text, out string name)
    {
        key = text = name = null;
        Phone[] open; lock (gate) open = settings.Phones.Where(p => p.IsOpen && p.AdbId != null && p.Link != null && p.Link.Ready).ToArray();
        var lead = open.FirstOrDefault(p => p.Link == hub.Lead);
        if (lead == null || open.Length < 2) return false;
        var pages = new Page[open.Length];
        Parallel.For(0, open.Length, i =>
        {
            string id = open[i].AdbId, home; lock (homes) homes.TryGetValue(open[i].Serial, out home);
            if (home == null) { home = Page.Home(id); lock (homes) homes[open[i].Serial] = home; }
            pages[i] = Page.Focus(id, home);
        });
        if (pages.Any(p => p == null)) return false;
        int at = Array.IndexOf(open, lead);
        if (full && pages.All(p => p.App == pages[at].App && p.Where == pages[at].Where) && pages[at].App != "home screen")
            Parallel.For(0, open.Length, i => pages[i].Read(open[i].AdbId));
        for (int i = 0; i < open.Length; i++)
        {
            string d = i == at ? null : Page.Difference(pages[at], pages[i]); if (d == null) continue;
            text = "Check " + open[i].Name + ": " + d + " compared with " + lead.Name + "."; name = open[i].Name;
            key = open[i].Serial + "|" + d + "|" + pages[at].App + pages[at].Where + "|" + pages[i].App + pages[i].Where; return true;
        }
        return true;
    }

    public void Start() { new Thread(CompareLoop) { IsBackground = true }.Start(); FloatButton.Start(hub, () => wake.Set()); new Thread(Watch) { IsBackground = true }.Start();
        // On its own, because looking for phones can take seconds and the titles say where clicks go.
        new Thread(() => { while (!closing) { try { Titles(); } catch { } Thread.Sleep(200); } }) { IsBackground = true }.Start(); }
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
        // A phone is briefly "offline" while it connects, so only drop it when that lasts.
        foreach (var d in devices.Where(d => d.Id.Contains(":") || d.Id.Contains("._tcp")))
        {
            DateTime since; if (d.State != "offline") { offline.Remove(d.Id); continue; }
            if (!offline.TryGetValue(d.Id, out since)) { offline[d.Id] = DateTime.UtcNow; continue; }
            if ((DateTime.UtcNow - since).TotalSeconds > 10) { offline.Remove(d.Id); Adb.Run(5000, "disconnect", d.Id); }
        }
        var models = new Dictionary<string, string>();
        foreach (var d in devices.Where(d => d.State == "device" && !serialOf.ContainsKey(d.Id)))
        {
            string sn = Adb.Run(8000, "-s", d.Id, "shell", "getprop", "ro.serialno").Trim();
            if (!Regex.IsMatch(sn, @"^[\w.\-]+$")) continue;
            serialOf[d.Id] = sn; Remember(sn, d.Id);
            string model = Adb.Run(8000, "-s", d.Id, "shell", "getprop", "ro.product.model").Trim();
            if (model.Length > 0 && model.Length < 60 && !model.Contains("\n") && !model.Contains("\t")) models[sn] = model;
        }
        var online = serialOf.GroupBy(k => k.Value).ToDictionary(g => g.Key, g => g.OrderBy(k => k.Key).First().Key);
        string[] missing, removed;
        lock (gate) { missing = Apply(online, models, devices.Any(d => d.State == "unauthorized")); removed = settings.Removed.ToArray(); }

        // Phones paired earlier (also from a Terminal) are found here too: pairing is stored for this Windows user, not per program.
        var found = Adb.Services().Where(s => s.Kind == "connect").ToList();
        Redial(missing, found);
        foreach (var s in found)
        {
            var m = Regex.Match(s.Name, @"^adb-(.+)-[^-]+$");
            if (m.Success) Remember(m.Groups[1].Value, s.Address);
            if (!m.Success || online.ContainsKey(m.Groups[1].Value) || removed.Contains(m.Groups[1].Value)) continue;
            bool known = missing.Contains(m.Groups[1].Value); DateTime last;
            if (!known && tried.TryGetValue(s.Address, out last) && (DateTime.UtcNow - last).TotalSeconds < 20) continue;
            tried[s.Address] = DateTime.UtcNow;
            if (Adb.Connect(s.Address)) wake.Set();
        }
    }

    void Remember(string serial, string address)
    {
        lock (gate)
        {
            var p = settings.Phones.FirstOrDefault(x => x.Serial == serial);
            if (p != null && p.Address != address && ValidAddress(address)) { p.Address = address; Save(); }
        }
    }

    // Some Wi-Fi networks are slow to pass on a phone's announcement. Its last address often still works.
    void Redial(string[] missing, List<MdnsService> found)
    {
        if ((DateTime.UtcNow - redialed).TotalSeconds < 12) return;
        string[] at; lock (gate) at = settings.Phones.Where(p => p.Address != null && missing.Contains(p.Serial) && !found.Any(f => f.Name.StartsWith("adb-" + p.Serial + "-"))).Select(p => p.Address).ToArray();
        if (at.Length == 0 || Interlocked.Exchange(ref redialing, 1) == 1) return;
        redialed = DateTime.UtcNow;
        Task.Run(() => { try { foreach (var a in at) if (Adb.Connect(a)) wake.Set(); } catch { } finally { redialing = 0; } });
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
    void OpenWindow(Phone p)
    {
        if (p.AdbId == null || p.IsOpen) return; p.Inside = false;
        var wa = Screen.PrimaryScreen.WorkingArea; int slot = settings.Phones.IndexOf(p);   // each phone gets its own place, left to right
        int h = (int)(wa.Height * 0.88), step = h / 2 + 16, x = wa.Left + 12 + slot * step;
        if (x + step > wa.Right) x = wa.Left + 12 + slot * 40;
        var args = new List<string> { "-s", p.AdbId, "--window-title=" + p.Name, "--window-x=" + x, "--window-y=" + (wa.Top + 40),
            "--window-height=" + h, "--no-audio", "--no-mouse-hover" };
        args.AddRange(Qualities[settings.Quality]);
        if (settings.DarkPhone) args.Add("--turn-screen-off");
        Link link = null;
        bool direct = p.Direct; p.Direct = false;      // only the one retry goes the plain way
        if (!direct)
            try { link = new Link(hub, false); args.AddRange(new[] { "--force-adb-forward", "--port=" + link.AdbPort, "--tunnel-host=127.0.0.1", "--tunnel-port=" + link.TunnelPort }); }
            catch { link = null; }
        var psi = new ProcessStartInfo(Adb.Scrcpy, string.Join(" ", args.Select(Adb.Quote).ToArray()))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Adb.ToolDir, RedirectStandardError = true, RedirectStandardOutput = true };
        psi.EnvironmentVariables["ADB"] = Adb.Exe;
        var log = new StringBuilder();
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Shown = false; p.Started = DateTime.UtcNow; p.Title = p.Name; p.Raised = p.Lifted = false; p.Lifts = 0;
        DataReceivedEventHandler h2 = (s, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.Contains("Renderer:")) { p.Shown = true; wake.Set(); }
            lock (log) if (log.Length < 20000) log.AppendLine(e.Data);
        };
        proc.OutputDataReceived += h2; proc.ErrorDataReceived += h2;
        // .NET raises Exited while holding a lock on the process, which State() also needs while it holds "gate".
        // Taking "gate" here directly could freeze the app, so the work moves to another thread.
        proc.Exited += (s, e) => Task.Run(() =>
        {
            int exit = 0; try { exit = proc.ExitCode; } catch { }
            Thread.Sleep(200);
            if (link != null) link.Close();
            lock (gate) if (stopping.Remove(p.Serial)) { if (p.Reopen && settings.Phones.Contains(p)) Open(p); p.Reopen = false; return; }
            if (exit == 0) return;
            string text; lock (log) text = log.ToString();
            if (link != null && !link.Confirmed)
                lock (gate) if (settings.Phones.Contains(p) && p.AdbId != null)
                { p.Direct = true; OpenWindow(p); Note(p.Name + " is opening without shared control."); return; }
            if (exit == 2 || text.Contains("Device disconnected")) { Note(p.Name + " disconnected. It will reconnect when it's back on Wi-Fi."); wake.Set(); return; }
            var errors = text.Split('\n').Where(l => l.Contains("ERROR")).Select(l => l.Trim()).Take(4).ToArray();
            Note("The screen for " + p.Name + " didn't open.\n\n" + string.Join("\n", errors) + "\n\nUnlock the phone and try again. If it keeps happening, send a picture of this message.");
        });
        try { proc.Start(); proc.BeginErrorReadLine(); proc.BeginOutputReadLine(); p.Screen = proc; p.Link = link; }
        catch (Exception e) { if (link != null) link.Close(); Note("The screen couldn't open: " + e.Message); }
    }

    void CloseScreen(Phone p)
    {
        if (!p.IsOpen) return;
        stopping.Add(p.Serial);
        if (p.Inside) { var l = p.Link; p.Starting = null; p.Shown = false; if (l != null) Task.Run(() => l.Close()); return; }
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
                if (arg("key") == "together") { hub.Resume(); hub.Together = on; accepted.Clear(); wake.Set(); return "ok"; }      // not saved: always off when the app starts
                if (arg("key") == "paused") { if (on) hub.Paused = true; else hub.Resume(); wake.Set(); return "ok"; }
                if (arg("key") == "inside" || arg("key") == "cantshow")
                {
                    if (arg("key") == "inside") { settings.Inside = on; Save(); } else { if (cantShow == on) return "ok"; cantShow = on; Program.Log("This browser can't show the phones inside"); }
                    bool want = settings.Inside && !cantShow;
                    foreach (var q in settings.Phones.Where(q => q.IsOpen && q.Inside != want)) { q.Reopen = true; CloseScreen(q); }
                    return "ok";
                }
                if (arg("key") == "autoopen") settings.AutoOpen = on; else if (arg("key") == "dark") settings.DarkPhone = on; else if (arg("key") == "compare") settings.Compare = on; else return "bad key";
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
            return "{\"status\":" + J(status) + ",\"autoopen\":" + B(settings.AutoOpen) + ",\"inside\":" + B(settings.Inside) + ",\"cantshow\":" + B(cantShow) + ",\"dark\":" + B(settings.DarkPhone) + ",\"quality\":" + J(settings.Quality)
                + ",\"together\":" + B(hub.Together) + ",\"paused\":" + B(hub.Paused) + ",\"compare\":" + B(settings.Compare) + ",\"check\":" + J(hub.CheckName ?? "") + ",\"why\":" + J(why) + ",\"again\":" + B(hub.MatchAgain) + ",\"linked\":" + hub.Count + ",\"turned\":" + B(hub.JustTurned)
                + ",\"note\":" + J(note) + ",\"noteId\":" + noteId
                + ",\"pair\":" + J(pair == null ? "" : pair.Message) + ",\"pairAddress\":" + J(pair == null ? "" : pair.Auto) + ",\"paired\":" + B(pair != null && pair.Done)
                + ",\"phones\":[" + string.Join(",", settings.Phones.Select(p => "{\"id\":" + J(p.Serial) + ",\"name\":" + J(p.Name) + ",\"state\":\"" + p.State + "\",\"inside\":" + B(p.Inside) + "}").ToArray()) + "]}";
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
    public void Expect() { Interlocked.Exchange(ref lastSeen, clock.ElapsedMilliseconds + 15000); }
    public bool Gone { get { return EverConnected && Thread.VolatileRead(ref live) == 0 && clock.ElapsedMilliseconds - Interlocked.Read(ref lastSeen) > 2500; } }

    public PageServer(Core c)
    {
        core = c; listener.Start(); core.WatchedBy(() => Thread.VolatileRead(ref live) > 0);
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
        var first = ReadLine(s, ref budget).Split(' '); string line, host = "", key = "", origin = ""; int length = 0;
        while ((line = ReadLine(s, ref budget)) != "")
        {
            int i = line.IndexOf(':'); if (i < 0) continue;
            string n = line.Substring(0, i).ToLowerInvariant(), v = line.Substring(i + 1).Trim();
            if (n == "sec-websocket-key") key = v; else if (n == "origin") origin = v; else if (n == "host") host = v; else if (n == "content-length") int.TryParse(v, out length);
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
        else if (path == "hello") { Expect(); Send(o, "200 OK", "text/plain", Encoding.ASCII.GetBytes("Phoenix")); }
        else if (path == "") Send(o, "200 OK", "text/html; charset=utf-8", Res("ui.html"));
        else if (path == "font.woff2") Send(o, "200 OK", "font/woff2", Res("font.woff2"));
        else if (path == "icon.svg") Send(o, "200 OK", "image/svg+xml", Res("icon.svg"));
        else if (path == "events") Events(k, o);
        else if (path.StartsWith("screen/") && key != "" && origin == "http://" + host)
        {
            var link = core.Shown(Uri.UnescapeDataString(path.Substring(7))); if (link == null) { Send(o, "404 Not Found", "text/plain", new byte[0]); return; }
            string accept; using (var sha = SHA1.Create()) accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var hi = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
            o.Write(hi, 0, hi.Length); k.ReceiveTimeout = 0;
            var v = new Viewer(k); var down = new Dictionary<long, byte[]>(); link.Watch(v);
            try { v.Listen(s, m => { if (m.Length == 32 && m[0] == 2) { long f = BitConverter.ToInt64(m, 2); if (m[1] == 1 || m[1] == 3) down.Remove(f); else down[f] = m; } link.FromPage(m); }); }
            finally { link.Unwatch(v); v.Close(); foreach (var m in down.Values) try { m[1] = 1; link.FromPage(m); } catch { } }      // never leave a finger down
        }
        else Send(o, "404 Not Found", "text/plain", new byte[0]);
    }

    // Live updates. This connection also tells us whether the window is still open.
    void Events(TcpClient k, Stream o)
    {
        if (!EverConnected) Program.Log("Window connected");
        // The window never sends anything more here, so a read only ends when it closes. That shows at once; writing takes seconds to fail.
        int left = 0; Action leave = () =>
        {
            if (Interlocked.Exchange(ref left, 1) != 0) return;
            if (Interlocked.Read(ref lastSeen) < clock.ElapsedMilliseconds) Interlocked.Exchange(ref lastSeen, clock.ElapsedMilliseconds);
            Interlocked.Decrement(ref live);
        };
        Interlocked.Increment(ref live); EverConnected = true;
        try
        {
            k.ReceiveTimeout = 0;
            new Thread(() => { try { var b = new byte[256]; while (o.Read(b, 0, b.Length) > 0) { } } catch { } leave(); }) { IsBackground = true }.Start();
            var h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\nretry: 500\n\n");
            o.Write(h, 0, h.Length); string last = null;
            for (int i = 0; Thread.VolatileRead(ref left) == 0; i++)
            {
                string now = core.State(), send = now != last ? "data: " + now + "\n\n" : i % 5 == 0 ? ":\n\n" : null; last = now;
                if (send != null) { var b = Encoding.UTF8.GetBytes(send); o.Write(b, 0, b.Length); o.Flush(); }
                Thread.Sleep(200);
            }
        }
        finally { leave(); }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static string FindBrowser()
    {
        string set = Environment.GetEnvironmentVariable("PHOENIX_BROWSER"); if (!string.IsNullOrEmpty(set)) return set;
        foreach (var exe in new[] { "msedge.exe", "chrome.exe", "brave.exe", "vivaldi.exe", "firefox.exe" })
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                try
                {
                    using (var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe))
                    { var v = key == null ? null : key.GetValue(null) as string; if (v != null && File.Exists(v.Trim('"'))) return v.Trim('"'); }
                }
                catch { }
            string rel = exe == "msedge.exe" ? @"Microsoft\Edge\Application\msedge.exe" : exe == "chrome.exe" ? @"Google\Chrome\Application\chrome.exe"
                : exe == "brave.exe" ? @"BraveSoftware\Brave-Browser\Application\brave.exe" : exe == "vivaldi.exe" ? @"Vivaldi\Application\vivaldi.exe" : @"Mozilla Firefox\firefox.exe";
            foreach (var root in new[] { "ProgramFiles(x86)", "ProgramFiles", "LOCALAPPDATA" })
            { var r = Environment.GetEnvironmentVariable(root); if (r != null && File.Exists(Path.Combine(r, rel))) return Path.Combine(r, rel); }
        }
        return null;
    }

    // Firefox has no app windows, so this gives Phoenix its own Firefox profile with the tabs and address bar hidden.
    // The person's own Firefox, with its tabs and sign-ins, is not involved.
    static void Firefox(string browser, string url, int left, int top, int wide, int high)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix", "firefox");
        Directory.CreateDirectory(Path.Combine(dir, "chrome"));
        File.WriteAllLines(Path.Combine(dir, "user.js"), new[]
        {
            "toolkit.legacyUserProfileCustomizations.stylesheets|true", "browser.tabs.inTitlebar|0", "browser.shell.checkDefaultBrowser|false",
            "browser.aboutwelcome.enabled|false", "browser.startup.homepage_override.mstone|\"ignore\"", "browser.startup.page|0",
            "browser.sessionstore.resume_from_crash|false", "browser.warnOnQuit|false", "browser.tabs.warnOnClose|false", "termsofuse.bypassNotification|true",
            "datareporting.policy.dataSubmissionPolicyBypassNotification|true", "datareporting.healthreport.uploadEnabled|false", "toolkit.telemetry.enabled|false",
            "signon.rememberSignons|false", "browser.translations.automaticallyPopup|false", "sidebar.revamp|false", "sidebar.verticalTabs|false"
        }.Select(p => "user_pref(\"" + p.Split('|')[0] + "\", " + p.Split('|')[1] + ");").ToArray());
        File.WriteAllText(Path.Combine(dir, "chrome", "userChrome.css"), "#navigator-toolbox, #sidebar-main, #sidebar-box, #sidebar-splitter { display: none !important; }");
        string size = Path.Combine(dir, "xulstore.json"), sized = Path.Combine(dir, "phoenix-size-2");     // Firefox keeps the size the person chooses; set it once for this layout
        if (!File.Exists(size) || !File.Exists(sized)) File.WriteAllText(size, "{\"chrome://browser/content/browser.xhtml\":{\"main-window\":{\"screenX\":\"" + left + "\",\"screenY\":\"" + top + "\",\"width\":\"" + wide + "\",\"height\":\"" + high + "\",\"sizemode\":\"normal\"}}}");
        File.WriteAllText(sized, "");
        Process.Start(new ProcessStartInfo(browser, "-no-remote -profile " + Adb.Quote(dir) + " " + url) { UseShellExecute = false });
    }

    static void OpenWindow(string url)
    {
        string browser = FindBrowser();
        Log("Browser: " + (browser ?? "default"));
        if (browser != null)
            try
            {
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix", "window");
                var wa = Screen.PrimaryScreen.WorkingArea; int wide = Math.Min(1500, wa.Width * 94 / 100), high = Math.Min(1100, wa.Height * 94 / 100), left = wa.Left + (wa.Width - wide) / 2, top = wa.Top + (wa.Height - high) / 2;
                if (Path.GetFileName(browser).ToLowerInvariant().Contains("firefox")) { Firefox(browser, url, left, top, wide, high); return; }
                Directory.CreateDirectory(data);
                Process.Start(new ProcessStartInfo(browser, "--app=" + url + " --user-data-dir=" + Adb.Quote(data) +
                    " --window-size=" + wide + "," + high + " --window-position=" + left + "," + top + " --no-first-run --no-default-browser-check --disable-sync --disable-background-mode --disable-extensions") { UseShellExecute = false });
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
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Log("Crash: " + e.ExceptionObject);
        try { Run(); }
        catch (Exception e) { Log("Error: " + e); MessageBox.Show("Phoenix couldn't start: " + e.Message, "Phoenix"); }
    }

    static readonly string UrlFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix", "window.txt");

    // Phoenix is already running, perhaps with only phone screens left: show its window again.
    static bool ShowRunning()
    {
        try
        {
            string url = File.ReadAllText(UrlFile);
            if (!Regex.IsMatch(url, @"^http://127\.0\.0\.1:\d+/[0-9a-f]{64}/$")) return false;
            var ask = (HttpWebRequest)WebRequest.Create(url + "hello"); ask.Proxy = null; ask.Timeout = 3000;
            using (var answer = ask.GetResponse()) using (var r = new StreamReader(answer.GetResponseStream())) if (r.ReadToEnd() != "Phoenix") return false;
            OpenWindow(url); return true;
        }
        catch { return false; }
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
            if (!first) try { first = mutex.WaitOne(1000); } catch (AbandonedMutexException) { first = true; }
            if (!first && ShowRunning()) return;
            if (!first) try { first = mutex.WaitOne(6000); } catch (AbandonedMutexException) { first = true; }
            if (!first) { MessageBox.Show("Phoenix, or its older version Phone Screens, is already open. Look for it on the taskbar.", "Phoenix"); return; }
            // Only now, so that starting Phoenix twice doesn't erase the running one's record.
            try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Phoenix", "log.txt")); } catch { }
            Log("Start " + Environment.OSVersion + ", .NET " + Environment.Version);
            if (!File.Exists(Adb.Exe) || !File.Exists(Adb.Scrcpy))
            { MessageBox.Show("The \"scrcpy\" folder is missing. Keep it in the same folder as this program.", "Phoenix"); return; }
            var core = new Core(); var page = new PageServer(core); core.Start();
            try { Directory.CreateDirectory(Path.GetDirectoryName(UrlFile)); File.WriteAllText(UrlFile, page.Url); } catch { }
            try { OpenWindow(page.Url); }
            catch (Exception e) { MessageBox.Show("The window couldn't open: " + e.Message, "Phoenix"); core.Stop(); return; }
            var wait = Stopwatch.StartNew(); bool retried = false, away = false;
            // The phones' screens run through this program, so it stays until the last one is closed.
            while (!page.Gone || core.AnyOpen)
            {
                Thread.Sleep(300);
                if (page.Gone != away) { away = !away; if (away) core.WindowClosed(); }
                if (!page.EverConnected && !retried && wait.Elapsed.TotalSeconds > 25)
                { retried = true; try { Process.Start(new ProcessStartInfo(page.Url) { UseShellExecute = true }); } catch { } }
                if (!page.EverConnected && wait.Elapsed.TotalSeconds > 90) { MessageBox.Show("The window didn't open. Close this message and try again.", "Phoenix"); break; }
            }
            try { File.Delete(UrlFile); } catch { }
            core.Stop(); Log("End");
            mutex.ReleaseMutex();
        }
    }
}
