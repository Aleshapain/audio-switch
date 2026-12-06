using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.VisualBasic.FileIO;

internal sealed class AudioItem
{
    public string Name, Type, State, Device, Id, Path;
    public int Pid;
}

internal sealed class AppEntry
{
    public string Name, Path, Output, OutputId;
    public readonly HashSet<int> Processes = new HashSet<int>();
}

internal sealed class AudioSnapshot
{
    public List<AppEntry> Apps;
    public List<AudioItem> Outputs;
    public AudioItem Headphones, Speakers;

    public AudioSnapshot WithPreferences(OutputPreferences preferences)
    {
        return new AudioSnapshot {
            Apps = Apps, Outputs = Outputs,
            Headphones = preferences.Resolve(Outputs, true),
            Speakers = preferences.Resolve(Outputs, false)
        };
    }
}

internal sealed class OutputPreferences
{
    private const string RegistryPath = @"Software\AudioSwitch";
    private const string ValueName = "OutputDevices";
    public readonly string HeadphonesId, SpeakersId;

    public OutputPreferences(string headphonesId, string speakersId)
    {
        HeadphonesId = headphonesId;
        SpeakersId = speakersId;
    }

    public static OutputPreferences Load()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            var value = key == null ? null : key.GetValue(ValueName) as string;
            var ids = value == null ? null : value.Split('|');
            return ids != null && ids.Length == 2
                ? new OutputPreferences(ids[0], ids[1])
                : new OutputPreferences(null, null);
        }
    }

    public void Save()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath))
            key.SetValue(ValueName, HeadphonesId + "|" + SpeakersId, RegistryValueKind.String);
    }

    public AudioItem Resolve(List<AudioItem> outputs, bool headphones)
    {
        string id = headphones ? HeadphonesId : SpeakersId;
        if (id != null)
            return outputs.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));

        string english = headphones ? "Headphone" : "Speaker";
        string russian = headphones ? "Наушники" : "Динамики";
        return outputs.FirstOrDefault(d => d.Name.StartsWith(english, StringComparison.OrdinalIgnoreCase) ||
                                           d.Name.StartsWith(russian, StringComparison.OrdinalIgnoreCase));
    }
}

internal static class WindowsAudio
{
    private static readonly string Helper = System.IO.Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "SoundVolumeCommandLine", "svcl.exe");

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    private static void Run(string arguments)
    {
        if (!File.Exists(Helper))
            throw new InvalidOperationException("Рядом с программой нужна папка SoundVolumeCommandLine.");

        var start = new ProcessStartInfo(Helper, arguments) {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = System.IO.Path.GetDirectoryName(Helper)
        };
        using (var process = Process.Start(start))
        {
            if (!process.WaitForExit(7000))
            {
                process.Kill();
                throw new TimeoutException("Windows не ответила на запрос звука.");
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Windows вернула ошибку " + process.ExitCode + ".");
        }
    }

    public static List<AudioItem> ReadItems()
    {
        string csv = System.IO.Path.GetTempFileName();
        try
        {
            Run("/SaveFileEncoding 3 /scomma " + Quote(csv));
            using (var reader = new TextFieldParser(csv, Encoding.UTF8, true))
            {
                reader.SetDelimiters(",");
                var header = reader.ReadFields();
                if (header == null || !header.Contains("Item ID"))
                    throw new InvalidOperationException("Не удалось прочитать список аудиоустройств Windows.");

                var items = new List<AudioItem>();
                while (!reader.EndOfData)
                {
                    var row = reader.ReadFields();
                    if (row.Length <= 20 || row[2] != "Render")
                        continue;
                    int pid;
                    int.TryParse(row[20], out pid);
                    items.Add(new AudioItem {
                        Name = row[0], Type = row[1], Device = row[3], State = row[7],
                        Id = row[17].Split('|')[0], Path = row[19], Pid = pid
                    });
                }
                return items;
            }
        }
        finally { File.Delete(csv); }
    }

    public static void SetOutput(AppEntry app, string endpoint)
    {
        var matched = new List<int>();
        foreach (int pid in app.Processes)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    if (string.Equals(process.MainModule.FileName, app.Path, StringComparison.OrdinalIgnoreCase))
                        matched.Add(pid);
                }
            }
            catch (ArgumentException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
        }
        if (matched.Count == 0)
            throw new InvalidOperationException("Приложение уже закрыто или недоступно. Обнови список.");

        // Windows stores this preference for the application identity, shared by its processes.
        Run("/SetAppDefault " + Quote(endpoint) + " all " + matched[0]);
    }

    public static AudioSnapshot ReadSnapshot(OutputPreferences preferences = null)
    {
        var items = ReadItems();
        var devices = items.Where(i => i.Type == "Device" && i.State == "Active" && i.Id.Length > 0)
            .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => i.Device, StringComparer.CurrentCultureIgnoreCase).ToList();
        var apps = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer", "ApplicationFrameHost", "svchost", "TextInputHost", "SearchHost", "StartMenuExperienceHost"
        };
        using (var current = Process.GetCurrentProcess())
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.Id == current.Id || process.SessionId != current.SessionId ||
                            process.MainWindowHandle == IntPtr.Zero || excluded.Contains(process.ProcessName))
                            continue;
                        var module = process.MainModule;
                        if (module == null) continue;
                        string name = module.FileVersionInfo.ProductName;
                        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("Microsoft® Windows", StringComparison.Ordinal))
                            name = process.ProcessName;
                        GetApp(apps, module.FileName, name).Processes.Add(process.Id);
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                    catch (NotSupportedException) { }
                }
            }
            foreach (var audio in items.Where(i => i.Type == "Application" && i.Pid > 0 &&
                                                   i.Pid != current.Id && !string.IsNullOrWhiteSpace(i.Path)))
            {
                AppEntry app;
                if (audio.State == "Active")
                    app = GetApp(apps, audio.Path, audio.Name);
                else if (!apps.TryGetValue(audio.Path, out app))
                    continue;

                app.Processes.Add(audio.Pid);
                if (audio.State == "Active")
                {
                    var device = devices.FirstOrDefault(d => string.Equals(d.Id, audio.Id, StringComparison.OrdinalIgnoreCase));
                    string output = device == null ? audio.Device : device.Name;
                    if (app.Output == null)
                    {
                        app.Output = output;
                        app.OutputId = audio.Id;
                    }
                    else if (!string.Equals(app.OutputId, audio.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        app.Output = "Несколько выходов";
                        app.OutputId = null;
                    }
                }
            }
        }
        return new AudioSnapshot {
            Apps = apps.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            Outputs = devices
        }.WithPreferences(preferences ?? OutputPreferences.Load());
    }

    private static AppEntry GetApp(Dictionary<string, AppEntry> apps, string path, string name)
    {
        AppEntry app;
        if (!apps.TryGetValue(path, out app))
        {
            app = new AppEntry { Name = name, Path = path };
            apps.Add(path, app);
        }
        return app;
    }
}

internal sealed class ScrollIndicator : Control
{
    private readonly FlowLayoutPanel content;
    private int grabOffset;
    private int Extent { get { return content.DisplayRectangle.Height; } }
    private int Range { get { return Math.Max(0, Extent - content.ClientSize.Height); } }
    private int ThumbHeight { get { return Math.Max(22, Height * content.ClientSize.Height / Math.Max(1, Extent)); } }
    private int Track { get { return Math.Max(1, Height - ThumbHeight); } }
    private int ThumbTop { get { return -content.AutoScrollPosition.Y * Track / Math.Max(1, Range); } }

    public ScrollIndicator(FlowLayoutPanel content, Color background)
    {
        this.content = content;
        BackColor = background;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        content.Scroll += (sender, args) => Invalidate();
        content.MouseWheel += (sender, args) => Invalidate();
        content.Layout += (sender, args) => Invalidate();
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        if (Range == 0) return;
        args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(Color.FromArgb(123, 123, 123), 4))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            args.Graphics.DrawLine(pen, Width / 2, ThumbTop + 3, Width / 2, ThumbTop + ThumbHeight - 3);
        }
    }

    protected override void OnMouseDown(MouseEventArgs args)
    {
        base.OnMouseDown(args);
        if (args.Button != MouseButtons.Left || Range == 0) return;
        int offset = args.Y - ThumbTop;
        grabOffset = offset >= 0 && offset <= ThumbHeight ? offset : ThumbHeight / 2;
        Capture = true;
        ScrollTo(args.Y);
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (Capture) ScrollTo(args.Y);
    }

    protected override void OnMouseUp(MouseEventArgs args)
    {
        base.OnMouseUp(args);
        Capture = false;
    }

    private void ScrollTo(int pointer)
    {
        int position = Math.Max(0, Math.Min(Track, pointer - grabOffset));
        content.AutoScrollPosition = new Point(0, position * Range / Track);
        Invalidate();
    }
}

internal sealed class AppListPanel : FlowLayoutPanel
{
    public AppListPanel()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }
}

internal sealed class SwitchPanel : Form
{
    private const int HotkeyId = 1;
    private const int ShowMessage = 0x803A;
    private const int DismissMessage = 0x803B;
    private const int LowLevelMouseHook = 14;
    private const int LeftButtonDown = 0x0201;
    private static readonly Color Ink = Color.FromArgb(248, 248, 248);
    private static readonly Color Secondary = Color.FromArgb(188, 189, 191);
    private static readonly Color Page = Color.FromArgb(32, 32, 32);
    private static readonly Color Card = Color.FromArgb(43, 43, 43);
    private static readonly Color Tile = Color.FromArgb(56, 56, 56);
    private static readonly Color Border = Color.FromArgb(76, 76, 76);
    private static readonly Color Accent = Color.FromArgb(178, 221, 207);
    private static readonly Color AccentInk = Color.FromArgb(22, 43, 37);
    private static readonly Font RowTitle = new Font("Segoe UI Semibold", 10);
    private static readonly Font RowDetail = new Font("Segoe UI", 8.5f);
    private readonly FlowLayoutPanel rows;
    private readonly Panel appViewport;
    private readonly TableLayoutPanel settingsView;
    private readonly ComboBox headphonesChoice, speakersChoice;
    private readonly Button saveSettings;
    private readonly Label status;
    private readonly NotifyIcon tray;
    private readonly Icon trayIcon;
    private readonly ContextMenuStrip trayMenu;
    private readonly ToolTip hints = new ToolTip();
    private readonly System.Windows.Forms.Timer slide = new System.Windows.Forms.Timer { Interval = 14 };
    private readonly Stopwatch slideClock = new Stopwatch();
    private readonly MouseHookCallback mouseCallback;
    private IntPtr mouseHook;
    private long lastOutsideClick = -1;
    private Point dockPosition;
    private AudioSnapshot displayedSnapshot, latestSnapshot;
    private OutputPreferences preferences = OutputPreferences.Load();
    private bool editingOutputs;
    private bool startHidden;
    private bool exiting, refreshing, switching, hotkey, refreshAgain;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string type, string title);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int type, MouseHookCallback callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    private delegate IntPtr MouseHookCallback(int code, IntPtr message, IntPtr data);

    public SwitchPanel(bool startHidden = false)
    {
        this.startHidden = startHidden;
        mouseCallback = ObserveMouse;
        Text = "Звук приложений";
        Name = "AudioSwitchPanel";
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Page;
        ForeColor = Ink;
        ClientSize = new Size(430, 495);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        KeyPreview = true;
        trayIcon = CreateHeadphonesIcon(SystemInformation.SmallIconSize);
        Icon = trayIcon;

        var layout = new TableLayoutPanel {
            Dock = DockStyle.Fill, Padding = new Padding(16, 11, 16, 1), ColumnCount = 1, RowCount = 3,
            Margin = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 55));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));

        var heading = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 4, Margin = new Padding(0, 0, 0, 7)
        };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 39));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34));
        heading.Controls.Add(new Label {
            Text = Text, Font = new Font("Segoe UI Semibold", 16),
            Margin = new Padding(1, 0, 0, 0),
            UseMnemonic = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        var refresh = HeaderButton("\uE72C", "Обновить список");
        refresh.Click += (sender, args) => RefreshApps();
        heading.Controls.Add(refresh, 1, 0);
        var settings = HeaderButton("\uE713", "Устройства вывода");
        settings.Click += (sender, args) => { if (editingOutputs) CloseSettings(); else OpenSettings(); };
        heading.Controls.Add(settings, 2, 0);
        var close = HeaderButton("\uE8BB", "Свернуть панель");
        close.Click += (sender, args) => HidePanel();
        heading.Controls.Add(close, 3, 0);
        layout.Controls.Add(heading, 0, 0);
        rows = new AppListPanel {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Margin = Padding.Empty
        };
        rows.SizeChanged += (sender, args) => ResizeRows();
        appViewport = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var clip = new Panel();
        clip.Controls.Add(rows);
        var scrollbar = new ScrollIndicator(rows, Page);
        appViewport.Controls.Add(clip);
        appViewport.Controls.Add(scrollbar);
        appViewport.SizeChanged += (sender, args) => {
            int width = SystemInformation.VerticalScrollBarWidth;
            clip.Bounds = new Rectangle(0, 0, Math.Max(0, appViewport.ClientSize.Width - width), appViewport.ClientSize.Height);
            rows.Size = appViewport.ClientSize;
            scrollbar.Bounds = new Rectangle(appViewport.ClientSize.Width - width, 0, width, appViewport.ClientSize.Height);
        };
        var body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        headphonesChoice = DevicePicker("Наушники");
        speakersChoice = DevicePicker("Колонки");
        saveSettings = Button("Сохранить", Accent, AccentInk);
        saveSettings.Click += (sender, args) => SaveSettings();
        settingsView = BuildSettingsView();
        body.Controls.Add(appViewport);
        body.Controls.Add(settingsView);
        layout.Controls.Add(body, 0, 1);
        status = Caption("Загружаю список приложений…");
        status.Font = new Font("Segoe UI", 9);
        status.AutoEllipsis = false;
        status.Margin = new Padding(2, 0, 2, 0);
        var footer = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 0) };
        footer.Paint += (sender, args) => {
            using (var pen = new Pen(Border))
                args.Graphics.DrawLine(pen, 0, 0, footer.ClientSize.Width, 0);
        };
        footer.Controls.Add(status);
        layout.Controls.Add(footer, 0, 2);
        Controls.Add(layout);

        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Открыть панель", null, (sender, args) => OpenPanel());
        trayMenu.Items.Add("Выход", null, (sender, args) => { exiting = true; Close(); });
        tray = new NotifyIcon {
            Text = "Звук приложений", Icon = trayIcon,
            Visible = true, ContextMenuStrip = trayMenu
        };
        tray.MouseDown += (sender, args) => {
            // The same press may have already dismissed the open panel via the hook.
            if (args.Button == MouseButtons.Left &&
                (lastOutsideClick < 0 || (Stopwatch.GetTimestamp() - lastOutsideClick) * 1000 / Stopwatch.Frequency > 100))
                OpenPanel();
        };
        slide.Tick += (sender, args) => AdvanceSlide();
        Load += (sender, args) => PositionPanel();
        Shown += (sender, args) => { Activate(); BeginSlide(); };
        KeyDown += (sender, args) => {
            if (args.KeyCode == Keys.Escape) { args.Handled = true; HidePanel(); }
        };
    }

    private static Icon CreateHeadphonesIcon(Size size)
    {
        using (var bitmap = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var background = new SolidBrush(Page))
        using (var outline = new Pen(Accent, 1.65f))
        using (var pads = new SolidBrush(Accent))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform(size.Width / 16f, size.Height / 16f);
            graphics.FillEllipse(background, 0.25f, 0.25f, 15.5f, 15.5f);
            outline.StartCap = outline.EndCap = LineCap.Round;
            graphics.DrawArc(outline, 3.35f, 3.1f, 9.3f, 10.1f, 180, 180);
            graphics.DrawLine(outline, 3.35f, 8.15f, 3.35f, 10.2f);
            graphics.DrawLine(outline, 12.65f, 8.15f, 12.65f, 10.2f);
            using (var left = Rounded(new Rectangle(3, 8, 3, 5), 1))
            using (var right = Rounded(new Rectangle(10, 8, 3, 5), 1))
            {
                graphics.FillPath(pads, left);
                graphics.FillPath(pads, right);
            }
            IntPtr handle = bitmap.GetHicon();
            try
            {
                using (var borrowed = Icon.FromHandle(handle))
                    return (Icon)borrowed.Clone();
            }
            finally { DestroyIcon(handle); }
        }
    }

    private static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        if (diameter <= 0) return path;
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void RoundControl(Control control, int radius)
    {
        if (control.Width <= 0 || control.Height <= 0) return;
        using (var shape = Rounded(control.ClientRectangle, radius))
        {
            var old = control.Region;
            control.Region = new Region(shape);
            if (old != null) old.Dispose();
        }
    }

    protected override void OnSizeChanged(EventArgs args)
    {
        base.OnSizeChanged(args);
        RoundControl(this, 12);
    }

    private Label Caption(string text)
    {
        return new Label { Text = text, AutoEllipsis = true, UseMnemonic = false, ForeColor = Secondary,
                           Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    }

    private Button Button(string text, Color background, Color foreground)
    {
        var button = new Button { Text = text, Dock = DockStyle.Fill, Margin = new Padding(3),
                                  FlatStyle = FlatStyle.Flat, BackColor = background, ForeColor = foreground,
                                  UseVisualStyleBackColor = false, AccessibleName = text };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(background, 0.13f);
        button.SizeChanged += (sender, args) => RoundControl(button, 6);
        return button;
    }

    private Button HeaderButton(string glyph, string name)
    {
        var button = Button(glyph, Page, Ink);
        button.Font = new Font("Segoe MDL2 Assets", 10);
        button.Margin = new Padding(2, 8, 2, 8);
        button.AccessibleName = name;
        hints.SetToolTip(button, name);
        return button;
    }

    private sealed class DeviceChoice
    {
        public readonly string Id;
        private readonly string label;

        public DeviceChoice(string id, string label)
        {
            Id = id;
            this.label = label;
        }

        public override string ToString() { return label; }
    }

    private ComboBox DevicePicker(string name)
    {
        var picker = new ComboBox {
            AccessibleName = name, Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 0),
            DropDownStyle = ComboBoxStyle.DropDownList, DrawMode = DrawMode.OwnerDrawFixed,
            FlatStyle = FlatStyle.Flat, BackColor = Tile, ForeColor = Ink,
            ItemHeight = 24, IntegralHeight = false, DropDownHeight = 132
        };
        picker.DrawItem += (sender, args) => {
            bool selected = (args.State & DrawItemState.Selected) != 0;
            bool inField = (args.State & DrawItemState.ComboBoxEdit) != 0;
            using (var fill = new SolidBrush(selected && !inField ? Border : Tile))
                args.Graphics.FillRectangle(fill, args.Bounds);
            if (args.Index >= 0)
            {
                var bounds = args.Bounds;
                bounds.Inflate(-7, 0);
                TextRenderer.DrawText(args.Graphics, picker.Items[args.Index].ToString(), picker.Font, bounds,
                    Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                         TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            if (inField) args.DrawFocusRectangle();
        };
        return picker;
    }

    private TableLayoutPanel BuildSettingsView()
    {
        var view = new TableLayoutPanel {
            Dock = DockStyle.Fill, BackColor = Card, Padding = new Padding(16, 11, 16, 11),
            Margin = Padding.Empty, ColumnCount = 1, RowCount = 7, Visible = false
        };
        view.SizeChanged += (sender, args) => RoundControl(view, 8);
        view.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 36, 27, 38, 27, 38 })
            view.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        view.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        view.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        var title = Caption("Устройства вывода");
        title.Font = new Font("Segoe UI Semibold", 13);
        title.ForeColor = Ink;
        view.Controls.Add(title, 0, 0);
        view.Controls.Add(Caption("Наушники"), 0, 1);
        view.Controls.Add(headphonesChoice, 0, 2);
        view.Controls.Add(Caption("Колонки"), 0, 3);
        view.Controls.Add(speakersChoice, 0, 4);

        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        var back = Button("Назад", Tile, Ink);
        back.Click += (sender, args) => CloseSettings();
        actions.Controls.Add(back, 1, 0);
        actions.Controls.Add(saveSettings, 2, 0);
        view.Controls.Add(actions, 0, 6);
        return view;
    }

    private void OpenSettings()
    {
        editingOutputs = true;
        appViewport.Hide();
        settingsView.Show();
        settingsView.BringToFront();
        headphonesChoice.Items.Clear();
        speakersChoice.Items.Clear();
        saveSettings.Enabled = latestSnapshot != null;
        if (latestSnapshot != null) UpdateDeviceChoices(latestSnapshot);
        RefreshApps(latestSnapshot == null);
    }

    private static string ChosenId(ComboBox picker, string fallback)
    {
        var choice = picker.SelectedItem as DeviceChoice;
        return choice == null ? fallback : choice.Id;
    }

    private static void FillPicker(ComboBox picker, List<AudioItem> outputs, string selectedId)
    {
        picker.BeginUpdate();
        try
        {
            picker.Items.Clear();
            picker.Items.Add(new DeviceChoice("", "Не выбрано"));
            int selected = 0;
            foreach (var device in outputs)
            {
                string label = string.IsNullOrWhiteSpace(device.Device) || device.Device == device.Name
                    ? device.Name : device.Name + " · " + device.Device;
                if (string.Equals(device.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                    selected = picker.Items.Count;
                picker.Items.Add(new DeviceChoice(device.Id, label));
            }
            if (selected == 0 && !string.IsNullOrEmpty(selectedId))
            {
                selected = picker.Items.Count;
                picker.Items.Add(new DeviceChoice(selectedId, "Устройство недоступно"));
            }
            picker.SelectedIndex = selected;
        }
        finally { picker.EndUpdate(); }
    }

    private void UpdateDeviceChoices(AudioSnapshot snapshot)
    {
        string headphonesId = preferences.HeadphonesId ?? (snapshot.Headphones == null ? "" : snapshot.Headphones.Id);
        string speakersId = preferences.SpeakersId ?? (snapshot.Speakers == null ? "" : snapshot.Speakers.Id);
        if (!headphonesChoice.DroppedDown)
            FillPicker(headphonesChoice, snapshot.Outputs, ChosenId(headphonesChoice, headphonesId));
        if (!speakersChoice.DroppedDown)
            FillPicker(speakersChoice, snapshot.Outputs, ChosenId(speakersChoice, speakersId));
        saveSettings.Enabled = true;
        status.Text = snapshot.Outputs.Count == 0 ? "Windows пока не видит устройства вывода." : "";
    }

    private void SaveSettings()
    {
        string headphones = ChosenId(headphonesChoice, "");
        string speakers = ChosenId(speakersChoice, "");
        if (headphones.Length > 0 && string.Equals(headphones, speakers, StringComparison.OrdinalIgnoreCase))
        {
            status.Text = "Выбери разные устройства для наушников и колонок.";
            return;
        }

        var chosen = new OutputPreferences(headphones, speakers);
        try { chosen.Save(); }
        catch (Exception error) { status.Text = "Не удалось сохранить выбор. " + error.Message; return; }
        preferences = chosen;
        latestSnapshot = latestSnapshot.WithPreferences(chosen);
        DisplayApps(latestSnapshot);
        CloseSettings();
    }

    private void CloseSettings()
    {
        editingOutputs = false;
        settingsView.Hide();
        appViewport.Show();
        if (latestSnapshot != null) UpdatePanelStatus(latestSnapshot);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && startHidden)
        {
            startHidden = false;
            if (!IsHandleCreated)
                CreateHandle();
            return;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        hotkey = RegisterHotKey(Handle, HotkeyId, 0x4003, (uint)Keys.A);
    }

    protected override void OnHandleDestroyed(EventArgs args)
    {
        StopMouseHook();
        if (hotkey) UnregisterHotKey(Handle, HotkeyId);
        base.OnHandleDestroyed(args);
    }

    protected override void OnVisibleChanged(EventArgs args)
    {
        base.OnVisibleChanged(args);
        if (Visible && !exiting && mouseHook == IntPtr.Zero)
            mouseHook = SetWindowsHookEx(LowLevelMouseHook, mouseCallback, GetModuleHandle(null), 0);
        else if (!Visible)
            StopMouseHook();
    }

    private void StopMouseHook()
    {
        if (mouseHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(mouseHook);
        mouseHook = IntPtr.Zero;
    }

    private IntPtr ObserveMouse(int code, IntPtr message, IntPtr data)
    {
        if (code == 0 && message.ToInt32() == LeftButtonDown && Visible)
        {
            // POINT is the first field of MSLLHOOKSTRUCT, in screen coordinates.
            var point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, sizeof(int)));
            if (!Bounds.Contains(point))
            {
                lastOutsideClick = Stopwatch.GetTimestamp();
                PostMessage(Handle, DismissMessage, IntPtr.Zero, IntPtr.Zero);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == ShowMessage) OpenPanel();
        if (message.Msg == DismissMessage) HidePanel();
        if (message.Msg == 0x0312 && message.WParam.ToInt32() == HotkeyId) TogglePanel();
        base.WndProc(ref message);
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (!exiting && args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            HidePanel();
        }
        else
        {
            exiting = true;
            slide.Dispose();
            tray.Dispose();
            trayIcon.Dispose();
            trayMenu.Dispose();
            hints.Dispose();
        }
        base.OnFormClosing(args);
    }

    private void TogglePanel()
    {
        if (Visible) HidePanel(); else OpenPanel();
    }

    private void OpenPanel()
    {
        if (!Visible)
        {
            PositionPanel();
            Show();
            BeginSlide();
        }
        else if (!slide.Enabled)
            RefreshApps(false);
        Activate();
    }

    private void PositionPanel()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        int margin = Math.Max(10, (int)(12 * CurrentAutoScaleDimensions.Width / 96));
        dockPosition = new Point(Math.Max(area.Left + margin, area.Right - Width - margin),
                                 Math.Max(area.Top + margin, area.Bottom - Height - margin));
        Location = new Point(dockPosition.X, dockPosition.Y + 13);
    }

    private void BeginSlide()
    {
        slideClock.Restart();
        slide.Start();
    }

    private void AdvanceSlide()
    {
        double progress = Math.Min(1, slideClock.Elapsed.TotalMilliseconds / 175);
        double remaining = Math.Pow(1 - progress, 3);
        var next = new Point(dockPosition.X, dockPosition.Y + (int)(13 * remaining));
        if (Location != next)
            Location = next;
        if (progress >= 1)
        {
            slide.Stop();
            RefreshApps(false);
        }
    }

    private void HidePanel()
    {
        slide.Stop();
        Hide();
    }

    private void ResizeRows()
    {
        foreach (Control row in rows.Controls)
            row.Width = Math.Max(0, rows.Width - SystemInformation.VerticalScrollBarWidth - 3);
    }

    private static bool SameDevice(AudioItem first, AudioItem second)
    {
        if (first == null || second == null) return first == second;
        return first.Id == second.Id && first.Name == second.Name;
    }

    private static bool SameApps(AudioSnapshot first, AudioSnapshot second)
    {
        return first != null &&
            SameDevice(first.Headphones, second.Headphones) && SameDevice(first.Speakers, second.Speakers) &&
            first.Apps.Count == second.Apps.Count &&
            first.Apps.Zip(second.Apps, (a, b) => a.Path == b.Path && a.Name == b.Name &&
                a.Output == b.Output && a.OutputId == b.OutputId && a.Processes.SetEquals(b.Processes)).All(same => same);
    }

    private void DisplayApps(AudioSnapshot snapshot)
    {
        if (SameApps(displayedSnapshot, snapshot)) return;
        var scrollOffset = rows.AutoScrollPosition;
        rows.SuspendLayout();
        try
        {
            foreach (var old in rows.Controls.Cast<Control>().ToArray())
                old.Dispose();
            foreach (var app in snapshot.Apps)
                rows.Controls.Add(MakeRow(app, snapshot));
            if (snapshot.Apps.Count == 0)
                rows.Controls.Add(Caption("Пока нет открытых приложений."));
            ResizeRows();
            displayedSnapshot = snapshot;
        }
        finally { rows.ResumeLayout(); }
        rows.AutoScrollPosition = new Point(-scrollOffset.X, -scrollOffset.Y);
        appViewport.Invalidate(true);
    }

    private void UpdatePanelStatus(AudioSnapshot snapshot)
    {
        if (snapshot.Headphones == null || snapshot.Speakers == null)
            status.Text = "Выход не выбран или недоступен. Проверь настройки ⚙";
        else
            status.Text = hotkey ? "Ctrl+Alt+A · открыть панель из любого приложения"
                                : "Горячая клавиша занята. Панель доступна в трее.";
    }

    private async void RefreshApps(bool showLoading = true)
    {
        if (refreshing) { refreshAgain = true; return; }
        refreshing = true;
        if (showLoading)
            status.Text = editingOutputs ? "Загружаю устройства вывода…" : "Загружаю список приложений…";
        try
        {
            var requested = preferences;
            var snapshot = await Task.Run(() => WindowsAudio.ReadSnapshot(requested));
            if (exiting) return;
            latestSnapshot = requested == preferences ? snapshot : snapshot.WithPreferences(preferences);
            if (!slide.Enabled) DisplayApps(latestSnapshot);
            if (editingOutputs) UpdateDeviceChoices(latestSnapshot);
            else UpdatePanelStatus(latestSnapshot);
        }
        catch (Exception error) { if (!exiting) status.Text = error.Message; }
        finally
        {
            refreshing = false;
            if (refreshAgain && !exiting) { refreshAgain = false; RefreshApps(false); }
        }
    }

    private Control MakeRow(AppEntry app, AudioSnapshot snapshot)
    {
        var row = new TableLayoutPanel {
            Height = (int)(57 * CurrentAutoScaleDimensions.Height / 96), BackColor = Card, ColumnCount = 4, RowCount = 2,
            Margin = new Padding(0, 0, 0, 6), Padding = new Padding(8, 5, 5, 5)
        };
        row.SizeChanged += (sender, args) => RoundControl(row, 8);
        float scale = CurrentAutoScaleDimensions.Width / 96;
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 33 * scale));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 101 * scale));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85 * scale));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 54));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
        var title = Caption(app.Name);
        title.ForeColor = Ink;
        title.Font = RowTitle;
        title.Margin = new Padding(1, 0, 2, 0);
        var current = Caption(app.Output ?? "Сейчас без звука");
        current.Font = RowDetail;
        current.Margin = new Padding(1, 0, 2, 0);
        var icon = new PictureBox {
            Dock = DockStyle.Fill, Margin = new Padding(1, 10, 7, 10), SizeMode = PictureBoxSizeMode.Zoom
        };
        try
        {
            using (var extracted = Icon.ExtractAssociatedIcon(app.Path))
                if (extracted != null) icon.Image = extracted.ToBitmap();
        }
        catch (ArgumentException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
        if (icon.Image == null) icon.Image = SystemIcons.Application.ToBitmap();
        icon.Disposed += (sender, args) => icon.Image.Dispose();
        row.Controls.Add(icon, 0, 0);
        row.SetRowSpan(icon, 2);
        row.Controls.Add(title, 1, 0);
        row.Controls.Add(current, 1, 1);
        hints.SetToolTip(title, app.Path);
        hints.SetToolTip(current, current.Text);
        row.Disposed += (sender, args) => {
            if (!exiting)
            {
                hints.SetToolTip(title, null);
                hints.SetToolTip(current, null);
            }
        };
        AddOutput(row, 2, "Наушники", snapshot.Headphones, app, current);
        AddOutput(row, 3, "Колонки", snapshot.Speakers, app, current);
        current.TextChanged += (sender, args) => {
            hints.SetToolTip(current, current.Text);
        };
        return row;
    }

    private static void PaintOutput(Button button, AudioItem endpoint, string currentId)
    {
        bool selected = endpoint != null && string.Equals(endpoint.Id, currentId, StringComparison.OrdinalIgnoreCase);
        button.BackColor = selected ? Accent : Tile;
        button.ForeColor = selected ? AccentInk : Ink;
        button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(button.BackColor, 0.13f);
    }

    private void AddOutput(TableLayoutPanel row, int column, string name, AudioItem endpoint,
                           AppEntry app, Label current)
    {
        var button = Button(name, Tile, Ink);
        button.Font = RowDetail;
        button.Margin = new Padding(3, 7, 3, 7);
        button.AccessibleName = app.Name + " — " + name;
        button.Enabled = endpoint != null;
        button.Tag = endpoint;
        PaintOutput(button, endpoint, app.OutputId);
        row.Controls.Add(button, column, 0);
        row.SetRowSpan(button, 2);
        if (endpoint != null)
        {
            hints.SetToolTip(button, endpoint.Name + " · " + endpoint.Device);
            button.Click += async (sender, args) =>
            {
                if (switching) return;
                switching = true;
                button.Enabled = false;
                status.Text = "Переключаю " + app.Name + "…";
                try
                {
                    await Task.Run(() => WindowsAudio.SetOutput(app, endpoint.Id));
                    var active = await Task.Run(() => WindowsAudio.ReadItems().Where(i => i.Type == "Application" &&
                        i.State == "Active" && string.Equals(i.Path, app.Path, StringComparison.OrdinalIgnoreCase)).ToList());
                    if (exiting) return;
                    bool observed = active.Count > 0 &&
                        active.All(i => string.Equals(i.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase));
                    if (!current.IsDisposed && observed)
                    {
                        app.Output = endpoint.Name;
                        app.OutputId = endpoint.Id;
                        current.Text = app.Output;
                        foreach (var outputButton in row.Controls.OfType<Button>())
                            PaintOutput(outputButton, outputButton.Tag as AudioItem, app.OutputId);
                    }
                    status.Text = observed ? app.Name + " → " + name : app.Name + " → " + name +
                        ". Если звук остался на старом выходе, перезапусти приложение.";
                }
                catch (Exception error) { if (!exiting) status.Text = error.Message; }
                finally
                {
                    switching = false;
                    if (!button.IsDisposed) button.Enabled = true;
                }
            };
        }
    }

    [STAThread]
    internal static void Main(string[] args)
    {
        bool launchInTray = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        bool first;
        using (var instance = new Mutex(true, "Local\\AudioSwitchPanel-Calmi", out first))
        {
            if (!first)
            {
                if (!launchInTray)
                {
                    var window = FindWindow(null, "Звук приложений");
                    if (window != IntPtr.Zero) PostMessage(window, ShowMessage, IntPtr.Zero, IntPtr.Zero);
                }
                return;
            }
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SwitchPanel(launchInTray));
        }
    }
}
