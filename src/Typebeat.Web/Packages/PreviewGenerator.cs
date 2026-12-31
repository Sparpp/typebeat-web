using System.Diagnostics;
using System.Globalization;
using Typebeat.Web.Storage;

namespace Typebeat.Web.Packages;

/// <summary>
/// Clips a 30-second 128 kbps mp3 preview from a set's audio track by shelling out to ffmpeg
/// (present in the prod runtime image; NOT a package dependency). Start point is the map's
/// PreviewTime, falling back to 40% into the track (duration probed via ffprobe, then via
/// ffmpeg -i output) when it is unset or past the end of the track, as the game does. The clip
/// is as loud as the map plays (its AudioGain). A missing/broken ffmpeg degrades to "no preview",
/// never an upload failure.
/// </summary>
public sealed class PreviewGenerator
{
    public const double ClipSeconds = 30;

    public enum Status
    {
        Generated,
        FfmpegMissing,
        Failed,
    }

    /// <summary>A clip smaller than this holds a quarter of a second at most: ffmpeg writes just a header for a start past the end.</summary>
    private const int min_clip_bytes = 4096;

    private static readonly TimeSpan process_timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// What a map's song can come in, the sound of a video included. ffmpeg goes by a file's content, so without
    /// this list a "song" can be a playlist, and the preview is made of the file it names.
    /// </summary>
    private const string input_formats = "-format_whitelist mp3,ogg,wav,w64,flac,aac,aiff,mov,matroska,avi,flv,asf,mpeg,mpegts";

    /// <summary>
    /// True when an ffmpeg binary responds on PATH. Cheap enough to call per upload; also the
    /// skip condition for the ffmpeg-dependent tests.
    /// </summary>
    public static bool IsFfmpegAvailable()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });

            if (process == null)
                return false;

            process.WaitForExit((int)process_timeout.TotalMilliseconds);
            return process.HasExited && process.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes <c>previews/{setId}.mp3</c> from the given audio bytes.
    /// </summary>
    /// <param name="audio">The full audio track, in one of <see cref="input_formats"/>.</param>
    /// <param name="previewTimeMs">The map's PreviewTime; negative = unset -> 40% fallback, as for one past the end.</param>
    /// <param name="gain">The map's AudioGain, 0 to 4.</param>
    public async Task<Status> GenerateAsync(Stream audio, double previewTimeMs, double gain, long setId, IFileStore store, CancellationToken ct = default)
    {
        if (!IsFfmpegAvailable())
            return Status.FfmpegMissing;

        string inputPath = Path.Combine(Path.GetTempPath(), $"typebeat-preview-{Guid.NewGuid():N}.src");
        string outputPath = Path.ChangeExtension(inputPath, ".mp3");

        try
        {
            await using (var input = File.Create(inputPath))
                await audio.CopyToAsync(input, ct);

            bool made = previewTimeMs >= 0 && await clipAsync(inputPath, outputPath, previewTimeMs / 1000, gain, ct);

            // An unset preview point, or one the track ends before: 40% into the track; 0 when the duration can't be probed.
            if (previewTimeMs < 0 || (made && new FileInfo(outputPath).Length < min_clip_bytes))
                made = await clipAsync(inputPath, outputPath, await probeDurationSecondsAsync(inputPath, ct) * 0.4 ?? 0, gain, ct);

            if (!made)
                return Status.Failed;

            await using (var output = File.OpenRead(outputPath))
                await store.WriteObjectAsync(StoreKeys.Preview(setId), output, ct);

            return Status.Generated;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Status.Failed;
        }
        finally
        {
            File.Delete(inputPath);
            File.Delete(outputPath);
        }
    }

    /// <summary>Where <see cref="GenerateAsync"/> starts the clip of a song without a preview point.</summary>
    public static async Task<double> UnsetStartMsAsync(Stream audio, CancellationToken ct = default)
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"typebeat-preview-{Guid.NewGuid():N}.src");

        try
        {
            await using (var input = File.Create(inputPath))
                await audio.CopyToAsync(input, ct);

            return await probeDurationSecondsAsync(inputPath, ct) * 0.4 * 1000 ?? 0;
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    private static async Task<bool> clipAsync(string inputPath, string outputPath, double startSeconds, double gain, CancellationToken ct)
    {
        // To 16 bits before the encoder: what a boost takes past full scale is cut off there, as in the game.
        string volume = gain == 1 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"-af volume={gain:0.######},aformat=sample_fmts=s16p ");
        string args = string.Create(CultureInfo.InvariantCulture,
            $"-y -v error -ss {startSeconds:0.###} {input_formats} -i \"{inputPath}\" -t {ClipSeconds:0.###} -map 0:a:0 {volume}-codec:a libmp3lame -b:a 128k -f mp3 \"{outputPath}\"");

        var (exitCode, _, _) = await runAsync("ffmpeg", args, ct);

        return exitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
    }

    private static async Task<double?> probeDurationSecondsAsync(string inputPath, CancellationToken ct)
    {
        // ffprobe ships with every ffmpeg distribution, but tolerate its absence.
        try
        {
            var (exitCode, stdout, _) = await runAsync(
                "ffprobe",
                $"-v error {input_formats} -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{inputPath}\"",
                ct);

            if (exitCode == 0 && double.TryParse(stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
                return seconds;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No ffprobe; fall through to the ffmpeg -i parse.
        }

        // `ffmpeg -i x` exits non-zero (no output requested) but prints "Duration: hh:mm:ss.cc".
        var (_, _, stderr) = await runAsync("ffmpeg", $"{input_formats} -i \"{inputPath}\"", ct);

        int idx = stderr.IndexOf("Duration:", StringComparison.Ordinal);

        if (idx >= 0)
        {
            string token = stderr[(idx + "Duration:".Length)..].TrimStart();
            int end = token.IndexOf(',');
            if (end > 0 && TimeSpan.TryParse(token[..end].Trim(), CultureInfo.InvariantCulture, out var span))
                return span.TotalSeconds;
        }

        return null;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> runAsync(string exe, string args, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException($"Failed to start {exe}.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(process_timeout);

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }

        return (process.ExitCode, await stdout, await stderr);
    }
}
