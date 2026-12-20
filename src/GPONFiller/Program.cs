// GPON Filler: a tray app that keeps a small, evenly spaced upstream stream (64-byte UDP packets)
// flowing to a server you own, so the ISP's optical line terminal (OLT) keeps granting upstream
// slots to your ONT and your packets don't wait for DBA polling.
//
// - Left-click the tray icon: pause / resume. Right-click: menu (Settings: rate, destination, language;
//   About; Exit).
// - Settings in %APPDATA%\GPONFiller\config.json. It does not start with Windows.
// - It never touches any game (no memory access, no injection, no drivers): it only sends UDP packets.
// - UI language: automatic (Spanish if Windows is in Spanish, English otherwise) or forced in Settings.
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace GPONFiller;

static class Program
{
    public const string AppName = "GPON Filler";
    public const string RepoUrl = "https://github.com/Giaanc/gpon-filler";
    public const string WebUrl = "https://giaanc.cl/";

    [STAThread]
    static void Main()
    {
        T.Mode = Config.Load().Language;
        using var mutex = new Mutex(true, @"Local\GPONFiller", out bool first);
        if (!first)
        {
            MessageBox.Show(T.L("GPON Filler is already running. Look for it in the system tray.",
                                "GPON Filler ya está abierto. Búscalo en la bandeja del sistema."),
                AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }

    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";
}

/// <summary>
/// Minimal localization. Mode "auto" follows the Windows display language (Spanish if it is Spanish,
/// English otherwise); "en" and "es" force a language. Chosen in Settings → Language.
/// </summary>
static class T
{
    static readonly bool SystemEs =
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("es", StringComparison.OrdinalIgnoreCase);

    public static string Mode { get; set; } = "auto";
    public static bool Es => Mode == "es" || (Mode != "en" && SystemEs);
    public static string L(string en, string es) => Es ? es : en;
}

sealed class Config
{
    public string Host { get; set; } = "";       // no default destination: every user sets THEIR OWN server
    public int Port { get; set; } = 40000;       // UDP; on the server, `ufw deny 40000/udp` drops it without replying
    public int Pps { get; set; } = 2000;
    public string Language { get; set; } = "auto"; // "auto" (Windows), "en" or "es"

    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GPONFiller");
    static readonly string FilePath = Path.Combine(Dir, "config.json");

    public bool HasDestination => IPAddress.TryParse(Host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;
    public IPEndPoint? Endpoint => HasDestination ? new IPEndPoint(IPAddress.Parse(Host), Port) : null;

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var c = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath));
                if (c != null && c.Port is > 0 and < 65536 && c.Pps is >= 100 and <= 10000)
                {
                    c.Host ??= "";
                    if (c.Language is not ("auto" or "en" or "es")) c.Language = "auto";
                    return c;
                }
            }
        }
        catch { /* corrupt settings: fall back to defaults */ }
        return new Config();
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

sealed class Sender : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr cb, IntPtr arg, bool resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    const uint TIMER_ALL_ACCESS = 0x1F0003;
    const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

    readonly object _lock = new();
    readonly ManualResetEventSlim _resume = new(true);
    readonly Thread _thread;
    IPEndPoint? _dest;
    int _pps;
    int _generation;
    long _total;
    volatile bool _paused;
    volatile bool _stop;

    public Sender(IPEndPoint? dest, int pps)
    {
        _dest = dest; _pps = pps;
        _thread = new Thread(Run) { IsBackground = true, Name = "filler", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public long Total => Interlocked.Read(ref _total);
    public bool Paused => _paused;
    public bool HighResTimer { get; private set; } = true;

    public void Pause() { _paused = true; _resume.Reset(); }
    public void Resume() { Interlocked.Increment(ref _generation); _paused = false; _resume.Set(); }
    public void Configure(IPEndPoint? dest, int pps)
    {
        lock (_lock) { _dest = dest; _pps = pps; }
        Interlocked.Increment(ref _generation);
    }

    void Run()
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Keep a possible ICMP "port unreachable" from the server from turning into socket errors.
        try { sock.IOControl(SIO_UDP_CONNRESET, new byte[4], null); } catch { }
        var pkt = new byte[36];               // 36-byte payload = 64 bytes at the IP layer
        Array.Fill(pkt, (byte)'f');

        IntPtr timer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (timer == IntPtr.Zero)
        {
            HighResTimer = false;
            timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
        }

        var sw = new Stopwatch();
        int gen = -1;
        long sent = 0;
        IPEndPoint? dest = null;
        int pps = 1;
        try
        {
            while (!_stop)
            {
                if (_paused) { _resume.Wait(500); continue; }

                int g = Volatile.Read(ref _generation);
                if (g != gen)
                {
                    gen = g;
                    lock (_lock) { dest = _dest; pps = _pps; }
                    sent = 0;
                    sw.Restart();
                }
                if (dest == null) { Thread.Sleep(500); continue; }   // no destination configured: send nothing

                // Ask for a 0.2 ms wait; Windows honors it as ~0.5 ms with very little jitter.
                // What matters is never leaving gaps longer than ~1 ms between packets.
                long due100ns = -2000;
                SetWaitableTimer(timer, ref due100ns, 0, IntPtr.Zero, IntPtr.Zero, false);
                WaitForSingleObject(timer, 0xFFFFFFFF);

                long target = (long)(sw.Elapsed.TotalSeconds * pps);
                long due = target - sent;
                long cap = Math.Max(1, pps / 50);      // after a stall, drop the backlog instead of bursting
                if (due > cap) { sent = target - cap; due = cap; }
                for (long i = 0; i < due; i++)
                {
                    try { sock.SendTo(pkt, dest); } catch (SocketException) { }
                    sent++;
                    Interlocked.Increment(ref _total);
                }
            }
        }
        finally
        {
            CloseHandle(timer);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _resume.Set();
        _thread.Join(2000);
        _resume.Dispose();
    }
}

sealed class TrayApp : ApplicationContext
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr h);

    readonly Config _cfg;
    readonly Sender _sender;
    readonly NotifyIcon _icon;
    readonly ToolStripMenuItem _status, _toggle, _settings, _rateMenu, _r1000, _r2000, _dest,
                               _lang, _langAuto, _langEn, _langEs, _about, _exit;
    readonly System.Windows.Forms.Timer _ui;
    readonly Icon _iconOn, _iconOff;
    long _lastTotal;
    readonly Stopwatch _lastT = Stopwatch.StartNew();
    double _rate;

    public TrayApp()
    {
        _cfg = Config.Load();
        _sender = new Sender(_cfg.Endpoint, _cfg.Pps);

        _iconOn = MakeIcon(Color.FromArgb(46, 160, 67));
        _iconOff = MakeIcon(Color.FromArgb(139, 148, 158));

        // Menu: status · Pause/Resume · Settings ▸ (Rate ▸, Change destination…, Language ▸) · About… · Exit.
        // Texts are set in ApplyTexts() so the language can change at runtime.
        _status = new ToolStripMenuItem("") { Enabled = false };
        _toggle = new ToolStripMenuItem("", null, (_, _) => Toggle());
        _r1000 = new ToolStripMenuItem("", null, (_, _) => SetPps(1000));
        _r2000 = new ToolStripMenuItem("", null, (_, _) => SetPps(2000));
        _rateMenu = new ToolStripMenuItem("");
        _rateMenu.DropDownItems.AddRange([_r1000, _r2000]);
        _dest = new ToolStripMenuItem("", null, (_, _) => ChangeDest());
        _langAuto = new ToolStripMenuItem("", null, (_, _) => SetLanguage("auto"));
        _langEn = new ToolStripMenuItem("English", null, (_, _) => SetLanguage("en"));
        _langEs = new ToolStripMenuItem("Español", null, (_, _) => SetLanguage("es"));
        _lang = new ToolStripMenuItem("");
        _lang.DropDownItems.AddRange([_langAuto, _langEn, _langEs]);
        _settings = new ToolStripMenuItem("");
        _settings.DropDownItems.AddRange([_rateMenu, _dest, _lang]);
        _about = new ToolStripMenuItem("", null, (_, _) => ShowAbout());
        _exit = new ToolStripMenuItem("", null, (_, _) => Quit());

        var menu = new ContextMenuStrip();
        menu.Items.AddRange([_status, new ToolStripSeparator(), _toggle, _settings, new ToolStripSeparator(), _about, _exit]);
        menu.Opening += (_, _) => RefreshUi();
        ApplyTexts();

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Toggle(); };

        _ui = new System.Windows.Forms.Timer { Interval = 2000 };
        _ui.Tick += (_, _) => RefreshUi();
        _ui.Start();
        RefreshUi();

        if (_cfg.HasDestination)
        {
            _icon.ShowBalloonTip(2500, T.L("GPON Filler active", "GPON Filler activo"),
                T.L($"{_cfg.Pps} packets/s to {_cfg.Host}:{_cfg.Port}. Click the icon to pause.",
                    $"{_cfg.Pps} paquetes/s hacia {_cfg.Host}:{_cfg.Port}. Clic en el ícono para pausar."),
                ToolTipIcon.None);
        }
        else
        {
            // First run: nothing is sent until the user sets their own server.
            var t = new System.Windows.Forms.Timer { Interval = 300 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); ChangeDest(); };
            t.Start();
        }
    }

    static Icon MakeIcon(Color c)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var b = new SolidBrush(c);
            g.FillEllipse(b, 2, 2, 28, 28);
            using var p = new Pen(Color.White, 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(p, 16, 24, 16, 9);     // up arrow = upstream
            g.DrawLine(p, 16, 9, 10, 15);
            g.DrawLine(p, 16, 9, 22, 15);
        }
        IntPtr h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        return icon;
    }

    void ApplyTexts()
    {
        _r1000.Text = T.L("1000 packets/s (~0.5 Mbps)", "1000 paquetes/s (~0,5 Mbps)");
        _r2000.Text = T.L("2000 packets/s (~1 Mbps)", "2000 paquetes/s (~1 Mbps)");
        _rateMenu.Text = T.L("Rate", "Ritmo");
        _dest.Text = T.L("Change destination…", "Cambiar destino…");
        _langAuto.Text = T.L("Automatic (Windows)", "Automático (Windows)");
        _lang.Text = T.L("Language", "Idioma");
        _settings.Text = T.L("Settings", "Configuración");
        _about.Text = T.L("About…", "Acerca de…");
        _exit.Text = T.L("Exit", "Salir");
        _langAuto.Checked = _cfg.Language == "auto";
        _langEn.Checked = _cfg.Language == "en";
        _langEs.Checked = _cfg.Language == "es";
    }

    void SetLanguage(string mode)
    {
        _cfg.Language = mode;
        _cfg.Save();
        T.Mode = mode;
        ApplyTexts();
        RefreshUi();
    }

    void RefreshUi()
    {
        double secs = _lastT.Elapsed.TotalSeconds;
        if (secs >= 1)
        {
            long t = _sender.Total;
            _rate = (t - _lastTotal) / secs;
            _lastTotal = t;
            _lastT.Restart();
        }
        bool paused = _sender.Paused;
        bool active = !paused && _cfg.HasDestination;
        _icon.Icon = active ? _iconOn : _iconOff;
        if (!_cfg.HasDestination)
            _status.Text = T.L("No destination: Settings → Change destination…",
                               "Sin destino: Configuración → Cambiar destino…");
        else
            _status.Text = (paused ? T.L("Paused", "Pausado") : T.L($"Active · {_rate:0} pkt/s", $"Activo · {_rate:0} paq/s"))
                           + $" → {_cfg.Host}:{_cfg.Port}"
                           + (_sender.HighResTimer ? "" : T.L(" (basic timer)", " (temporizador básico)"));
        _toggle.Text = paused ? T.L("Resume", "Reanudar") : T.L("Pause", "Pausar");
        _toggle.Enabled = _cfg.HasDestination;
        _r1000.Checked = _cfg.Pps == 1000;
        _r2000.Checked = _cfg.Pps == 2000;
        string tip = !_cfg.HasDestination ? T.L("GPON Filler: no destination", "GPON Filler: sin destino")
                   : paused ? T.L("GPON Filler: paused", "GPON Filler: pausado")
                   : T.L($"GPON Filler: active ({_cfg.Pps} pkt/s)", $"GPON Filler: activo ({_cfg.Pps} paq/s)");
        _icon.Text = tip.Length > 60 ? tip[..60] : tip;
    }

    void Toggle()
    {
        if (!_cfg.HasDestination) { ChangeDest(); return; }
        if (_sender.Paused) _sender.Resume(); else _sender.Pause();
        RefreshUi();
    }

    void SetPps(int pps)
    {
        _cfg.Pps = pps;
        _cfg.Save();
        _sender.Configure(_cfg.Endpoint, pps);
        RefreshUi();
    }

    void ChangeDest()
    {
        using var f = new DestForm(_cfg.Host, _cfg.Port);
        if (f.ShowDialog() != DialogResult.OK) { RefreshUi(); return; }
        _cfg.Host = f.Host;
        _cfg.Port = f.Port;
        _cfg.Save();
        _sender.Configure(_cfg.Endpoint, _cfg.Pps);
        RefreshUi();
    }

    void ShowAbout()
    {
        using var f = new AboutForm(_iconOn);
        f.ShowDialog();
    }

    void Quit()
    {
        _ui.Stop();
        _icon.Visible = false;
        _sender.Dispose();
        _icon.Dispose();
        ExitThread();
    }
}

sealed class DestForm : Form
{
    readonly TextBox _host = new() { Width = 180 };
    readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Width = 90 };
    public string Host => _host.Text.Trim();
    public int Port => (int)_port.Value;

    public DestForm(string host, int port)
    {
        Text = T.L("GPON Filler: destination", "GPON Filler: destino");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        TopMost = true;
        _host.Text = host;
        _port.Value = port;

        var info = new Label
        {
            AutoSize = true, MaximumSize = new Size(340, 0),
            Text = T.L(
                "IPv4 address and UDP port of a server YOU own (e.g. a VPS). Nothing needs to listen: " +
                "just drop that port on the server (Linux: sudo ufw deny 40000/udp). " +
                "Don't point it at third-party servers or your ISP's routers.",
                "IP (IPv4) y puerto UDP de un servidor TUYO (por ejemplo un VPS). No hace falta un programa " +
                "escuchando: en el servidor basta con descartar ese puerto (Linux: sudo ufw deny 40000/udp). " +
                "No apuntes a servidores de terceros ni a routers de tu proveedor.")
        };
        var ok = new Button { Text = T.L("Save", "Guardar"), DialogResult = DialogResult.None, AutoSize = true };
        var cancel = new Button { Text = T.L("Cancel", "Cancelar"), DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) =>
        {
            if (!IPAddress.TryParse(Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                MessageBox.Show(this, T.L("Enter a valid IPv4 address of your server, e.g. 203.0.113.10.",
                                          "Escribe una IPv4 válida de tu servidor, por ejemplo 203.0.113.10."),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult = DialogResult.OK;
        };
        AcceptButton = ok;
        CancelButton = cancel;

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        grid.Controls.Add(new Label { Text = "IP:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        grid.Controls.Add(_host, 1, 0);
        grid.Controls.Add(new Label { Text = T.L("UDP port:", "Puerto UDP:"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        grid.Controls.Add(_port, 1, 1);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, ok]);
        var root = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown };
        root.Controls.AddRange([info, grid, buttons]);
        Controls.Add(root);
    }
}

sealed class AboutForm : Form
{
    const string WhyEn =
        "Why does it exist?\r\n" +
        "On GPON fiber, the ISP's optical line terminal (OLT) hands out upstream slots to every home on the same " +
        "port. When your line is idle, the OLT polls you less often, so every packet leaving your home (a game " +
        "packet, for example) waits 1-2 ms for its turn. That's why ping drops while you download something and " +
        "rises when you're idle.\r\n\r\n" +
        "GPON Filler sends a small, evenly spaced upstream stream (2,000 UDP packets of 64 bytes per second, " +
        "~1 Mbps) to a server you own. The OLT never lets your line \"fall asleep\" and game packets go out " +
        "immediately. What matters is not the amount of data but never leaving gaps longer than ~1 ms.\r\n\r\n" +
        "Measured on a residential GPON line in Chile (December 2026): median to the ISP's first router went from " +
        "2.7 to 1.4 ms and p90 from 3.0 to 1.8 ms. Valorant, CS2 and League of Legends dropped ~1 ms with much " +
        "steadier latency (better hit registration).\r\n\r\n" +
        "What it does NOT do: it never opens or touches a game, reads no memory, injects no code, simulates no " +
        "keyboard or mouse, captures no screen, uses no drivers, needs no admin rights, and doesn't alter game " +
        "traffic. It only sends packets to your own server, which drops them.\r\n\r\n" +
        "It was born from a personal latency investigation: the sources (ITU-T G.984.3, G.Sup66, G.Sup79, gamer " +
        "forums in several countries) document the effect, but nobody had published a lightweight fix.";

    const string WhyEs =
        "¿Por qué existe?\r\n" +
        "En una fibra GPON, la central del proveedor (OLT) reparte los turnos de subida entre todas las casas " +
        "conectadas. Cuando tu línea está en reposo, la OLT te revisa con menos frecuencia, y cada paquete " +
        "que sale de tu casa (por ejemplo, el de un juego) espera entre 1 y 2 ms a que le toque su turno. " +
        "Por eso el ping baja cuando descargas algo y sube cuando no haces nada.\r\n\r\n" +
        "GPON Filler envía un flujo pequeño y parejo de subida (2.000 paquetes UDP de 64 bytes por segundo, " +
        "~1 Mbps) hacia un servidor tuyo. Así la OLT nunca te deja \"dormido\" y los paquetes del juego salen " +
        "de inmediato. Lo importante no es la cantidad de datos, sino que no haya pausas de más de ~1 ms.\r\n\r\n" +
        "Resultado medido en una fibra GPON residencial en Chile (diciembre de 2026): mediana al primer router " +
        "del proveedor de 2,7 a 1,4 ms y p90 de 3,0 a 1,8 ms. Valorant, CS2 y League of Legends bajan ~1 ms " +
        "y la latencia queda mucho más estable (mejor registro de impactos).\r\n\r\n" +
        "Qué NO hace: no abre ni toca ningún juego, no lee memoria, no inyecta código, no simula teclado ni " +
        "mouse, no captura pantalla, no usa drivers ni pide administrador, y no modifica el tráfico de los juegos. " +
        "Solo envía paquetes a tu propio servidor, que los descarta.\r\n\r\n" +
        "Nació de una investigación propia de latencia: las fuentes (ITU-T G.984.3, G.Sup66, G.Sup79, foros " +
        "de jugadores en varios países) documentan el fenómeno, pero nadie publicaba una solución liviana.";

    public AboutForm(Icon icon)
    {
        Text = T.L("About GPON Filler", "Acerca de GPON Filler");
        Icon = icon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);
        TopMost = true;

        var title = new Label
        {
            AutoSize = true,
            Font = new Font(SystemFonts.MessageBoxFont ?? DefaultFont, FontStyle.Bold),
            Text = $"{Program.AppName} v{Program.Version}"
        };
        var tagline = new Label
        {
            AutoSize = true, MaximumSize = new Size(480, 0),
            Text = T.L("Keeps your GPON fiber upstream active to lower and stabilize ping.",
                       "Mantiene activa la subida de tu fibra GPON para bajar y estabilizar el ping.")
        };
        var body = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Width = 480, Height = 260, Text = T.L(WhyEn, WhyEs), BackColor = SystemColors.Window, TabStop = false
        };
        var link = MakeLink(Program.RepoUrl);
        var web = MakeLink(Program.WebUrl);
        var license = new Label { AutoSize = true, Text = T.L("Open source, MIT license · © 2026 Giaanc",
                                                              "Código abierto, licencia MIT · © 2026 Giaanc") };
        var close = new Button { Text = T.L("Close", "Cerrar"), DialogResult = DialogResult.OK, AutoSize = true };
        AcceptButton = close;
        CancelButton = close;

        var root = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown };
        root.Controls.AddRange([title, tagline, body, link, web, license, close]);
        Controls.Add(root);
    }

    static LinkLabel MakeLink(string url)
    {
        var l = new LinkLabel { AutoSize = true, Text = url };
        l.LinkClicked += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        };
        return l;
    }
}
