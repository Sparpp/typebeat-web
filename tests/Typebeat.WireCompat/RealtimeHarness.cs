using Dapper;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using typebeat.Game.Online;

namespace Typebeat.WireCompat;

/// <summary>
/// What the realtime hub tests share (<see cref="SpectatorHubWireTest"/>, <see cref="MultiplayerHubWireTest"/>):
/// a hub connection built the way the game builds one, and players and maps of a test's own.
/// </summary>
internal static class RealtimeHarness
{
    public const string VERSION_HASH = "0123456789abcdef0123456789abcdef";

    public sealed record TestUser(int Id, string Username, string Token);

    /// <summary>
    /// A connection exactly as <c>HubClientConnector.BuildConnectionAsync</c> makes one, over the
    /// in-process server: WebSockets, the bearer from the AccessTokenProvider (the .NET client sends
    /// it as the Authorization header of both the negotiate request and the upgrade), the game's
    /// headers, and the game's MessagePack options. With <paramref name="tokenInQueryOnly"/> it skips
    /// negotiation and carries the token as <c>access_token</c> on the upgrade alone.
    /// </summary>
    public static HubConnection Connect(string hubPath, string token, bool tokenInQueryOnly = false)
    {
        var server = ServerFixture.Factory.Server;

        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, hubPath), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Headers.Add(HubClientConnector.VERSION_HASH_HEADER, VERSION_HASH);
                options.Headers.Add(HubClientConnector.CLIENT_SESSION_ID_HEADER, Guid.NewGuid().ToString());

                if (tokenInQueryOnly)
                    options.SkipNegotiation = true;
                else
                    options.AccessTokenProvider = () => Task.FromResult<string?>(token);

                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    var uri = context.Uri;

                    if (tokenInQueryOnly)
                        uri = new Uri(uri + (uri.Query.Length == 0 ? "?" : "&") + "access_token=" + Uri.EscapeDataString(token));
                    else
                        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + token;

                    return await client.ConnectAsync(uri, cancellationToken);
                };
            });

        builder.AddMessagePackProtocol(options =>
        {
            options.SerializerOptions = SignalRUnionWorkaroundResolver.OPTIONS;
        });

        return builder.Build();
    }

    public static async Task<TestUser> CreateUserAsync()
    {
        string username = "wc_rt_" + Guid.NewGuid().ToString("N")[..10];

        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO users (username, email, password_hash, country_code, verified_at)
            VALUES (@username, @email, 'x', 'US', now())
            RETURNING id
            """,
            new { username, email = username + "@example.com" });

        await conn.ExecuteAsync("INSERT INTO user_stats (user_id) VALUES (@id)", new { id });

        var (access, _) = await ServerFixture.IssueTokenAsync(id);
        return new TestUser((int)id, username, access);
    }

    /// <summary>Restricts a player in the database, as a moderator would while their connections stay open.</summary>
    public static async Task RestrictAsync(int userId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE users SET restricted = true WHERE id = @id", new { id = (long)userId });
    }

    /// <summary>A ranked map on a set of the test's own, so its submissions move no board another test reads.</summary>
    public static async Task<long> CreateBeatmapAsync(string title)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        long setId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmapsets (owner_id, title, artist, status)
            VALUES (@ownerId, @title, 'Harness', 'ranked')
            RETURNING id
            """,
            new { ownerId = ServerFixture.OwnerUserId, title });

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            VALUES (@setId, 'type!beat', 0, @checksum, 60, 30, 1.5, 'map.osu')
            RETURNING id
            """,
            new { setId, checksum = Guid.NewGuid().ToString("N") });
    }

    /// <summary>Another difficulty of the same set as <paramref name="beatmapId"/> (a freestyle pick).</summary>
    public static async Task<long> CreateDifficultyAsync(long beatmapId, string version)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();

        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO beatmaps
                (set_id, version_name, ruleset_id, checksum_md5, total_length_s, drain_length_s, difficulty_rating, filename)
            SELECT set_id, @version, 0, @checksum, 60, 30, 2.5, 'map.osu' FROM beatmaps WHERE id = @beatmapId
            RETURNING id
            """,
            new { beatmapId, version, checksum = Guid.NewGuid().ToString("N") });
    }

    public static async Task<string> ChecksumOf(long beatmapId)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        return await conn.ExecuteScalarAsync<string>("SELECT checksum_md5 FROM beatmaps WHERE id = @beatmapId", new { beatmapId }) ?? string.Empty;
    }

    /// <summary>Moves a score token's start back, so the play-time gate counts the submission as a whole play.</summary>
    public static async Task BackdateTokenAsync(long scoreToken)
    {
        await using var conn = new NpgsqlConnection(ServerFixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("UPDATE score_tokens SET created_at = now() - interval '400 seconds' WHERE id = @id", new { id = scoreToken });
    }
}
