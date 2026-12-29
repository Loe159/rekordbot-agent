using CueGen.Sync;
using CueGen.Workflow;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CueGen.Test
{
    [TestFixture]
    [Platform("Linux,MacOsX")]
    public class SyncImportXmlTests
    {
        private static readonly WorkflowPathMap Root = WorkflowPathMap.Parse("Z:=/", "test");
        private string dir;

        private string XmlPath => Path.Combine(dir, SyncImportXml.FileName);

        [SetUp]
        public void Setup() => dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;

        [TearDown]
        public void Cleanup() => Directory.Delete(dir, true);

        private static SyncTrackOutcome Track(string path, string title = "Title", string artist = "Artist") =>
            new() { Audio = SyncAudioState.Ready, AudioPath = path, Title = title, Artist = artist };

        private string Update(params SyncTrackOutcome[] tracks) => new SyncImportXml(dir, Root, needsMapping: true).Update(tracks);
        private XElement[] Listed() => XDocument.Load(XmlPath).Descendants("TRACK").ToArray();
        private string[] Locations() => Listed().Select(t => (string)t.Attribute("Location")).ToArray();

        [Test]
        public void WritesASortedLibraryWithoutDuplicates()
        {
            Assert.That(Update(Track("/m/b.mp3"), Track("/m/a.mp3"), Track("/m/b.mp3")), Is.EqualTo(XmlPath));

            var root = XDocument.Load(XmlPath).Root;
            Assert.That(root.Name.LocalName, Is.EqualTo("DJ_PLAYLISTS"));
            Assert.That((string)root.Attribute("Version"), Is.EqualTo("1.0.0"));
            Assert.That((string)root.Element("PRODUCT").Attribute("Name"), Is.EqualTo("rekordbot-agent"));
            Assert.That((int)root.Element("COLLECTION").Attribute("Entries"), Is.EqualTo(2));
            Assert.That((string)root.Element("PLAYLISTS").Elements("NODE").Single().Attribute("Name"), Is.EqualTo("ROOT"));
            Assert.That(Locations(), Is.EqualTo(new[] { "file://localhost/Z:/m/a.mp3", "file://localhost/Z:/m/b.mp3" }));
            Assert.That(Listed().Select(t => (int)t.Attribute("TrackID")), Is.EqualTo(new[] { 1, 2 }));
        }

        [Test]
        public void EncodedLocationLeadsBackToTheFile()
        {
            const string file = "/my music/A & B #1 100% é+ [ba7816bf8f01].mp3";
            Update(Track(file));

            var location = Locations().Single();
            Assert.That(location, Is.EqualTo("file://localhost/Z:/my%20music/A%20%26%20B%20%231%20100%25%20%C3%A9%2B%20%5Bba7816bf8f01%5D.mp3"));
            Assert.That(Root.Map(Uri.UnescapeDataString(location.Substring("file://localhost/".Length))), Is.EqualTo(file));
        }

        [Test]
        public void TextIsMadeSafeForXml()
        {
            Update(Track("/m/a.mp3", "T\u0001 <&\"> \uD800\U0001F3B5", "\u0002"), Track("/m/b [x].mp3", "", null));

            var tracks = Listed();
            Assert.That((string)tracks[0].Attribute("Name"), Is.EqualTo("T <&\"> \U0001F3B5"));
            Assert.That(tracks[0].Attribute("Artist"), Is.Null);
            Assert.That((string)tracks[1].Attribute("Name"), Is.EqualTo("b [x]"));
            Assert.That(tracks[1].Attribute("Artist"), Is.Null);
        }

        [Test]
        public void PathWithoutADriveIsLeftOutOnlyWhereRekordboxNeedsOne()
        {
            var map = WorkflowPathMap.Parse("C:=/prefix", "test");
            Assert.That(new SyncImportXml(dir, map, needsMapping: true).Update(new[] { Track("/m/a.mp3") }), Is.Null);
            Assert.That(File.Exists(XmlPath), Is.False);

            new SyncImportXml(dir, map, needsMapping: true).Update(new[] { Track("/m/a.mp3"), Track("/prefix/b.mp3") });
            Assert.That(Locations(), Is.EqualTo(new[] { "file://localhost/C:/b.mp3" }));

            new SyncImportXml(dir, map, needsMapping: false).Update(new[] { Track("/m/a.mp3") });
            Assert.That(Locations(), Is.EqualTo(new[] { "file://localhost/m/a.mp3" }));
        }

        [Test]
        public void ReplayDoesNotRewriteAndNothingWaitingEmptiesTheList()
        {
            Assert.That(Update(), Is.Null);
            Assert.That(File.Exists(XmlPath), Is.False);

            Update(Track("/m/a.mp3"));
            var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(XmlPath, old);
            Assert.That(Update(Track("/m/a.mp3")), Is.EqualTo(XmlPath));
            Assert.That(File.GetLastWriteTimeUtc(XmlPath), Is.EqualTo(old));

            Assert.That(Update(), Is.EqualTo(XmlPath));
            Assert.That(Listed(), Is.Empty);
            Assert.That(Directory.GetFiles(dir), Is.EqualTo(new[] { XmlPath }));
        }

        [TestCase("<DJ_PLAYLISTS><PRODUCT Name=\"rekordbox\"/></DJ_PLAYLISTS>")]
        [TestCase("<DJ_PLAYLISTS/>")]
        [TestCase("not xml")]
        [TestCase("")]
        public void ForeignFileIsLeftAlone(string content)
        {
            File.WriteAllText(XmlPath, content);
            Assert.That(Update(Track("/m/a.mp3")), Is.Null);
            Assert.That(Update(), Is.Null);
            Assert.That(File.ReadAllText(XmlPath), Is.EqualTo(content));
        }
    }
}
