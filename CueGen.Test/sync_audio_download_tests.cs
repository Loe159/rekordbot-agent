using CueGen.Sync;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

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
        public void ShortBodyIsTreatedAsMismatch()
        {
            var shortBody = bytes.Take(1000).ToArray();
            var handler = new FakeHttpMessageHandler { Fallback = _ => Body(shortBody) };

            Assert.Throws<AudioIntegrityException>(() => SyncClientTests.Client(handler).DownloadAudio(manifest, sha, destination));

            Assert.That(handler.Requests.Count, Is.EqualTo(2));
            Assert.That(handler.Requests[1].Range, Is.Null);
            Assert.That(File.Exists(destination), Is.False);
            Assert.That(File.Exists(PartPath), Is.False);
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
