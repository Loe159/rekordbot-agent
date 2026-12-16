using SQLite;

namespace CueGen
{
    [Table("djmdGenre")]
    public class Genre : CommonTable
    {
        [PrimaryKey]
        public string ID { get; set; }
        public string Name { get; set; }
    }
}
