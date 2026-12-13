using MessagePack;

namespace Typebeat.Web.Realtime.Metadata;

/// <summary>
/// MIRROR of the game's <c>Users/UserActivity.cs</c>: what a player is doing, as the metadata hub
/// receives it from <c>UpdateActivity</c> and hands it on inside a <see cref="UserPresence"/>. The
/// server never reads an activity, it only relays it, so the mirror is the wire alone: every union key,
/// every class and every member key of the game's, with none of its display methods. Every class is
/// listed, the ones for features this server does not host included (a playlist game, the daily
/// challenge), because the client decides what it publishes and a key the server cannot read would
/// fail the whole call. Pinned by WireCompat <c>MetadataHubWireTest</c> (union keys and names, and each
/// activity round tripping byte for byte); the workaround pairs are in
/// <see cref="SignalRWorkaroundTypes"/>.
/// </summary>
[MessagePackObject]
[Union(11, typeof(ChoosingBeatmap))]
[Union(12, typeof(InSoloGame))]
[Union(13, typeof(WatchingReplay))]
[Union(14, typeof(SpectatingUser))]
[Union(21, typeof(SearchingForLobby))]
[Union(22, typeof(InLobby))]
[Union(23, typeof(InMultiplayerGame))]
[Union(24, typeof(SpectatingMultiplayerGame))]
[Union(31, typeof(InPlaylistGame))]
[Union(41, typeof(EditingBeatmap))]
[Union(42, typeof(ModdingBeatmap))]
[Union(43, typeof(TestingBeatmap))]
[Union(44, typeof(ReviewingBeatmap))]
[Union(51, typeof(InDailyChallengeLobby))]
[Union(52, typeof(PlayingDailyChallenge))]
public abstract class UserActivity
{
    /// <summary>
    /// The longest text member the hub relays, in UTF-16 code units. An activity is sent on to every
    /// watcher of the player's presence, so a client cannot make the server repeat an arbitrarily long
    /// string to all of them; a longer one is cut (see <see cref="Bounded"/>). Far above any real title:
    /// the game builds it from the map's artist, title and difficulty name.
    /// </summary>
    public const int MAX_TEXT_LENGTH = 256;

    /// <summary>This activity with every text member cut to <see cref="MAX_TEXT_LENGTH"/>.</summary>
    public virtual UserActivity Bounded() => this;

    internal static string Cut(string value)
    {
        if (value.Length <= MAX_TEXT_LENGTH)
            return value;

        int length = MAX_TEXT_LENGTH;

        // Never leave half of a surrogate pair at the end.
        if (char.IsHighSurrogate(value[length - 1]))
            length--;

        return value[..length];
    }

    [MessagePackObject]
    public class ChoosingBeatmap : UserActivity
    {
    }

    [MessagePackObject]
    [Union(12, typeof(InSoloGame))]
    [Union(23, typeof(InMultiplayerGame))]
    [Union(24, typeof(SpectatingMultiplayerGame))]
    [Union(31, typeof(InPlaylistGame))]
    [Union(52, typeof(PlayingDailyChallenge))]
    public abstract class InGame : UserActivity
    {
        [Key(0)]
        public int BeatmapID { get; set; }

        [Key(1)]
        public string BeatmapDisplayTitle { get; set; } = string.Empty;

        [Key(2)]
        public int RulesetID { get; set; }

        [Key(3)]
        public string RulesetPlayingVerb { get; set; } = string.Empty;

        public override UserActivity Bounded()
        {
            BeatmapDisplayTitle = Cut(BeatmapDisplayTitle ?? string.Empty);
            RulesetPlayingVerb = Cut(RulesetPlayingVerb ?? string.Empty);
            return this;
        }
    }

    [MessagePackObject]
    public class InSoloGame : InGame
    {
    }

    [MessagePackObject]
    public class InMultiplayerGame : InGame
    {
    }

    [MessagePackObject]
    public class InPlaylistGame : InGame
    {
    }

    [MessagePackObject]
    public class TestingBeatmap : EditingBeatmap
    {
    }

    [MessagePackObject]
    public class EditingBeatmap : UserActivity
    {
        [Key(0)]
        public int BeatmapID { get; set; }

        [Key(1)]
        public string BeatmapDisplayTitle { get; set; } = string.Empty;

        public override UserActivity Bounded()
        {
            BeatmapDisplayTitle = Cut(BeatmapDisplayTitle ?? string.Empty);
            return this;
        }
    }

    [MessagePackObject]
    public class ModdingBeatmap : EditingBeatmap
    {
    }

    [MessagePackObject]
    public class ReviewingBeatmap : EditingBeatmap
    {
    }

    [MessagePackObject]
    public class WatchingReplay : UserActivity
    {
        [Key(0)]
        public long ScoreID { get; set; }

        [Key(1)]
        public string PlayerName { get; set; } = string.Empty;

        [Key(2)]
        public int BeatmapID { get; set; }

        [Key(3)]
        public string? BeatmapDisplayTitle { get; set; }

        public override UserActivity Bounded()
        {
            PlayerName = Cut(PlayerName ?? string.Empty);

            if (BeatmapDisplayTitle != null)
                BeatmapDisplayTitle = Cut(BeatmapDisplayTitle);

            return this;
        }
    }

    [MessagePackObject]
    public class SpectatingUser : WatchingReplay
    {
    }

    [MessagePackObject]
    public class SpectatingMultiplayerGame : InGame
    {
    }

    [MessagePackObject]
    public class SearchingForLobby : UserActivity
    {
    }

    [MessagePackObject]
    public class InLobby : UserActivity
    {
        [Key(0)]
        public long RoomID { get; set; }

        [Key(1)]
        public string RoomName { get; set; } = string.Empty;

        public override UserActivity Bounded()
        {
            RoomName = Cut(RoomName ?? string.Empty);
            return this;
        }
    }

    [MessagePackObject]
    public class InDailyChallengeLobby : UserActivity
    {
    }

    [MessagePackObject]
    public class PlayingDailyChallenge : InGame
    {
    }
}
