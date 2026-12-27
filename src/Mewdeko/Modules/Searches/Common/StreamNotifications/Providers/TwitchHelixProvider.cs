using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Mewdeko.Modules.Searches.Common.StreamNotifications.Models;
using Serilog;
using ILogger = Serilog.ILogger;

namespace Mewdeko.Modules.Searches.Common.StreamNotifications.Providers;

/// <inheritdoc />
public class TwitchHelixProvider : Provider
{
    private static readonly ILogger Logger = Log.ForContext<TwitchHelixProvider>();
    private readonly string clientId;
    private readonly string clientSecret;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly SemaphoreSlim tokenLock = new(1, 1);
    private string? cachedToken;
    private DateTimeOffset tokenExpiresAt;

    /// <inheritdoc />
    public TwitchHelixProvider(IHttpClientFactory httpClientFactory, IBotCredentials credsProvider)
    {
        this.httpClientFactory = httpClientFactory;
        clientId = credsProvider.TwitchClientId;
        clientSecret = credsProvider.TwitchClientSecret;

        Logger.Information("Initializing with ClientId: {ClientId}, HasSecret: {HasSecret}",
            string.IsNullOrEmpty(clientId) ? "(empty)" : clientId[..Math.Min(8, clientId.Length)] + "...",
            !string.IsNullOrEmpty(clientSecret));
    }

    private static Regex Regex { get; } = new(@"twitch.tv/(?<name>[\w\d\-_]+)/?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <inheritdoc />
    public override FType Platform => FType.Twitch;

    private async Task<string?> GetTokenAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(cachedToken) && DateTimeOffset.UtcNow < tokenExpiresAt)
            return cachedToken;

        await tokenLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!forceRefresh && !string.IsNullOrEmpty(cachedToken) && DateTimeOffset.UtcNow < tokenExpiresAt)
                return cachedToken;

            if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
                return null;

            using var http = httpClientFactory.CreateClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["grant_type"] = "client_credentials"
            });

            using var response = await http.PostAsync("https://id.twitch.tv/oauth2/token", content)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Warning("Failed to fetch Twitch app token: HTTP {StatusCode}", (int)response.StatusCode);
                cachedToken = null;
                tokenExpiresAt = DateTimeOffset.MinValue;
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("access_token", out var tokenProp) ||
                string.IsNullOrWhiteSpace(tokenProp.GetString()))
                return null;

            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expProp) &&
                            expProp.TryGetInt32(out var seconds)
                ? seconds
                : 3600;

            cachedToken = tokenProp.GetString();
            tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 300));
            return cachedToken;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Exception while getting Twitch access token: {ErrorMessage}", ex.Message);
            return null;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    private async Task<string?> GetHelixStringAsync(string url)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetTokenAsync(attempt > 0).ConfigureAwait(false);
            if (token is null)
                return null;

            using var http = httpClientFactory.CreateClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("Client-Id", clientId);
            req.Headers.Add("Authorization", $"Bearer {token}");

            using var res = await http.SendAsync(req).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                Logger.Warning("Twitch Helix returned 401 for {Url}, refreshing app token and retrying", url);
                continue;
            }

            if (!res.IsSuccessStatusCode)
            {
                Logger.Warning("Twitch Helix request failed with HTTP {StatusCode} for {Url}",
                    (int)res.StatusCode, url);
                return null;
            }

            return await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        return null;
    }

    /// <inheritdoc />
    public override Task<bool> IsValidUrl(string url)
    {
        return Task.FromResult(Regex.IsMatch(url));
    }

    /// <inheritdoc />
    public override Task<StreamData?> GetStreamDataByUrlAsync(string url)
    {
        var match = Regex.Match(url);
        if (!match.Success) return Task.FromResult<StreamData?>(null);
        var name = match.Groups["name"].Value;
        return GetStreamDataAsync(name);
    }

    /// <inheritdoc />
    public override async Task<StreamData?> GetStreamDataAsync(string login)
    {
        var data = await GetStreamDataAsync([login]).ConfigureAwait(false);
        return data.FirstOrDefault();
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyCollection<StreamData>> GetStreamDataAsync(List<string> logins)
    {
        if (logins.Count == 0)
            return [];

        var loginsSet = logins.Select(x => x.ToLowerInvariant())
            .Distinct()
            .ToHashSet();

        var dataDict = new Dictionary<string, StreamData>();

        foreach (var chunk in logins.Chunk(100))
        {
            try
            {
                var url = $"https://api.twitch.tv/helix/users?{chunk.Select(x => $"login={x}").Join('&')}&first=100";
                var str = await GetHelixStringAsync(url).ConfigureAwait(false);
                if (str is null)
                    return [];

                var resObj = JsonSerializer.Deserialize<HelixUsersResponse>(str);
                if (resObj?.Data is null || resObj.Data.Count == 0)
                    continue;

                foreach (var user in resObj.Data)
                {
                    var lowerLogin = user.Login.ToLowerInvariant();
                    if (loginsSet.Remove(lowerLogin))
                        dataDict[lowerLogin] = UserToStreamData(user);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Error querying Twitch Helix users");
                return [];
            }
        }

        if (loginsSet.Count > 0)
        {
            foreach (var login in loginsSet)
                FailingStreams.TryAdd(login, DateTime.UtcNow);
        }

        foreach (var chunk in dataDict.Keys.Chunk(100))
        {
            try
            {
                var url =
                    $"https://api.twitch.tv/helix/streams?{chunk.Select(x => $"user_login={x}").Join('&')}&first=100";
                var str = await GetHelixStringAsync(url).ConfigureAwait(false);
                if (str is null)
                    return [];

                var res = JsonSerializer.Deserialize<HelixStreamsResponse>(str);
                if (res?.Data is null || res.Data.Count == 0)
                    continue;

                foreach (var helixStreamData in res.Data)
                {
                    var login = helixStreamData.UserLogin.ToLowerInvariant();
                    if (dataDict.TryGetValue(login, out var old))
                        dataDict[login] = FillStreamData(old, helixStreamData);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Error querying Twitch Helix streams");
                return [];
            }
        }

        return dataDict.Values.ToList();
    }

    private static StreamData UserToStreamData(HelixUsersResponse.User user)
    {
        return new StreamData
        {
            UniqueName = user.Login,
            Name = user.DisplayName,
            AvatarUrl = user.ProfileImageUrl,
            IsLive = false,
            StreamUrl = $"https://twitch.tv/{user.Login}",
            StreamType = FType.Twitch,
            Preview = user.OfflineImageUrl,
            ChannelId = user.Id
        };
    }

    private static StreamData FillStreamData(StreamData partial, HelixStreamsResponse.StreamData apiData)
    {
        return partial with
        {
            StreamType = FType.Twitch,
            Viewers = apiData.ViewerCount,
            Title = apiData.Title,
            IsLive = apiData.Type == "live",
            Preview = apiData.ThumbnailUrl
                .Replace("{width}", "640")
                .Replace("{height}", "480"),
            Game = apiData.GameName
        };
    }
}
