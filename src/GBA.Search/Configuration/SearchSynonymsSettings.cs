namespace GBA.Search.Configuration;

public sealed class SearchSynonymsSettings {
    public const string SectionName = "SearchSynonyms";
    public bool Enabled { get; set; } = true;
    public string FilePath { get; set; } = "search_synonyms.txt";
    public int ReloadIntervalSeconds { get; set; } = 60;
}
