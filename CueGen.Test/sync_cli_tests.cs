using CueGen.Sync;
using CueGen.Workflow;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SQLite;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace CueGen.Test
{
    // Runs the real CLI process against a generated SQLCipher database in WAL mode, as Rekordbox 7 uses,
    // and a loopback server.
    [TestFixture]
    public class SyncCliTests
    {
        private const string MatchedId = "1001", OtherId = "1002";
        private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private static readonly string Revision = new string('a', 40);

        private string dir, path, statePath;
        private FakeServer server;

        [SetUp]
        public void Setup()
        {
            // Characters that need escaping in a SQLite URI.
            dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "rekordbot cli é#50%25 " + Guid.NewGuid().ToString("N"))).FullName;
            path = Path.Combine(dir, "master.db");
            statePath = Path.Combine(dir, "state", "sync-state.json");
            CreateDatabase();
            server = new FakeServer();
        }

        [TearDown]
        public void Cleanup()
        {
            server?.Dispose();
            Directory.Delete(dir, true);
        }

        private SQLiteConnection Open(bool readOnly = false, string database = null) =>
            new(new Generator(new Config { DatabasePath = database ?? path, DryRun = readOnly }).ConnectionString);

        private void CreateDatabase()
        {
            var audio = Path.Combine(dir, "audio.mp3");
            File.WriteAllText(audio, "abc");
            using (var db = Open())
            {
                Assert.That(db.ExecuteScalar<string>("PRAGMA journal_mode=WAL"), Is.EqualTo("wal"));
                db.CreateTable<Content>();
                db.CreateTable<Artist>();
                db.CreateTable<Cue>();
                db.CreateTable<ContentCue>();
                db.CreateTable<MyTag>();
                db.CreateTable<SongMyTag>();
                db.CreateTable<Playlist>();
                db.CreateTable<SongPlaylist>();
                db.CreateTable<Key>();
                db.CreateTable<Genre>();
                db.Execute("CREATE TABLE djmdProperty (DBID VARCHAR(255) PRIMARY KEY, DBVersion VARCHAR(255))");
                db.Execute("INSERT INTO djmdProperty (DBID, DBVersion) VALUES ('1', '6000')");
                db.Execute("CREATE TABLE agentRegistry (registry_id VARCHAR(255) PRIMARY KEY, int_1 INTEGER)");
                db.Execute("INSERT INTO agentRegistry (registry_id, int_1) VALUES ('localUpdateCount', 42)");

                db.Insert(new Content { ID = MatchedId, UUID = "c1", Title = "Matched", FolderPath = audio, ISRC = "USABC1234567" });
                db.Insert(new Content { ID = OtherId, UUID = "c2", Title = "Other", FolderPath = Path.Combine(dir, "other.mp3"), Commnt = "mine" });
                db.Insert(new Playlist { ID = "2001", UUID = "p1", Name = "My set", ParentID = "root", Seq = 1 });
                db.Insert(new SongPlaylist { ID = "sp1", UUID = "sp1", PlaylistID = "2001", ContentID = MatchedId, TrackNo = 1 });
                db.Insert(new SongPlaylist { ID = "sp2", UUID = "sp2", PlaylistID = "2001", ContentID = OtherId, TrackNo = 2 });
                db.Insert(new Cue { ID = "3001", UUID = "q1", ContentID = MatchedId, InMsec = 5000, Kind = 0, Comment = "my cue" });
                db.Insert(new MyTag { ID = "4001", UUID = "t1", Name = "Personal", ParentId = "root", Seq = 1, Attribute = 1 });
                db.Insert(new MyTag { ID = "4002", UUID = "t2", Name = "Favourite", ParentId = "4001", Seq = 1, Attribute = 0 });
                db.Insert(new SongMyTag { ID = "st1", UUID = "st1", MyTagID = "4002", ContentID = MatchedId, TrackNo = 1 });
            }
            var header = File.ReadAllBytes(path).Take(15).ToArray();
            Assert.That(Encoding.ASCII.GetString(header), Is.Not.EqualTo("SQLite format 3"));
            Assert.That(Sidecars(), Is.Empty);
        }

        private string[] Sidecars() => new[] { "-wal", "-shm", "-journal" }.Where(s => File.Exists(path + s)).ToArray();
        private string[] Backups() => Directory.GetFiles(dir, "*.sync-backup.*");
        private string[] Files() => Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToArray();

        // Everything the sync does not manage: must survive it unchanged.
        private string UserData()
        {
            using var db = Open(readOnly: true);
            return JsonConvert.SerializeObject(new object[]
            {
                db.Table<Playlist>().ToList(),
                db.Table<SongPlaylist>().OrderBy(s => s.ID).ToList(),
                db.Table<Content>().Where(c => c.ID == OtherId).ToList(),
                db.Table<Cue>().Where(c => c.ID == "3001").ToList(),
                db.Table<MyTag>().Where(t => t.ID == "4001" || t.ID == "4002").OrderBy(t => t.ID).ToList(),
                db.Table<SongMyTag>().Where(s => s.ID == "st1").ToList()
            });
        }

        private long Counter()
        {
            using var db = Open(readOnly: true);
            return LocalUsnFixture.Read(db);
        }

        private (int Genres, int HotCues) Managed()
        {
            using var db = Open(readOnly: true);
            return (db.ExecuteScalar<int>("SELECT count(*) FROM djmdSongMyTag s JOIN djmdMyTag t ON t.ID=s.MyTagID WHERE s.ContentID=? AND t.Name='House'", MatchedId),
                db.ExecuteScalar<int>("SELECT count(*) FROM djmdCue WHERE ContentID=? AND Kind=1 AND InMsec=1000", MatchedId));
        }

        private (int ExitCode, string Output, string Error) Run(params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = dir, // no .env here
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false
            };
            start.ArgumentList.Add(Path.Combine(TestContext.CurrentContext.TestDirectory, "CueGen.Console.dll"));
            foreach (var argument in arguments.Append("--db=" + path))
                start.ArgumentList.Add(argument);
            start.Environment["REKORDBOT_AGENT_TOKEN"] = "rbt_test";
            start.Environment["REKORDBOT_SERVER_URL"] = server.Url;
            start.Environment["REKORDBOT_SYNC_STATE"] = statePath;

            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60000))
            {
                process.Kill(true);
                Assert.Fail("The CLI did not exit within 60 s");
            }
            return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }

        private JObject Sync(int exitCode, params string[] arguments)
        {
            if (RekordboxSafety.IsRekordboxRunning())
                Assert.Ignore("A real Rekordbox process is running: the CLI would defer");
            var result = Run(arguments.Prepend("--sync").ToArray());
            Assert.That(result.ExitCode, Is.EqualTo(exitCode), result.Output + result.Error);
            return JObject.Parse(result.Output);
        }

        private void AssertReportSucceeds()
        {
            var result = Run("--rekordbox-report");
            Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
            Assert.That(result.Output, Does.Contain("6000"));
        }

        [Test]
        public void ReportLeavesDatabaseAndDirectoryUntouched()
        {
            var before = File.ReadAllBytes(path);
            var files = Files();
            AssertReportSucceeds();
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Files(), Is.EqualTo(files));
        }

        [Test]
        public void DryRunPlansWithoutWritingOrReporting()
        {
            var before = File.ReadAllBytes(path);
            var files = Files();
            var output = Sync(0, "--dryrun");
            Assert.That((string)output["planned"].Single()["outcome"], Is.EqualTo("would-apply"));
            Assert.That((bool)output["planned"][0]["changed"], Is.True);
            Assert.That(output["planned"][0]["deferred_reason"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(output["deferred_reason"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Files(), Is.EqualTo(files));
            Assert.That(server.Reports, Is.Empty);
        }

        [Test]
        public void ReportThenDryRunThenApplyThenReplayThenRestore()
        {
            var original = File.ReadAllBytes(path);
            var userData = UserData();
            AssertReportSucceeds();
            Sync(0, "--dryrun");

            var applied = Sync(0);
            Assert.That((int)applied["applied"], Is.EqualTo(1), applied.ToString());
            Assert.That((bool)applied["deferred"], Is.False);
            Assert.That(applied["deferred_reason"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That((bool)applied["results"].Single()["changed"], Is.True);
            var backup = Backups().Single();
            Assert.That((string)applied["backup"], Is.EqualTo(backup));
            Assert.That(File.ReadAllBytes(backup), Is.EqualTo(original));
            Assert.That((string)JObject.Parse(server.Reports.Single())["status"], Is.EqualTo("applied"));
            Assert.That(Managed(), Is.EqualTo((1, 1)));
            Assert.That(UserData(), Is.EqualTo(userData));
            Assert.That(Sidecars(), Is.Empty);

            using (var db = Open(readOnly: true))
            {
                var written = db.Table<MyTag>().Select(t => t.rb_local_usn)
                    .Concat(db.Table<SongMyTag>().Select(s => s.rb_local_usn))
                    .Concat(db.Table<Cue>().Select(q => q.rb_local_usn))
                    .Concat(db.Table<ContentCue>().Select(q => q.rb_local_usn))
                    .Where(value => value.HasValue).Select(value => value.Value).OrderBy(value => value).ToList();
                Assert.That(written, Is.Not.Empty);
                Assert.That(written, Is.EqualTo(Enumerable.Range(43, written.Count)));
                Assert.That(LocalUsnFixture.Read(db), Is.EqualTo(written.Last()));
            }

            var after = File.ReadAllBytes(path);
            var replayed = Sync(0);
            Assert.That((bool)replayed["results"].Single()["changed"], Is.False);
            Assert.That(replayed["backup"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(Backups(), Is.EqualTo(new[] { backup }));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(after));

            File.Copy(backup, path, overwrite: true);
            Assert.That(Managed(), Is.EqualTo((0, 0)));
            Assert.That(UserData(), Is.EqualTo(userData));
            statePath = Path.Combine(dir, "state-2", "sync-state.json");
            Assert.That((bool)Sync(0)["results"].Single()["changed"], Is.True);
            Assert.That(Managed(), Is.EqualTo((1, 1)));
            Assert.That(UserData(), Is.EqualTo(userData));
        }

        [Test]
        public void AudioDirDownloadsAMissingTrackForImport()
        {
            server.Isrc = "USZZZ7654321"; // not in the database
            var before = File.ReadAllBytes(path);
            var audioDir = Path.Combine(dir, "new audio");
            var file = Path.Combine(audioDir, "x [ba7816bf8f01].mp3");

            var planned = Sync(0, "--dryrun", "--audio-dir=" + audioDir);
            Assert.That((string)planned["planned"].Single()["outcome"], Is.EqualTo("would-download"));
            Assert.That((string)planned["planned"][0]["audio_path"], Is.EqualTo(file));
            Assert.That(Directory.Exists(audioDir), Is.False);

            server.AudioFails = true;
            var retry = Sync(3, "--audio-dir=" + audioDir);
            Assert.That((int)retry["retry"], Is.EqualTo(1));
            Assert.That((int)retry["skipped"], Is.Zero);
            Assert.That((string)retry["results"].Single()["status"], Is.EqualTo("retry"));
            var failure = JObject.Parse(server.Reports.Single());
            Assert.That((string)failure["status"], Is.EqualTo("failed"));
            Assert.That((string)failure["reason"], Is.EqualTo(SyncReasons.AudioUnavailable));

            server.AudioFails = false;
            Assert.That(retry["import_xml"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(File.Exists(Path.Combine(audioDir, "rekordbot-import.xml")), Is.False, "a failed download is never offered");

            var ready = Sync(0, "--audio-dir=" + audioDir, "--path-map=Z:=/");
            Assert.That((int)ready["ready_to_import"], Is.EqualTo(1));
            var xml = (string)ready["import_xml"];
            Assert.That(xml, Is.EqualTo(Path.Combine(audioDir, "rekordbot-import.xml")));
            var listed = File.ReadAllBytes(xml);
            Assert.That(Encoding.UTF8.GetString(listed), Does.Contain("Entries=\"1\"").And.Contain("%5Bba7816bf8f01%5D.mp3"));
            Assert.That((int)ready["unchanged"], Is.Zero);

            // Nothing new: the same JSON on one line, and no second report.
            server.FeedIsQuiet = true;
            var again = Run("--sync", "--db=" + path, "--audio-dir=" + audioDir, "--path-map=Z:=/");
            Assert.That(again.ExitCode, Is.Zero, again.Output + again.Error);
            var hasIdentity = OperatingSystem.IsLinux() || OperatingSystem.IsWindows();
            var unchanged = JObject.Parse(hasIdentity ? again.Output.Split('\n').Single(l => l.StartsWith("{")) : again.Output);
            Assert.That((int)unchanged["unchanged"], Is.EqualTo(hasIdentity ? 1 : 0));
            Assert.That(unchanged.Properties().Select(p => p.Name), Is.EqualTo(ready.Properties().Select(p => p.Name)));
            Assert.That(JToken.DeepEquals(unchanged["results"], ready["results"]), Is.True);
            Assert.That((string)unchanged["import_xml"], Is.EqualTo(xml));
            Assert.That(server.Reports.Count, Is.EqualTo(2), "one failure, one ready");
            Assert.That(File.ReadAllBytes(xml), Is.EqualTo(listed));
            Assert.That((int)ready["pending"], Is.Zero);
            Assert.That((string)ready["results"].Single()["audio_path"], Is.EqualTo(file));
            Assert.That(File.ReadAllText(file), Is.EqualTo("abc"));
            Assert.That(server.Reports.Skip(1), Is.Not.Empty.And.All.Contains(SyncReasons.AudioReady));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        }

        [Test]
        public void RetryIsShownAndAnUnfinishedOneExitsWithWorkLeft()
        {
            server.OffersRetry = true;
            var planned = Sync(0, "--dryrun")["planned"].Single();
            Assert.That((long)planned["retry_id"], Is.EqualTo(7));
            Assert.That((string)planned["outcome"], Is.EqualTo("would-apply"));

            server.Isrc = "USZZZ7654321"; // not in the database
            server.AudioFails = true;
            var unfinished = Sync(3, "--audio-dir=" + Path.Combine(dir, "audio files"));
            Assert.That((int)unfinished["pending"], Is.EqualTo(1));
            Assert.That((long)unfinished["results"].Single()["retry_id"], Is.EqualTo(7));
            var failure = JObject.Parse(server.Reports.Single());
            Assert.That((string)failure["status"], Is.EqualTo("failed"));
            Assert.That((long)failure["retry_id"], Is.EqualTo(7));

            // The failed report closed the retry; the journal still applies the track.
            server.OffersRetry = false;
            server.Isrc = "USABC1234567";
            var applied = Sync(0);
            Assert.That((int)applied["applied"], Is.EqualTo(1));
            Assert.That((string)JObject.Parse(server.Reports.Last())["status"], Is.EqualTo("applied"));
            Assert.That((long?)applied["results"].Single()["retry_id"], Is.Null);
        }

        [Test]
        public void VersionPrintsTheBuildAndExits()
        {
            var version = typeof(Generator).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
            var result = Run("--version");
            Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
            Assert.That(result.Output.Trim(), Is.EqualTo(version));
            Assert.That(server.Reports, Is.Empty);
        }

        [Test]
        public void AudioDirNeedsSyncAndAFolder()
        {
            Assert.That(Run("--audio-dir=" + Path.Combine(dir, "a")).ExitCode, Is.EqualTo(1));
            Assert.That(Run("--sync", "--audio-dir= ").ExitCode, Is.EqualTo(1));
            Assert.That(server.Reports, Is.Empty);
        }

        [Test]
        public void ExistingWalDefersWithItsCauseAndIsKept()
        {
            var before = File.ReadAllBytes(path);
            var wal = Encoding.ASCII.GetBytes("not ours");
            File.WriteAllBytes(path + "-wal", wal);

            var output = Sync(3);
            Assert.That((bool)output["deferred"], Is.True);
            Assert.That((string)output["deferred_reason"], Is.EqualTo("sidecar_files"));
            Assert.That((int)output["pending"], Is.EqualTo(1));

            var planned = Sync(0, "--dryrun");
            Assert.That((string)planned["deferred_reason"], Is.EqualTo("sidecar_files"));
            Assert.That((string)planned["planned"].Single()["outcome"], Is.EqualTo("would-defer"));
            Assert.That((string)planned["planned"][0]["deferred_reason"], Is.EqualTo("sidecar_files"));

            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(path + "-wal"), Is.EqualTo(wal));
            Assert.That(Sidecars(), Is.EqualTo(new[] { "-wal" }));
            Assert.That(Backups(), Is.Empty);
            Assert.That(server.Reports, Is.Empty);
        }

        // What a killed process leaves: an empty -wal and the 32 KB shared-memory index.
        private void LeaveEmptySidecars()
        {
            File.WriteAllBytes(path + "-wal", Array.Empty<byte>());
            File.WriteAllBytes(path + "-shm", new byte[32768]);
        }

        [Test]
        public void EmptyWalLeftByAStopIsRecoveredAndTheTrackApplied()
        {
            var original = File.ReadAllBytes(path);
            var userData = UserData();
            LeaveEmptySidecars();

            var applied = Sync(0);
            Assert.That((int)applied["applied"], Is.EqualTo(1), applied.ToString());
            Assert.That(applied["deferred_reason"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(File.ReadAllBytes(Backups().Single()), Is.EqualTo(original));
            Assert.That((string)JObject.Parse(server.Reports.Single())["status"], Is.EqualTo("applied"));
            Assert.That(Managed(), Is.EqualTo((1, 1)));
            Assert.That(UserData(), Is.EqualTo(userData));
            Assert.That(Sidecars(), Is.Empty);

            var written = File.ReadAllBytes(path);
            LeaveEmptySidecars();
            Sync(0);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(written));
            Assert.That(Backups(), Has.Length.EqualTo(1));
        }

        [Test]
        public void EmptyWalIsKeptByADryRun()
        {
            var before = File.ReadAllBytes(path);
            LeaveEmptySidecars();
            var shm = File.ReadAllBytes(path + "-shm");
            var files = Files();

            var planned = Sync(0, "--dryrun");
            Assert.That((string)planned["planned"].Single()["outcome"], Is.EqualTo("would-defer"));
            Assert.That((string)planned["deferred_reason"], Is.EqualTo("sidecar_files"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(new FileInfo(path + "-wal").Length, Is.Zero);
            Assert.That(File.ReadAllBytes(path + "-shm"), Is.EqualTo(shm));
            Assert.That(Files(), Is.EqualTo(files));
            Assert.That(server.Reports, Is.Empty);
        }

        [Test]
        public void EmptyWalOfADatabaseOpenInAnotherProcessDefers()
        {
            var before = File.ReadAllBytes(path);
            using (var holder = Open())
            {
                Assert.That(holder.ExecuteScalar<int>("SELECT count(*) FROM djmdContent"), Is.EqualTo(2));
                Assert.That(new FileInfo(path + "-wal").Length, Is.Zero);
                // Reading master.db with File here would drop this process's SQLite locks on Linux.
                Assert.That((string)Sync(3)["deferred_reason"], Is.EqualTo("sidecar_files"));
                Assert.That(Sidecars(), Is.EqualTo(new[] { "-wal", "-shm" }));
                Assert.That(Backups(), Is.Empty);
                Assert.That(server.Reports, Is.Empty);
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        }

        [Test]
        public void ReadOnlyOpenStillReadsRowsCommittedInAnExistingWal()
        {
            var copy = Path.Combine(dir, "copy.db");
            using (var writer = Open())
            {
                writer.Execute("UPDATE djmdContent SET Title='in wal' WHERE ID=?", MatchedId);
                File.Copy(path, copy);
                File.Copy(path + "-wal", copy + "-wal");
            }
            var main = File.ReadAllBytes(copy);
            var wal = File.ReadAllBytes(copy + "-wal");
            Assert.That(wal, Is.Not.Empty);

            using (var db = Open(readOnly: true, database: copy))
                Assert.That(db.ExecuteScalar<string>("SELECT Title FROM djmdContent WHERE ID=?", MatchedId), Is.EqualTo("in wal"));
            Assert.That(File.ReadAllBytes(copy), Is.EqualTo(main));
            Assert.That(File.ReadAllBytes(copy + "-wal"), Is.EqualTo(wal));
        }

        [Test]
        public void ReadOnlyOpenRefusesWrites()
        {
            using var db = Open(readOnly: true);
            var error = Assert.Throws<SQLiteException>(() => db.Execute("UPDATE djmdContent SET Title='x'"));
            Assert.That(error.Result, Is.EqualTo(SQLite3.Result.ReadOnly));
        }

        [Test]
        public void FailedTrackTransactionRollsBackOnWalDatabase()
        {
            var userData = UserData();
            var guard = new SyncWriteGuard(path, isRunning: () => false);
            var importer = new WorkflowImportService(new Config { DatabasePath = path });
            Assert.Throws<InvalidDataException>(() => importer.ApplySync(guard, db => () =>
            {
                db.Execute("UPDATE djmdContent SET Title='half written'");
                db.Execute("DELETE FROM djmdSongPlaylist");
                Assert.That(new LocalUsnAllocator(db).Next(), Is.EqualTo(43));
                throw new InvalidDataException();
            }));
            Assert.That(UserData(), Is.EqualTo(userData));
            Assert.That(Counter(), Is.EqualTo(42));
            using (var db = Open(readOnly: true))
                Assert.That(db.Find<Content>(MatchedId).Title, Is.EqualTo("Matched"));
            Assert.That(Sidecars(), Is.Empty);
        }

        [Test]
        public void MissingUpdateCounterStopsTheCliWithoutWritingOrReporting()
        {
            if (RekordboxSafety.IsRekordboxRunning())
                Assert.Ignore("A real Rekordbox process is running: the CLI would defer");
            using (var db = Open())
                db.Execute("DELETE FROM agentRegistry");
            var before = File.ReadAllBytes(path);
            foreach (var arguments in new[] { new[] { "--sync", "--dryrun" }, new[] { "--sync" } })
            {
                var result = Run(arguments);
                Assert.That(result.ExitCode, Is.EqualTo(1), result.Output + result.Error);
                Assert.That(result.Output + result.Error, Does.Contain("agentRegistry.localUpdateCount"));
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Backups(), Is.Empty);
            Assert.That(server.Reports, Is.Empty);
        }

        [Test]
        public void RekordboxStartingDuringADryRunPreviewDefers()
        {
            var running = false;
            var guard = new SyncWriteGuard(path, isRunning: () => running, dryRun: true);
            var importer = new WorkflowImportService(new Config { DatabasePath = path, DryRun = true });
            Assert.That(importer.ApplySync(guard, db => () => { }), Is.EqualTo(SyncWrite.WouldApply));
            Assert.That(importer.ApplySync(guard, db => { running = true; return () => { }; }), Is.EqualTo(SyncWrite.Deferred));
            Assert.That(guard.Deferral, Is.EqualTo(SyncDeferral.RekordboxRunning));
        }

        // Always offers the same revision, whatever the cursor.
        private sealed class FakeServer : IDisposable
        {
            private readonly HttpListener listener;
            private readonly Task loop;
            private readonly List<string> reports = new List<string>();

            public string Url { get; }
            public string Isrc { get; set; } = "USABC1234567";
            public bool AudioFails { get; set; }
            // Replaces the change in the feed by a retry of the same revision.
            public bool OffersRetry { get; set; }
            // By default the feed announces the change again to every run.
            public bool FeedIsQuiet { get; set; }
            public string[] Reports { get { lock (reports) return reports.ToArray(); } }

            public FakeServer()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                Url = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port + "/";
                probe.Stop();
                listener = new HttpListener();
                listener.Prefixes.Add(Url);
                listener.Start();
                loop = Task.Run(Serve);
            }

            private async Task Serve()
            {
                while (true)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await listener.GetContextAsync();
                    }
                    catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException)
                    {
                        return;
                    }
                    var (status, json) = Respond(context.Request);
                    var body = Encoding.UTF8.GetBytes(json?.ToString() ?? "abc");
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(body, 0, body.Length);
                    context.Response.Close();
                }
            }

            private (int, JObject) Respond(HttpListenerRequest request)
            {
                switch (request.HttpMethod + " " + request.Url.AbsolutePath)
                {
                    case "GET /api/v1/sync/changes":
                        return (200, JObject.FromObject(new
                        {
                            changes = OffersRetry || FeedIsQuiet ? Array.Empty<object>() : new object[] { new { track_id = "x", change = "upsert", revision = Revision } },
                            since = (string)null, until = "u", has_more = false, next_cursor = "c1"
                        }));
                    case "GET /api/v1/sync/retries":
                        return (200, JObject.FromObject(new
                        {
                            retries = OffersRetry ? new object[] { new { id = 7, track_id = "x", revision = Revision, state = "queued" } } : Array.Empty<object>()
                        }));
                    case "POST /api/v1/sync/retries/7/claim" when OffersRetry:
                        return (200, new JObject());
                    case "GET /api/v1/sync/tracks/x":
                        return (200, JObject.FromObject(new
                        {
                            revision = Revision,
                            track = new
                            {
                                schema_version = 2, id = "x", isrc = Isrc, audio = new { sha256 = AbcSha256 },
                                genres = new[] { "House" },
                                hot_cues = new[] { new { slot = "A", position_ms = 1000 } },
                                phrases = new[] { new { id = "p1", type = "intro", start_ms = 1000, end_ms = 9000 } }
                            },
                            audio = new { sha256 = AbcSha256, size_bytes = 3, content_type = "audio/mpeg", available = true }
                        }));
                    case "GET /api/v1/audio/" + AbcSha256 + "/manifest":
                        return (200, JObject.FromObject(new { sha256 = AbcSha256, size_bytes = 3, content_type = "audio/mpeg", url = "/api/v1/audio/" + AbcSha256 }));
                    case "GET /api/v1/audio/" + AbcSha256 when !AudioFails:
                        return (200, null); // the audio bytes
                    case "POST /api/v1/sync/results":
                        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                        {
                            var body = reader.ReadToEnd();
                            lock (reports) reports.Add(body);
                        }
                        return (201, new JObject());
                    default:
                        return (404, JObject.FromObject(new { error = new { code = "not_found", message = "unexpected", request_id = "r" } }));
                }
            }

            public void Dispose()
            {
                listener.Close();
                loop.Wait(TimeSpan.FromSeconds(5));
            }
        }
    }
}
