using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NostromoInfoPanel;

/// <summary>
/// Gets, renews, stores and revokes the Discord sign-in. Uses PKCE, so no client secret is needed;
/// renewing and revoking require "Public Client" to be on in the app's OAuth2 settings.
/// </summary>
internal sealed class DiscordAuth(string clientId) : IDisposable
{
    private sealed record StoredToken(string ClientId, string Access, string Refresh, DateTimeOffset Expires);

    private static readonly string TokenFile = Path.Combine(UserData.Folder, "discord-token.bin");
    private static readonly TimeSpan RenewEarly = TimeSpan.FromHours(1);

    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "DiscordRpcClient/1.0" } },
    };

    /// <summary>Returns the stored access token, renewed if necessary, or null if the user has to approve the app.</summary>
    public async Task<string?> GetToken(CancellationToken cancel)
    {
        if (Load() is not { } token) return null;
        if (token.Expires - RenewEarly > DateTimeOffset.UtcNow) return token.Access;
        return await Request(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = token.Refresh }, cancel);
    }

    /// <summary>Exchanges an approval code for an access token. Returns null if Discord rejects it.</summary>
    public Task<string?> Exchange(string code, string verifier, CancellationToken cancel) =>
        Request(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier }, cancel);

    public static void Forget()
    {
        try { File.Delete(TokenFile); }
        catch (DirectoryNotFoundException) { } // nothing was ever stored
    }

    /// <summary>
    /// Deletes and revokes the stored sign-in unless it belongs to the given app (null: whatever it belongs to).
    /// No sign-in may be running, or it could store its token again. Returns what went wrong, or null.
    /// </summary>
    public static async Task<string?> SignOutUnless(string? clientId)
    {
        const string removeApp = "To end it, remove the app in Discord under User Settings > Authorized Apps";
        if (!File.Exists(TokenFile)) return null;
        var token = Read();
        if (clientId is not null && (token is null || token.ClientId == clientId)) return null;

        // Delete first, so that being offline doesn't leave the file behind. If that fails, revoking matters all the more.
        string? problem = null;
        try { Forget(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = $"Discord sign-in file not deleted: {e.Message.TrimEnd('.')}"; }

        if (token is null) return problem ?? $"Discord sign-in deleted, but it was unreadable and so not revoked. {removeApp}";
        using var auth = new DiscordAuth(token.ClientId);
        if (await auth.Revoke(token)) return problem;
        return $"{problem ?? "Discord sign-in deleted"}. Discord could not be told to revoke it. {removeApp}";
    }

    public static (string Verifier, string Challenge) CreateProof()
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private async Task<string?> Request(Dictionary<string, string> form, CancellationToken cancel)
    {
        form["client_id"] = clientId;
        // Not cancelled once sent: Discord could issue a token that is never stored, and so can't be revoked later.
        cancel.ThrowIfCancellationRequested();
        using var response = await _http.PostAsync("https://discord.com/api/oauth2/token", new FormUrlEncodedContent(form), CancellationToken.None);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) return null; // refused, not a network problem
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken.None));
        var root = json.RootElement;
        var token = new StoredToken(clientId, root.GetProperty("access_token").GetString()!, root.GetProperty("refresh_token").GetString()!,
            DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32()));
        Save(token);
        return token.Access;
    }

    // Revoking the refresh token also ends the access tokens that came with it.
    private async Task<bool> Revoke(StoredToken token)
    {
        var form = new Dictionary<string, string>
        {
            ["token"] = token.Refresh,
            ["token_type_hint"] = "refresh_token",
            ["client_id"] = clientId,
        };
        try
        {
            using var response = await _http.PostAsync("https://discord.com/api/oauth2/token/revoke", new FormUrlEncodedContent(form));
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return false; } // offline or timed out
    }

    private StoredToken? Load() => Read() is { } token && token.ClientId == clientId ? token : null;

    private static StoredToken? Read()
    {
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<StoredToken>(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { return null; }
    }

    private static void Save(StoredToken token)
    {
        Directory.CreateDirectory(UserData.Folder);
        File.WriteAllBytes(TokenFile, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(token), null, DataProtectionScope.CurrentUser));
    }

    public void Dispose() => _http.Dispose();
}
