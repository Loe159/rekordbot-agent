using CueGen.Workflow;
using NUnit.Framework;
using System;

namespace CueGen.Test
{
    [TestFixture]
    public class WorkflowPathMapTests
    {
        private const string Prefix = "/home/dj/.wine/drive_c";

        [TestCase("C:/users/dj/a.mp3")]
        [TestCase("C:\\users\\dj\\a.mp3")]
        [TestCase("c:/users/dj/a.mp3")]
        [TestCase("C:/users\\dj/a.mp3")]
        public void MapsDrivePathIntoTarget(string path)
        {
            var map = WorkflowPathMap.Parse($"C:={Prefix}", "--path-map");

            Assert.That(map.Map(path), Is.EqualTo(Prefix + "/users/dj/a.mp3"));
        }

        [TestCase("D:/music/a.mp3")]
        [TestCase("/home/dj/a.mp3")]
        [TestCase("content/a.mp3")]
        [TestCase("CD:/a.mp3")]
        [TestCase("C:relative.mp3")]
        [TestCase("")]
        [TestCase(null)]
        public void LeavesOtherPathsUnchanged(string path)
        {
            var map = WorkflowPathMap.Parse($"C:={Prefix}", "--path-map");

            Assert.That(map.Map(path), Is.EqualTo(path));
        }

        [Test]
        public void MapsDriveToFilesystemRoot()
        {
            var map = WorkflowPathMap.Parse("Z:=/", "--path-map");

            Assert.That(map.Map("Z:\\home\\dj\\a.mp3"), Is.EqualTo("/home/dj/a.mp3"));
            Assert.That(map.Map("Z:"), Is.EqualTo("/"));
        }

        [TestCase("Z:=/", "/home/dj/a.mp3", "Z:/home/dj/a.mp3")]
        [TestCase("Z:=/;C:=" + Prefix, Prefix + "/users/a.mp3", "C:/users/a.mp3")]
        [TestCase("Z:=/;C:=" + Prefix, "/music/a.mp3", "Z:/music/a.mp3")]
        [TestCase("Z:=/;C:=" + Prefix, Prefix + "2/a.mp3", "Z:" + Prefix + "2/a.mp3")]
        [TestCase("M:=/music/", "/music/a b#é.mp3", "M:/a b#é.mp3")]
        [Platform("Linux,MacOsX")]
        public void UnmapsThroughTheDeepestDrive(string spec, string local, string expected)
        {
            var map = WorkflowPathMap.Parse(spec, "--path-map");

            Assert.That(map.Unmap(local), Is.EqualTo(expected));
            Assert.That(map.Map(expected), Is.EqualTo(local));
        }

        [TestCase("/music2/a.mp3")]
        [TestCase("/other/a.mp3")]
        [TestCase("/music/a\\b.mp3")]
        [TestCase("")]
        [TestCase(null)]
        [Platform("Linux,MacOsX")]
        public void UnmapReturnsNullWhenNoDriveLeadsToThePath(string local)
        {
            Assert.That(WorkflowPathMap.Parse("M:=/music", "--path-map").Unmap(local), Is.Null);
            Assert.That(WorkflowPathMap.Empty.Unmap(local), Is.Null);
        }

        [Test]
        public void TrailingSeparatorOnTargetDoesNotDoubleSlash()
        {
            var map = WorkflowPathMap.Parse($"C:={Prefix}/", "--path-map");

            Assert.That(map.Map("C:/a.mp3"), Is.EqualTo(Prefix + "/a.mp3"));
            Assert.That(map.Map("C:/"), Is.EqualTo(Prefix));
        }

        [Test]
        public void ParsesSeveralEntries()
        {
            var map = WorkflowPathMap.Parse($" C:={Prefix} ; z:=/ ;", "--path-map");

            Assert.That(map.Map("C:/a.mp3"), Is.EqualTo(Prefix + "/a.mp3"));
            Assert.That(map.Map("Z:/mnt/a.mp3"), Is.EqualTo("/mnt/a.mp3"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        public void BlankSpecIsEmpty(string spec)
        {
            var map = WorkflowPathMap.Parse(spec, "--path-map");

            Assert.That(map.IsEmpty, Is.True);
            Assert.That(map.Map("C:/a.mp3"), Is.EqualTo("C:/a.mp3"));
        }

        [TestCase("CC:=/x")]
        [TestCase("C=/x")]
        [TestCase("1:=/x")]
        [TestCase("C:")]
        [TestCase("C:=")]
        [TestCase("C:=relative/dir")]
        [TestCase("C:=/x;c:=/y")]
        public void InvalidSpecThrowsNamingTheSource(string spec)
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                WorkflowPathMap.Parse(spec, "REKORDBOT_PATH_MAP"));

            Assert.That(error.Message, Does.Contain("REKORDBOT_PATH_MAP"));
        }

        [Test]
        public void OverrideReplacesSameDriveAndKeepsOthers()
        {
            var environment = WorkflowPathMap.Parse("C:=/env/c;D:=/env/d", "REKORDBOT_PATH_MAP");
            var cli = WorkflowPathMap.Parse("C:=/cli/c", "--path-map");

            var merged = environment.Override(cli);

            Assert.That(merged.Map("C:/a.mp3"), Is.EqualTo("/cli/c/a.mp3"));
            Assert.That(merged.Map("D:/a.mp3"), Is.EqualTo("/env/d/a.mp3"));
            Assert.That(environment.Map("C:/a.mp3"), Is.EqualTo("/env/c/a.mp3"));
        }

        [Test]
        public void ReportsUnmappedDrive()
        {
            var map = WorkflowPathMap.Parse("C:=/c", "--path-map");

            Assert.That(map.UnmappedDrive("D:/a.mp3"), Is.EqualTo('D'));
            Assert.That(map.UnmappedDrive("C:/a.mp3"), Is.Null);
            Assert.That(map.UnmappedDrive("/home/a.mp3"), Is.Null);
        }
    }
}
