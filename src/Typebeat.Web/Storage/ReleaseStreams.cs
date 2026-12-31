using System.Text.Json;
using System.Text.RegularExpressions;

namespace Typebeat.Web.Storage;

/// <summary>
/// Tells the game where its test releases, the Tactile stream, are different from Linear, the releases everybody gets. The game only
/// offers Tactile there.
///
/// <para>Both streams are update feeds in <c>downloads/releases/</c>: <c>releases.win.json</c> is Linear's for Windows and
/// <c>releases.win-tactile.json</c> Tactile's. They share one row of numbers, and a player on Tactile gets the newer build of the two.
/// So Tactile has a build of its own where its newest is newer than Linear's and was not made from the same source, which each
/// release names in its notes ("Source: ", the git tree it was built from). Releases from before that line are told apart by their numbers alone.</para>
/// </summary>
public static partial class ReleaseStreams
{
    /// <summary>The platforms with an update feed, by the name of Linear's channel.</summary>
    public static readonly string[] Channels = ["win", "linux", "osx", "osx-x64"];

    /// <summary>The channels where Tactile has a build that isn't the same as Linear's.</summary>
    public static async Task<List<string>> TactileChannelsAsync(IFileStore store, CancellationToken ct = default)
    {
        var differ = new List<string>();

        foreach (string channel in Channels)
        {
            if (Differs(await readAsync(store, channel, ct), await readAsync(store, $"{channel}-tactile", ct)))
                differ.Add(channel);
        }

        return differ;
    }

    /// <param name="linear">Linear's feed for a platform, null when it has none.</param>
    /// <param name="tactile">Tactile's.</param>
    public static bool Differs(string? linear, string? tactile)
    {
        if (newestIn(tactile) is not { } test)
            return false;

        if (newestIn(linear) is not { } everybodys)
            return true;

        return test.Version > everybodys.Version && (test.Source == null || test.Source != everybodys.Source);
    }

    private static async Task<string?> readAsync(IFileStore store, string channel, CancellationToken ct)
    {
        await using var stream = await store.OpenObjectReadAsync(StoreKeys.Release($"releases.{channel}.json"), ct);

        if (stream == null)
            return null;

        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    private static Release? newestIn(string? feed)
    {
        if (feed == null)
            return null;

        Release? newest = null;

        foreach (var asset in JsonSerializer.Deserialize<Feed>(feed)?.Assets ?? [])
        {
            if (asset.Type != "Full" || !Version.TryParse(asset.Version, out var version) || version <= newest?.Version)
                continue;

            string? source = sourceLine().Match(asset.NotesMarkdown ?? string.Empty) is { Success: true } match ? match.Groups[1].Value : null;
            newest = new Release(version, source);
        }

        return newest;
    }

    [GeneratedRegex(@"^Source: ([0-9a-f]{40,64})\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex sourceLine();

    private sealed record Release(Version Version, string? Source);

    private sealed record Feed(Asset[]? Assets);

    private sealed record Asset(string? Version, string? Type, string? NotesMarkdown);
}
