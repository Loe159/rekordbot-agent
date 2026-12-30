using CueGen.Sync;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CueGen.Test
{
    [TestFixture]
    public class SyncAudioDownloadTests
    {
        private string dir;
        private string destination;
        private byte[] bytes;
        private string sha;
        private AudioManifest manifest;

        [SetUp]
        public void SetUp()
        {
            dir = Path.Combine(Path.GetTempPath(), "rb-audio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            destination = Path.Combine(dir, "cache", "track.flac");
            bytes = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7 % 251)).ToArray();
            using (var hash = SHA256.Create())
                sha = string.Concat(hash.ComputeHash(bytes).Select(b => b.ToString("x2")));
            manifest = new AudioManifest { Sha256 = sha, SizeBytes = bytes.Length, ContentType = "audio/flac", Url = "/api/v1/audio/" + sha };
        }

        [TearDown]
        public void TearDown() => Directory.Delete(dir, true);

        private string PartPath => destination + ".part";

        private static HttpResponseMessage Body(byte[] body) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        private byte[] Corrupt()
        {
            var copy = (byte[])bytes.Clone();
            copy[1234] ^= 0xFF;
            return copy;
        }

        private void SeedPart(int length)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PartPath));
            File.WriteAllBytes(PartPath, bytes.Take(length).ToArray());
        }

        [Test]
        public void FullDownloadIsVerifiedAndMovedIntoPlace()
        {
            var handler = new FakeHttpMessageHandler().Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));

            var outcome = SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(outcome, Is.EqualTo(AudioDownloadOutcome.Downloaded));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            Assert.That(File.Exists(PartPath), Is.False);
            Assert.That(handler.Requests.Single().Uri.ToString(), Is.EqualTo("http://server.test:8000/api/v1/audio/" + sha));
            Assert.That(handler.Requests.Single().Range, Is.Null);
        }

        [Test]
        public void PartialFileIsResumedWithRangeAndIfRange()
        {
            SeedPart(50_000);
            var handler = new FakeHttpMessageHandler().Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));

            var outcome = SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(outcome, Is.EqualTo(AudioDownloadOutcome.Resumed));
            Assert.That(handler.Requests.Single().Range, Is.EqualTo("bytes=50000-"));
            Assert.That(handler.Requests.Single().IfRange, Is.EqualTo("\"" + sha + "\""));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            Assert.That(File.Exists(PartPath), Is.False);
        }

        [Test]
        public void FullAnswerToRangeRequestRestartsFromScratch()
        {
            SeedPart(50_000);
            var handler = new FakeHttpMessageHandler().Enqueue(_ => Body(bytes));

            var outcome = SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(outcome, Is.EqualTo(AudioDownloadOutcome.Downloaded));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        [Test]
        public void RangeNotSatisfiableDiscardsPartAndRedownloads()
        {
            SeedPart(50_000);
            var handler = new FakeHttpMessageHandler()
                .EnqueueError(HttpStatusCode.RequestedRangeNotSatisfiable, "range_not_satisfiable")
                .Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));

            SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            Assert.That(handler.Requests[1].Range, Is.Null);
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        [Test]
        public void ChecksumMismatchRedownloadsOnce()
        {
            var handler = new FakeHttpMessageHandler()
                .Enqueue(_ => Body(Corrupt()))
                .Enqueue(_ => Body(bytes));

            SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            Assert.That(handler.Requests[1].Range, Is.Null, "a corrupt file is never resumed");
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        [Test]
        public void PersistentChecksumMismatchThrowsAndKeepsNothing()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => Body(Corrupt()) };

            Assert.Throws<AudioIntegrityException>(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination));

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            Assert.That(File.Exists(destination), Is.False);
            Assert.That(File.Exists(PartPath), Is.False);
        }

        [Test]
        public void ShortBodyIsResumedNotDiscarded()
        {
            var handler = new FakeHttpMessageHandler()
                .Enqueue(_ => Body(bytes.Take(1000).ToArray()))
                .Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));

            SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(handler.Requests[1].Range, Is.EqualTo("bytes=1000-"));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        // Sends the first bytes, then either cuts the connection or stays silent until it is cancelled.
        private sealed class BrokenStream : MemoryStream
        {
            private readonly bool stalls;

            public BrokenStream(byte[] data, bool stalls) : base(data) => this.stalls = stalls;

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                if (Position < Length)
                    return base.Read(buffer, offset, count);
                if (stalls)
                    await Task.Delay(Timeout.Infinite, token);
                throw new IOException("connection reset");
            }
        }

        private HttpResponseMessage Broken(int length, bool stalls = false) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream(bytes.Take(length).ToArray(), stalls)) };

        private static T WithinTenSeconds<T>(Func<T> action)
        {
            var task = Task.Run(action);
            Assert.That(Task.WhenAny(task, Task.Delay(10_000)).Result, Is.SameAs(task), "the download hangs");
            return task.GetAwaiter().GetResult();
        }

        [Test]
        public void StalledBodyIsCancelledAndResumed()
        {
            var handler = new FakeHttpMessageHandler()
                .Enqueue(_ => Broken(70_000, stalls: true))
                .Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));
            var client = SyncClientTests.Client(handler);
            client.InactivityTimeout = TimeSpan.FromMilliseconds(200);

            Assert.That(WithinTenSeconds(() => client.DownloadAudio(manifest, sha, destination)), Is.EqualTo(AudioDownloadOutcome.Resumed));

            Assert.That(handler.Requests[1].Range, Is.EqualTo("bytes=70000-"));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            Assert.That(File.Exists(PartPath), Is.False);
        }

        [Test]
        public void SilentServerIsCancelledOnARealConnectionAndSlowDataIsNot()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var stop = new ManualResetEventSlim();
            var server = Task.Run(() =>
            {
                // First connection: a few bytes then silence. Second: the rest, slower in total than the timeout.
                using var first = listener.AcceptTcpClient();
                Answer(first, $"200 OK\r\nContent-Length: {bytes.Length}", bytes.Take(50_000).ToArray());
                using var second = listener.AcceptTcpClient();
                Answer(second, $"206 Partial Content\r\nContent-Length: 150000\r\nContent-Range: bytes 50000-199999/200000", Array.Empty<byte>());
                for (var offset = 50_000; offset < bytes.Length; offset += 15_000)
                {
                    Thread.Sleep(150);
                    second.GetStream().Write(bytes, offset, 15_000);
                }
                stop.Wait(15_000);
            });
            try
            {
                using var http = new HttpClient();
                var client = new SyncClient(SyncClientTests.Options(url: "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port), http)
                {
                    InactivityTimeout = TimeSpan.FromSeconds(1),
                    Wait = _ => { }
                };
                Assert.That(WithinTenSeconds(() => client.DownloadAudio(manifest, sha, destination)), Is.EqualTo(AudioDownloadOutcome.Resumed));
                Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            }
            finally
            {
                stop.Set();
                listener.Stop();
            }
            Assert.That(server.Wait(5_000), Is.True);
        }

        private static void Answer(TcpClient connection, string head, byte[] body)
        {
            var stream = connection.GetStream();
            var request = new StringBuilder();
            while (!request.ToString().EndsWith("\r\n\r\n"))
                request.Append((char)stream.ReadByte());
            stream.Write(Encoding.ASCII.GetBytes("HTTP/1.1 " + head + "\r\n\r\n"));
            stream.Write(body);
        }

        [Test]
        public void CutConnectionResumesFromTheExactByte()
        {
            var handler = new FakeHttpMessageHandler()
                .Enqueue(_ => Broken(70_000))
                .Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));

            SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(handler.Requests[1].Range, Is.EqualTo("bytes=70000-"));
            Assert.That(handler.Requests[1].IfRange, Is.EqualTo("\"" + sha + "\""));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        [Test]
        public void RepeatedCutsStopAfterFiveAttemptsAndANewClientResumesThePart()
        {
            SeedPart(50_000);
            var cut = new FakeHttpMessageHandler { Fallback = _ => throw new HttpRequestException("refused") };
            var client = SyncClientTests.Client(cut);
            var waits = new List<double>();
            client.Wait = delay => waits.Add(delay.TotalSeconds);

            Assert.Catch<HttpRequestException>(() => client.DownloadAudio(manifest, sha, destination));

            Assert.That(cut.Requests.Count, Is.EqualTo(5));
            Assert.That(waits, Is.EqualTo(new[] { 1d, 2, 4, 8 }));
            Assert.That(File.Exists(destination), Is.False);
            Assert.That(File.ReadAllBytes(PartPath), Is.EqualTo(bytes.Take(50_000)));

            var restarted = new FakeHttpMessageHandler().Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));
            SyncClientTests.Client(restarted).DownloadAudio(manifest, sha, destination);
            Assert.That(restarted.Requests.Single().Range, Is.EqualTo("bytes=50000-"));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        [Test]
        public void CorruptPartIsRejectedThenDownloadedFromZero()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PartPath));
            File.WriteAllBytes(PartPath, Corrupt().Take(50_000).ToArray());
            var handler = new FakeHttpMessageHandler { Fallback = FakeHttpMessageHandler.RangedFile(bytes, sha) };

            SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(handler.Requests.Select(r => r.Range), Is.EqualTo(new[] { "bytes=50000-", null }));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
        }

        [Test]
        public void WrongContentRangeIsAnIntegrityFailure()
        {
            SeedPart(50_000);
            var handler = new FakeHttpMessageHandler
            {
                Fallback = _ =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes) };
                    response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(10, 200_009, 200_010);
                    return response;
                }
            };

            Assert.Throws<AudioIntegrityException>(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination));

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            Assert.That(File.Exists(destination) || File.Exists(PartPath), Is.False);
        }

        [TestCase(408, 5)]
        [TestCase(429, 5)]
        [TestCase(500, 5)]
        [TestCase(503, 5)]
        [TestCase(401, 1)]
        [TestCase(403, 1)]
        [TestCase(404, 1)]
        public void OnlyTemporaryServerErrorsAreRetried(int status, int requests)
        {
            SeedPart(50_000);
            var handler = new FakeHttpMessageHandler { Fallback = _ => FakeHttpMessageHandler.Json((HttpStatusCode)status, "{}") };

            var error = Assert.Throws<SyncApiException>(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination));

            Assert.That((int)error.StatusCode, Is.EqualTo(status));
            Assert.That(handler.Requests.Count, Is.EqualTo(requests));
            Assert.That(new FileInfo(PartPath).Length, Is.EqualTo(50_000));
        }

        [Test]
        public void StalledErrorBodyKeepsItsStatus()
        {
            var handler = new FakeHttpMessageHandler
            {
                Fallback = _ =>
                {
                    var response = Broken(10, stalls: true);
                    response.StatusCode = HttpStatusCode.Unauthorized;
                    return response;
                }
            };
            var client = SyncClientTests.Client(handler);
            client.InactivityTimeout = TimeSpan.FromMilliseconds(200);

            var error = Assert.Throws<SyncApiException>(() => WithinTenSeconds(() => client.DownloadAudio(manifest, sha, destination)));

            Assert.That(error.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "a refused token still aborts the run");
            Assert.That(handler.Requests.Count, Is.EqualTo(1));
        }

        [Test]
        public void LocalWriteErrorIsNotRetried()
        {
            Directory.CreateDirectory(PartPath);
            var handler = new FakeHttpMessageHandler { Fallback = _ => Body(bytes) };

            Assert.That(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination),
                Throws.InstanceOf<UnauthorizedAccessException>().Or.InstanceOf<IOException>());

            Assert.That(handler.Requests.Count, Is.EqualTo(1));
        }

        [Test]
        public void AfterAnExhaustedFileTheNextOnesGetOneAttemptUntilADownloadSucceeds()
        {
            var works = false;
            var ranged = FakeHttpMessageHandler.RangedFile(bytes, sha);
            var handler = new FakeHttpMessageHandler { Fallback = r => works ? ranged(r) : throw new HttpRequestException("refused") };
            var client = SyncClientTests.Client(handler);
            int Requests(string path)
            {
                var before = handler.Requests.Count;
                if (works)
                    client.DownloadAudio(manifest, sha, path);
                else
                    Assert.Catch<HttpRequestException>(() => client.DownloadAudio(manifest, sha, path));
                return handler.Requests.Count - before;
            }

            Assert.That(Requests(destination), Is.EqualTo(5));
            Assert.That(Requests(destination + "2"), Is.EqualTo(1));
            works = true;
            Assert.That(Requests(destination + "3"), Is.EqualTo(1));
            works = false;
            Assert.That(Requests(destination + "4"), Is.EqualTo(5));
        }

        [Test]
        public void ValidDestinationSendsNoRequest()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllBytes(destination, bytes);
            var handler = new FakeHttpMessageHandler();

            var outcome = SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination);

            Assert.That(outcome, Is.EqualTo(AudioDownloadOutcome.AlreadyPresent));
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public void DifferentDestinationIsNeverReplaced()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            var corrupt = Corrupt();
            File.WriteAllBytes(destination, corrupt);

            var handler = new FakeHttpMessageHandler();
            Assert.Throws<AudioDestinationConflictException>(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(corrupt));
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public void FileAppearingDuringTheDownloadIsKept()
        {
            var handler = new FakeHttpMessageHandler().Enqueue(_ =>
            {
                File.WriteAllText(destination, "mine");
                return Body(bytes);
            });
            Assert.Throws<AudioDestinationConflictException>(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination));
            Assert.That(File.ReadAllText(destination), Is.EqualTo("mine"));
        }

        [Test]
        public void CompletePartIsPromotedWithoutARequest()
        {
            SeedPart(bytes.Length);
            var handler = new FakeHttpMessageHandler();
            Assert.That(SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination), Is.EqualTo(AudioDownloadOutcome.Resumed));
            Assert.That(File.ReadAllBytes(destination), Is.EqualTo(bytes));
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public void InsufficientSpaceKeepsThePartAndCountsOnlyTheRest()
        {
            SeedPart(50_000);
            var handler = new FakeHttpMessageHandler().Enqueue(FakeHttpMessageHandler.RangedFile(bytes, sha));
            var client = SyncClientTests.Client(handler);
            client.FreeSpace = _ => SyncClient.DiskSpaceMargin + 149_999;
            Assert.Throws<InsufficientDiskSpaceException>(() => client.DownloadAudio(manifest, sha, destination));
            Assert.That(new FileInfo(PartPath).Length, Is.EqualTo(50_000));
            Assert.That(handler.Requests, Is.Empty);

            client.FreeSpace = _ => SyncClient.DiskSpaceMargin + 150_000;
            Assert.That(client.DownloadAudio(manifest, sha, destination), Is.EqualTo(AudioDownloadOutcome.Resumed));
        }

        [Test]
        public void ShaMismatchOrInvalidShaThrowsBeforeAnyRequest()
        {
            var handler = new FakeHttpMessageHandler();
            var client = SyncClientTests.Client(handler);

            Assert.Throws<AudioIntegrityException>(() => client.DownloadAudio(manifest, new string('b', 64), destination));
            Assert.Throws<ArgumentException>(() => client.DownloadAudio(manifest, "NOT-A-SHA", destination));
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public void TokenIsNotSentToAnotherOrigin()
        {
            var crossOrigin = new AudioManifest { Sha256 = sha, SizeBytes = bytes.Length, Url = "http://cdn.test/audio/" + sha };
            var handler = new FakeHttpMessageHandler()
                .Enqueue(_ => Body(bytes))
                .Enqueue(_ => Body(bytes));
            var client = SyncClientTests.Client(handler);

            client.DownloadAudio(crossOrigin, sha, destination);
            File.Delete(destination);
            client.DownloadAudio(manifest, sha, destination);

            Assert.That(handler.Requests[0].Uri.Host, Is.EqualTo("cdn.test"));
            Assert.That(handler.Requests[0].Authorization, Is.Null);
            Assert.That(handler.Requests[1].Authorization, Is.EqualTo("Bearer " + SyncClientTests.Token));
        }
    }
}
