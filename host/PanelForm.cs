using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace NostromoInfoPanel;

/// <summary>Shows the web panel full screen on the wide display and feeds it readings once a second.</summary>
public sealed class PanelForm : Form
{
    private const string UiHost = "panel.local";
    private const double PanelAspect = 3; // the 3840x1100 panel is ~3.5:1; ultrawide monitors are ~2.4:1
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private const int ServiceGraceTicks = 5; // time to connect to the sensor service before saying it is missing
    private const int GameSettleTicks = 3;

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
    private readonly CancellationTokenSource _closing = new();
    private readonly bool _onPanel;
    private Settings _settings = new();
    private Backlight? _backlight; // null if the panel's backlight can't be controlled
    private DiscordVoiceChannels? _voice;
    private CancellationTokenSource? _voiceRun;
    private Task _voiceEnded = Task.CompletedTask; // never fails
    private SettingsForm? _settingsForm;

    public PanelForm()
    {
        Text = "NostromoInfoPanel";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor = Color.Black;
        StartPosition = FormStartPosition.Manual;
        Controls.Add(_web);

        var panel = Screen.AllScreens.FirstOrDefault(s => (double)s.Bounds.Width / s.Bounds.Height > PanelAspect);
        _onPanel = panel is not null;
        if (panel is not null)
        {
            FormBorderStyle = FormBorderStyle.None;
            Bounds = panel.Bounds;
        }
        else
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            Bounds = new Rectangle(area.X, area.Y, area.Width, area.Width * 1100 / 3840);
        }
    }

    // Appear without taking focus from whatever is in use on the main monitor.
    protected override bool ShowWithoutActivation => true;

    // On the panel, taps must not take focus either: that can minimise a full-screen game.
    protected override CreateParams CreateParams
    {
        get
        {
            const int noActivate = 0x08000000;
            var p = base.CreateParams;
            if (_onPanel) p.ExStyle |= noActivate;
            return p;
        }
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NostromoInfoPanel", "WebView2");
            await _web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(userDataFolder: data));

            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping(UiHost, Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (_, a) => a.Cancel = new Uri(a.Uri).Host != UiHost;
            core.WebMessageReceived += (_, a) => { if (new Uri(a.Source).Host == UiHost) Receive(a.WebMessageAsJson); };

            var loaded = new TaskCompletionSource();
            core.NavigationCompleted += (_, _) => loaded.TrySetResult();
            core.Navigate($"https://{UiHost}/index.html");
            await loaded.Task;

            Send(new { type = "log", text = "Panel started" });
            _settings = UserData.Load();
            await StartDisplay();
            _ = Task.Run(() => FeedSensors(_closing.Token));
            StartVoice();
            if (_onPanel) WatchForGames();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "NostromoInfoPanel could not start");
            Close();
        }
    }

    private async Task FeedSensors(CancellationToken cancel)
    {
        try
        {
            using var sensors = new SensorReader();
            Post(new { type = "hardware", names = new { cpu = sensors.CpuName, gpu = sensors.GpuName } });
            using var timer = new PeriodicTimer(Interval);
            sensors.Read(); // rates and loads need a first sample to compare against
            var tick = 0;
            while (await timer.WaitForNextTickAsync(cancel))
            {
                var values = sensors.Read();
                Post(new { type = "sensors", values });
                tick++;
                if (tick == 1) Post(new { type = "link", text = "Online" });
                if (tick == ServiceGraceTicks && values["cpuTemp"] is null)
                    Post(new { type = "log", text = "No CPU temp: sensor service or PawnIO not available" });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Post(new { type = "link", text = "Offline" });
            Post(new { type = "log", text = $"Sensors stopped: {ex.Message}" });
        }
    }

    /// <summary>Handles what the page's control bar asks for. These are the only requests it can make.</summary>
    private void Receive(string json)
    {
        var message = JsonSerializer.Deserialize<JsonElement>(json);
        switch (message.GetProperty("type").GetString())
        {
            case "display" when _settings.Display is not null: // null until StartDisplay has finished
                _settings = _settings with { Display = _settings.Display! with { Brightness = message.GetProperty("brightness").GetInt32() } };
                _backlight?.Set(message.GetProperty("now").GetInt32()); // differs from the saved level when blank or in a game
                if (message.GetProperty("save").GetBoolean()) SaveSettings();
                break;
            case "settings" when _settings.Display is not null: OpenSettings(); break;
            case "close": BeginInvoke(Close); break;
        }
    }

    private async Task StartDisplay()
    {
        // Without a dedicated panel the window is on a normal monitor, whose brightness isn't ours to change.
        var backlight = _onPanel ? new Backlight(Handle) : null;
        var current = backlight is null ? null : await Task.Run(backlight.Read);
        var display = _settings.Display ?? new(Brightness: current ?? 100);
        _settings = _settings with { Display = display };
        if (current is not null)
        {
            _backlight = backlight;
            _backlight!.Set(display.Brightness);
        }
        Send(new { type = "display", brightness = display.Brightness, backlight = current is not null });
    }

    // Tells the page when a full-screen game starts or ends, once it has lasted long enough not to be a quick switch.
    private void WatchForGames()
    {
        var playing = false;
        var ticks = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) =>
        {
            var now = _settings.Display!.DimForGames && FullScreen.IsActive(Bounds);
            ticks = now == playing ? 0 : ticks + 1;
            if (ticks < GameSettleTicks) return;
            (playing, ticks) = (now, 0);
            Send(new { type = "game", playing, level = _settings.Display.GameBrightness });
        };
        FormClosed += (_, _) => timer.Dispose();
        timer.Start();
    }

    private void OpenSettings()
    {
        if (_settingsForm is null)
        {
            _settingsForm = new SettingsForm(_settings, () => _voice, clientId =>
            {
                _settings = _settings with { Discord = new(clientId, _settings.Discord?.VoiceChannels ?? []) };
                SaveSettings();
                StartVoice();
            });
            _settingsForm.FormClosed += (_, _) =>
            {
                if (_settingsForm.DialogResult == DialogResult.OK)
                {
                    var discordChanged = !SameDiscord(_settings.Discord, _settingsForm.Discord);
                    _settings = _settings with { Discord = _settingsForm.Discord, Display = _settings.Display! with { DimForGames = _settingsForm.DimForGames, GameBrightness = _settingsForm.GameBrightness } };
                    SaveSettings();
                    if (discordChanged) StartVoice();
                }
                _settingsForm = null;
            };
            _settingsForm.Show();
        }
        _settingsForm.Activate();
    }

    private static bool SameDiscord(DiscordSettings? a, DiscordSettings? b) =>
        a?.ClientId == b?.ClientId && (a?.VoiceChannels ?? []).SequenceEqual(b?.VoiceChannels ?? []);

    private void SaveSettings()
    {
        try { UserData.Save(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Send(new { type = "log", text = $"Settings not saved: {ex.Message}" });
        }
    }

    // Also restarts it, after the settings change. A stored sign-in that the settings no longer use is ended first,
    // whether they just changed or did so before the panel was last closed.
    private void StartVoice()
    {
        _voiceRun?.Cancel();
        _voice = null;
        Send(new { type = "voice", channels = Array.Empty<object>() });

        var discord = _settings.Discord;
        var previous = _voiceEnded;
        var run = _voiceRun = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var voice = _voice = discord is null ? null : new DiscordVoiceChannels(discord, message => { if (!run.IsCancellationRequested) Post(message); });
        _voiceEnded = Task.Run(async () =>
        {
            await previous; // it could still be renewing the sign-in, which stores it again
            try
            {
                if (await DiscordAuth.SignOutUnless(discord?.ClientId) is { } problem) Post(new { type = "log", text = problem });
                if (voice is not null) await voice.Run(run.Token);
            }
            catch (Exception ex) { Post(new { type = "log", text = $"Discord stopped: {ex.Message}" }); }
        });
    }

    private void Post(object message)
    {
        try { BeginInvoke(() => Send(message)); }
        catch (InvalidOperationException) { } // the window closed in the meantime
    }

    private void Send(object message) => _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing.Cancel();
        _backlight?.Finish(_settings.Display!.Brightness); // don't leave the monitor dark
        base.OnFormClosing(e);
    }
}
