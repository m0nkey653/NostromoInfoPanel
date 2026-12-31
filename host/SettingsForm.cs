namespace NostromoInfoPanel;

/// <summary>Chooses the Discord app, voice channels and automatic dimming. Opens on the main monitor, not the panel.</summary>
internal sealed class SettingsForm : Form
{
    private const int MaxChannels = 3; // as many as the panel has room for
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<DiscordVoiceChannels?> _discord;
    private readonly Action<string> _connect;
    private readonly CancellationTokenSource _closing = new();
    private readonly List<Named> _chosen = [];
    private string? _preferredServer;
    private bool _filling;

    private readonly TextBox _clientId = new() { Width = 230 };
    private readonly Button _connectButton = new() { Text = "Connect", AutoSize = true };
    private readonly ComboBox _servers = new() { Width = 340, DropDownStyle = ComboBoxStyle.DropDownList, Enabled = false };
    private readonly CheckedListBox _channels = new() { Width = 340, Height = 190, CheckOnClick = true, IntegralHeight = false };
    private readonly Label _summary = new() { AutoSize = true, MaximumSize = new Size(340, 0), Margin = new Padding(3, 6, 3, 12) };
    private readonly CheckBox _dimForGames = new() { Text = "Dim during full-screen games and video, to", AutoSize = true, Margin = new Padding(3, 6, 3, 16) };
    private readonly NumericUpDown _gameBrightness = new() { Width = 56, Margin = new Padding(3, 3, 3, 16) };

    public bool DimForGames => _dimForGames.Checked;
    public int GameBrightness => (int)_gameBrightness.Value;

    /// <summary>What was chosen; null when Discord is left empty.</summary>
    public DiscordSettings? Discord { get; private set; }

    /// <param name="discord">Gets the current Discord connection, which changes when connecting.</param>
    /// <param name="connect">Connects with a client ID.</param>
    public SettingsForm(Settings settings, Func<DiscordVoiceChannels?> discord, Action<string> connect)
    {
        (_discord, _connect) = (discord, connect);
        var current = settings.Discord;
        var display = settings.Display ?? new();
        _dimForGames.Checked = _gameBrightness.Enabled = display.DimForGames;
        _gameBrightness.Value = Math.Clamp(display.GameBrightness, 0, 100);
        _dimForGames.CheckedChanged += (_, _) => _gameBrightness.Enabled = _dimForGames.Checked;
        Text = "NostromoInfoPanel settings";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _clientId.Text = current?.ClientId;
        var watched = discord()?.Watched ?? [];
        _preferredServer = watched.FirstOrDefault().ServerId;
        foreach (var id in current?.VoiceChannels ?? [])
            _chosen.Add(watched.FirstOrDefault(w => w.Channel.Id == id).Channel ?? new(id, $"Unknown channel ({id})"));

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(16) };
        void Row(string label, Control control)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 7, 12, 3) });
            grid.Controls.Add(control);
        }
        static FlowLayoutPanel Side(params Control[] controls)
        {
            var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            panel.Controls.AddRange(controls);
            return panel;
        }
        var save = new Button { Text = "Save", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true };
        Row("Discord client ID", Side(_clientId, _connectButton));
        Row("Server", _servers);
        Row("Voice channels", _channels);
        Row("", _summary);
        Row("Display", Side(_dimForGames, _gameBrightness, new Label { Text = "%", AutoSize = true, Margin = new Padding(0, 7, 3, 3) }));
        Row("", Side(save, cancel));
        Controls.Add(grid);
        AcceptButton = save;
        CancelButton = cancel;

        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close();
        _connectButton.Click += async (_, _) =>
        {
            if (!ValidClientId()) return;
            _connect(_clientId.Text.Trim());
            await LoadServers();
        };
        _servers.SelectedIndexChanged += async (_, _) => await LoadChannels();
        _channels.ItemCheck += OnCheck;
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
        if (_discord() is null) _summary.Text = "Enter your Discord app's client ID, then choose Connect.";
        else await LoadServers();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closing.Cancel();
        base.OnFormClosed(e);
    }

    private async Task LoadServers()
    {
        _connectButton.Enabled = _servers.Enabled = false;
        _servers.Items.Clear();
        _channels.Items.Clear();
        try
        {
            if (_discord()?.Connected != true) _summary.Text = "Waiting for Discord. If it asks, approve the panel there.";
            while (_discord()?.Connected != true)
            {
                if (_discord()?.Refused == true) throw new IOException("Discord sign-in wasn't approved");
                await Task.Delay(PollInterval, _closing.Token);
            }

            var servers = await _discord()!.ListServers(_closing.Token);
            _servers.Items.AddRange([.. servers]);
            _servers.Enabled = true;
            ShowSummary();
            if (servers.Count > 0) _servers.SelectedIndex = Math.Max(0, servers.FindIndex(s => s.Id == _preferredServer));
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or DiscordException) { _summary.Text = $"{e.Message}. Choose Connect to try again."; }
        if (!IsDisposed) _connectButton.Enabled = true;
    }

    private async Task LoadChannels()
    {
        _channels.Items.Clear();
        if (_servers.SelectedItem is not Named server || _discord() is not { } discord) return;
        try
        {
            var channels = await discord.ListVoiceChannels(server.Id, _closing.Token);
            if (_servers.SelectedItem as Named != server) return; // another server was picked meanwhile
            _filling = true;
            foreach (var c in channels) _channels.Items.Add(c, _chosen.Any(o => o.Id == c.Id));
            _filling = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or DiscordException) { _summary.Text = $"{e.Message}. Choose Connect to try again."; }
    }

    private void OnCheck(object? sender, ItemCheckEventArgs e)
    {
        if (_filling) return;
        var channel = (Named)_channels.Items[e.Index];
        if (e.NewValue != CheckState.Checked) _chosen.RemoveAll(c => c.Id == channel.Id);
        else if (_chosen.Count < MaxChannels) _chosen.Add(channel);
        else
        {
            e.NewValue = CheckState.Unchecked;
            _summary.Text = $"The panel has room for {MaxChannels}. Untick one first.";
            return;
        }
        ShowSummary();
    }

    private void ShowSummary() => _summary.Text = _chosen.Count == 0
        ? $"Tick up to {MaxChannels} channels."
        : $"Showing {_chosen.Count} of {MaxChannels}: {string.Join(", ", _chosen.Select(c => c.Name))}";

    private bool ValidClientId()
    {
        var id = _clientId.Text.Trim();
        if (id.Length is >= 15 and <= 20 && id.All(char.IsAsciiDigit)) return true;
        MessageBox.Show(this, "That isn't a client ID. It's a long number, on your Discord app's OAuth2 page.", Text);
        return false;
    }

    private void Save()
    {
        var client = _clientId.Text.Trim();
        if (client != "" && !ValidClientId()) return;
        Discord = client == "" ? null : new(client, [.. _chosen.Select(c => c.Id)]);
        DialogResult = DialogResult.OK;
        Close();
    }
}
