namespace BiteTheBookie.Models
{
    /// <summary>
    /// A persisted AI-generated news story, grounded on Odds API matchups/lines. Saved when
    /// headlines are generated so that clicking a headline can load the full story from the DB.
    /// </summary>
    public class NewsStory
    {
        public int Id { get; set; }

        /// <summary>League code the story relates to (e.g. "NFL"), or empty for general.</summary>
        public string League { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        /// <summary>Short one- to two-sentence preview shown in headline lists.</summary>
        public string Excerpt { get; set; } = string.Empty;

        /// <summary>Full AI-generated story body.</summary>
        public string Body { get; set; } = string.Empty;

        public string ImageUrl { get; set; } = string.Empty;

        /// <summary>Stable hash of league + title used to dedupe recurring headlines.</summary>
        public string ContentHash { get; set; } = string.Empty;

        public DateTime PublishedAt { get; set; } = DateTime.UtcNow;
    }
}
