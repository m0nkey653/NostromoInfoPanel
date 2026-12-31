using System.Text.Json;

namespace NostromoInfoPanel;

/// <summary>Something in Discord with a name: a server or a channel.</summary>
internal sealed record Named(string Id, string Name)
{
    public override string ToString() => Name; // what lists show
}

/// <summary>
/// Watches who is in the configured voice channels. It only ever signs in, subscribes to events and reads
/// channels: nothing here joins, mutes or changes anything in Discord.
/// </summary>
internal sealed class DiscordVoiceChannels(DiscordSettings settings, Action<object> post)
{
    private sealed record Member(string Id, string Name, bool Muted, bool Deafened);
    private sealed record Channel(string Id, string Name, string? ServerId, List<Member> Members);

    private static readonly string[] ChannelEvents = ["VOICE_STATE_CREATE", "VOICE_STATE_UPDATE", "VOICE_STATE_DELETE"];
    private static readonly TimeSpan NotRunningDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(30); // Discord limits how often apps connect
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(150);

    private readonly HashSet<string> _unreadable = [];
    private List<Channel> _channels = [];
    private volatile DiscordConnection? _connected;
    private string? _lastProblem;

    /// <summary>True once signed in, when servers and channels can be listed.</summary>
    public bool Connected => _connected is not null;

    /// <summary>True if the sign-in was turned down, which ends this run.</summary>
    public bool Refused { get; private set; }

    /// <summary>The channels being watched, with names, and the server each belongs to.</summary>
    public IReadOnlyList<(Named Channel, string? ServerId)> Watched => [.. _channels.Select(c => (new Named(c.Id, c.Name), c.ServerId))];

    public async Task<List<Named>> ListServers(CancellationToken cancel) =>
        [.. ToNamed((await List("GET_GUILDS", new { }, cancel)).GetProperty("guilds")).OrderBy(s => s.Name)];

    public async Task<List<Named>> ListVoiceChannels(string serverId, CancellationToken cancel)
    {
        const int voice = 2, stage = 13;
        var all = (await List("GET_CHANNELS", new { guild_id = serverId }, cancel)).GetProperty("channels");
        return [.. ToNamed(all, c => c.GetProperty("type").GetInt32() is voice or stage)];
    }

    private Task<JsonElement> List(string cmd, object args, CancellationToken cancel) =>
        (_connected ?? throw new IOException("Discord isn't connected")).Request(cmd, args, cancel);

    private static IEnumerable<Named> ToNamed(JsonElement list, Func<JsonElement, bool>? filter = null) =>
        list.EnumerateArray().Where(filter ?? (_ => true))
            .Select(e => new Named(DiscordConnection.Text(e, "id")!, DiscordConnection.Text(e, "name") ?? "Unnamed"));

    public async Task Run(CancellationToken cancel)
    {
        using var auth = new DiscordAuth(settings.ClientId);
        while (!cancel.IsCancellationRequested)
        {
            var delay = ReconnectDelay;
            try
            {
                await using var discord = new DiscordConnection();
                await discord.Open(settings.ClientId, cancel);
                if (!await SignIn(discord, auth, cancel))
                {
                    Refused = true;
                    return; // don't keep asking after a "no"
                }
                _connected = discord;
                await Watch(discord, cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (TimeoutException) { delay = NotRunningDelay; } // no pipe: Discord isn't running
            catch (Exception e) { Problem(e.Message.StartsWith("Discord") ? e.Message : $"Discord: {e.Message}"); }
            finally { _connected = null; }

            _channels = [];
            Publish();
            try { await Task.Delay(delay, cancel); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> SignIn(DiscordConnection discord, DiscordAuth auth, CancellationToken cancel)
    {
        if (await auth.GetToken(cancel) is { } stored)
        {
            try
            {
                await discord.Request("AUTHENTICATE", new { access_token = stored }, cancel);
                return true;
            }
            catch (DiscordException) { DiscordAuth.Forget(); } // revoked: ask again
        }

        Log("Approve the panel in Discord");
        var (verifier, challenge) = DiscordAuth.CreateProof();
        string code;
        try
        {
            var reply = await discord.Request("AUTHORIZE", new
            {
                client_id = settings.ClientId,
                scopes = new[] { "rpc" },
                code_challenge = challenge,
                code_challenge_method = "S256",
            }, cancel, waitForUser: true);
            code = reply.GetProperty("code").GetString()!;
        }
        catch (DiscordException e)
        {
            Log($"Discord not approved: {e.Message}. Choose Connect in Settings to try again");
            return false;
        }

        if (await auth.Exchange(code, verifier, cancel) is not { } token)
        {
            Log("Discord refused the sign-in. Check the app's OAuth2 settings");
            return false;
        }
        await discord.Request("AUTHENTICATE", new { access_token = token }, cancel);
        return true;
    }

    private async Task Watch(DiscordConnection discord, CancellationToken cancel)
    {
        // Subscribe before the first read, so nothing is missed in between.
        foreach (var id in settings.VoiceChannels)
            foreach (var evt in ChannelEvents)
            {
                try { await discord.Request("SUBSCRIBE", new { channel_id = id }, cancel, evt); }
                catch (DiscordException) { } // the read below reports it
            }
        await ReadChannels(discord, cancel);
        _lastProblem = null;
        Log("Discord connected");

        while (true)
        {
            // Voice events don't say which channel they are about, so any of them means reading the channels again.
            await discord.NextEvent(cancel);
            await Task.Delay(Settle, cancel); // one read covers a burst of changes
            while (discord.TryNextEvent(out _)) { }
            await ReadChannels(discord, cancel);
        }
    }

    private async Task ReadChannels(DiscordConnection discord, CancellationToken cancel)
    {
        var channels = new List<Channel>();
        foreach (var id in settings.VoiceChannels)
        {
            try
            {
                var c = await discord.Request("GET_CHANNEL", new { channel_id = id }, cancel);
                channels.Add(new(id, DiscordConnection.Text(c, "name") ?? id, DiscordConnection.Text(c, "guild_id"),
                    [.. c.GetProperty("voice_states").EnumerateArray().Select(ToMember)]));
                _unreadable.Remove(id);
            }
            catch (DiscordException e)
            {
                if (_unreadable.Add(id)) Log($"Voice channel {id}: {e.Message}");
            }
        }
        _channels = channels;
        Publish();
    }

    private static Member ToMember(JsonElement entry)
    {
        var user = entry.GetProperty("user");
        var state = entry.GetProperty("voice_state");
        bool Is(string flag) => state.TryGetProperty(flag, out var v) && v.ValueKind == JsonValueKind.True;
        var name = DiscordConnection.Text(entry, "nick") ?? DiscordConnection.Text(user, "global_name") ?? DiscordConnection.Text(user, "username");
        return new(DiscordConnection.Text(user, "id")!, name ?? "Unknown",
            Is("mute") || Is("self_mute") || Is("suppress"), Is("deaf") || Is("self_deaf"));
    }

    private void Publish() => post(new
    {
        type = "voice",
        channels = _channels.Select(c => new
        {
            id = c.Id,
            name = c.Name,
            members = c.Members.Select(m => new { id = m.Id, name = m.Name, muted = m.Muted, deafened = m.Deafened }),
        }).ToList(),
    });

    private void Log(string text) => post(new { type = "log", text });

    // Retries repeat, so report each problem once.
    private void Problem(string text)
    {
        if (text != _lastProblem) Log(text);
        _lastProblem = text;
    }
}
