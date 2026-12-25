using System.Diagnostics;
using System.Runtime.Versioning;
using Dapper;
using Npgsql;

namespace Typebeat.Web.Tests.Website;

/// <summary>
/// The scripts the box runs (deploy/*.sh), run for real with the commands around them replaced by small
/// ones in a folder at the front of PATH. They are Linux scripts, so elsewhere the tests are ignored.
/// </summary>
[UnsupportedOSPlatform("windows")]
public class DeployScriptsTest
{
    private string dir = null!;

    [SetUp]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("the deploy scripts run on Linux only");

        dir = Directory.CreateTempSubdirectory("typebeat-deploy-").FullName;
        Directory.CreateDirectory(backups);
        File.WriteAllText(Path.Combine(dir, ".env"), "POSTGRES_PASSWORD=x\n");
    }

    [TearDown]
    public void TearDown()
    {
        if (dir != null!)
            Directory.Delete(dir, true);
    }

    private string backups => Path.Combine(dir, "backups");

    [Test]
    public void TheUploadsBackup_WritesItsFirstArchive_OnAnEmptyVolume()
    {
        var (exit, output) = backup("appdata", du: 0);

        Assert.That(exit, Is.Zero, output);
        Assert.That(Directory.GetFiles(backups, "appdata_*.tar.gz"), Has.Length.EqualTo(1), output);
    }

    [Test]
    public void TheUploadsBackup_GoesOn_WhenAFileVanishesDuringTheSizeCheck()
    {
        archive("appdata_20260101T000000Z.tar.gz");

        var (exit, output) = backup("appdata", du: 1);

        Assert.That(exit, Is.Zero, output);
        Assert.That(Directory.GetFiles(backups, "appdata_*.tar.gz"), Has.Length.EqualTo(2), output);
    }

    [Test]
    public void TheUploadsBackup_KeepsTheNewestOldArchive_AndSweepsWhatAKilledRunLeft()
    {
        archive("appdata_20260101T000000Z.tar.gz", hoursOld: 400);
        archive("appdata_20260108T000000Z.tar.gz", hoursOld: 200);
        archive("appdata_20260108T000001Z.tar.gz.partial", hoursOld: 200);

        var (exit, output) = backup("appdata", du: 0);

        Assert.That(exit, Is.Zero, output);
        Assert.That(File.Exists(Path.Combine(backups, "appdata_20260108T000000Z.tar.gz")), Is.True);
        Assert.That(Directory.GetFiles(backups), Has.Length.EqualTo(2), output);
    }

    [Test]
    public void ABackupThatStops_SaysSo()
    {
        // The database container answers nothing but an exit code.
        var (exit, output) = backup("db", du: 0);

        Assert.That(exit, Is.Not.Zero);
        Assert.That(output, Does.Contain("backup FAILED (db)"));
    }

    [Test]
    public async Task VerifyUser_TellsAMatchFromSomeoneVerifiedAndFromAnUnknownName()
    {
        string name = await userAsync();

        Assert.That(onTheBox("verify-user.sh", name), Is.EqualTo((0, $"verified: {name}\n")));
        Assert.That(onTheBox("verify-user.sh", name), Is.EqualTo((0, $"already verified: {name}\n")));
        Assert.That(onTheBox("verify-user.sh", name + "x"), Is.EqualTo((1, $"no such user: {name}x\n")));
    }

    [Test]
    public async Task SetReviewer_TellsAMatchFromSomeoneWhoHasItAndFromAnUnknownName()
    {
        string name = await userAsync();

        Assert.That(onTheBox("set-reviewer.sh", name, "on"), Is.EqualTo((0, $"map_reviewer on: {name}\n")));
        Assert.That(onTheBox("set-reviewer.sh", name, "on"), Is.EqualTo((0, $"already on: {name}\n")));
        Assert.That(onTheBox("set-reviewer.sh", name + "x", "on"), Is.EqualTo((1, $"no such user: {name}x\n")));
    }

    private (int Exit, string Output) backup(string mode, int du)
    {
        command("mountpoint", "exit 0");
        command("df", """case "$1" in -BG) printf 'Avail\n 500G\n' ;; *) printf 'header\nfs 1 1 524288000 1%% /\n' ;; esac""");
        command("docker", $"""
            case "$*" in
              *" du "*) printf '123\tdata\n'; exit {du} ;;
              *" tar "*) exec tar czf - -C "{dir}" .env ;;
              *) exit 3 ;;
            esac
            """);

        return run(Path.Combine(JsHarness.RepoRoot(), "deploy", "backup.sh"), mode);
    }

    /// <summary>One of the scripts that ask the database container, with psql going to this run's database instead.</summary>
    private (int Exit, string Output) onTheBox(string script, params string[] args)
    {
        if (!File.Exists("/usr/bin/psql"))
            Assert.Ignore("psql is not installed");

        var db = new NpgsqlConnectionStringBuilder(WebsiteFixture.ConnectionString);
        command("docker", $"""
            while [ "$1" != psql ]; do shift; done
            shift
            args=()
            while [ $# -gt 0 ]; do case "$1" in -U|-d) shift 2 ;; *) args+=("$1"); shift ;; esac; done
            exec psql "host={db.Host} port={db.Port} dbname={db.Database} user={db.Username} password={db.Password}" "${"{args[@]}"}"
            """);

        string text = File.ReadAllText(Path.Combine(JsHarness.RepoRoot(), "deploy", script));
        string copy = Path.Combine(dir, script);
        File.WriteAllText(copy, text.Replace("/opt/typebeat-web/deploy/.env", Path.Combine(dir, ".env")));
        return run(copy, args);
    }

    private void archive(string name, int hoursOld = 24)
    {
        string path = Path.Combine(backups, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursOld));
    }

    private void command(string name, string body)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName, name);
        File.WriteAllText(path, "#!/usr/bin/env bash\n" + body.ReplaceLineEndings("\n") + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private (int Exit, string Output) run(string script, params string[] args)
    {
        var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(script);
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        psi.Environment["PATH"] = Path.Combine(dir, "bin") + ":" + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["BACKUP_DIR"] = backups;
        psi.Environment["BACKUP_ENV_FILE"] = Path.Combine(dir, ".env");

        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static async Task<string> userAsync()
    {
        string name = "ds" + Guid.NewGuid().ToString("N")[..10];
        await using var conn = new NpgsqlConnection(WebsiteFixture.ConnectionString);
        await conn.ExecuteAsync(
            "INSERT INTO users (username, email, password_hash, country_code) VALUES (@name, @email, 'x', 'US')",
            new { name, email = name + "@example.com" });
        return name;
    }
}
