using CueGen.Sync;
using CueGen.Workflow;
using Newtonsoft.Json;
using NUnit.Framework;
using System.Linq;

namespace CueGen.Test
{
    public class SyncTagMappingTests
    {
        [TestCase("acid", "genres", "Acid")]
        [TestCase(" Breakbeat ", "genres", "Breakbeat")]
        [TestCase("Lounge", "situations", "Lounge")]
        public void DefaultTableResolvesMappedTags(string value, string category, string tag)
        {
            var mapping = SyncTagMapping.LoadDefault();
            var target = mapping.Resolve(value);
            Assert.That(target.Category, Is.EqualTo(category));
            Assert.That(target.Tag, Is.EqualTo(tag));
            Assert.That(mapping.IsIgnored(value), Is.False);
        }

        [TestCase("hypnotic", true)]
        [TestCase(" Instrumental ", true)]
        [TestCase("VOCAL", true)]
        [TestCase("uplifting", false)]
        public void DefaultTableTellsIgnoredTagsFromUnknownOnes(string value, bool ignored)
        {
            var mapping = SyncTagMapping.LoadDefault();
            Assert.That(mapping.Resolve(value), Is.Null);
            Assert.That(mapping.IsIgnored(value), Is.EqualTo(ignored));
        }

        [Test]
        public void DefaultTableHasItsVersionAndOnlyTargetsTheTaxonomy()
        {
            var mapping = SyncTagMapping.LoadDefault();
            var taxonomy = WorkflowTaxonomy.LoadDefault();
            Assert.That(mapping.Version, Is.EqualTo("2"));
            Assert.That(mapping.Tags.Values.Where(t => t.Category == SyncTagMapping.GenresKey).Select(t => t.Tag).Distinct(),
                Is.SubsetOf(taxonomy.Genres));
            Assert.That(mapping.Tags.Values.Where(t => t.Category == SyncTagMapping.SituationsKey).Select(t => t.Tag).Distinct(),
                Is.SubsetOf(taxonomy.Situations));
        }

        [TestCase("{version:'1',tags:{a:{category:'status',tag:'A'}},ignored:[]}")]
        [TestCase("{version:'1',tags:{a:{category:'genres',tag:' '}},ignored:[]}")]
        [TestCase("{version:'1',tags:{a:{category:'genres',tag:'A'}}}")]
        [TestCase("{version:'1',tags:{a:{category:'genres',tag:'A'}},ignored:[' ']}")]
        [TestCase("{version:'1',tags:{a:{category:'genres',tag:'A'}},ignored:['b','B ']}")]
        [TestCase("{version:'1',tags:{a:{category:'genres',tag:'A'}},ignored:['A']}")]
        public void InvalidTablesAreRejected(string json) =>
            Assert.That(() => SyncTagMapping.Parse(json), Throws.InstanceOf<JsonException>());
    }
}
