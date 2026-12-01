using GBA.Search.Sync;
using GBA.Search.Text;

namespace GBA.Ecommerce.Api.Tests;

public sealed class SearchQueryTextTests {
    [Theory]
    [InlineData("06A115561B/06A115561", "06a115561b 06a115561")]
    [InlineData("06A115561B, 06A115561", "06a115561b 06a115561")]
    [InlineData("06A115561B;06A115561|1K0615301", "06a115561b 06a115561 1k0615301")]
    [InlineData("колодки,диски", "Колодки Диски")]
    [InlineData("фільтр / насос", "Фільтр Насос")]
    public void NormalizeQuery_splits_on_list_separators(string query, string expected) {
        Assert.Equal(expected, NumberNormalizer.NormalizeQuery(query));
    }

    [Theory]
    [InlineData("W 950/26", "w 95026")]
    [InlineData("81.25503/6090", "81255036090")]
    [InlineData("315/80R22.5", "31580r225")]
    [InlineData("M14x1,5", "m14x15")]
    [InlineData("масляний/повітряний", "Маслянийповітряний")]
    public void NormalizeQuery_keeps_code_slashes_and_decimal_commas_joined(string query, string expected) {
        Assert.Equal(expected, NumberNormalizer.NormalizeQuery(query));
    }

    [Fact]
    public void Listed_part_numbers_become_separate_code_like_groups() {
        IReadOnlyList<SearchTermGroup> groups = SearchQueryParser.ParseGroups("06A115561B/06A115561", 16);

        Assert.Equal(["06a115561b", "06a115561"], groups.Select(group => Assert.Single(group.Terms).Text));
        Assert.All(groups, group => Assert.True(group.IsCodeLike));
    }

    [Fact]
    public void Words_listed_with_commas_are_separate_groups_that_are_not_code_like() {
        IReadOnlyList<SearchTermGroup> groups = SearchQueryParser.ParseGroups("фільтр масляний, MAN", 16);

        Assert.Equal(2, groups.Count);
        Assert.Equal(["фільтр", "масляний"], groups[0].Terms.Select(term => term.Text));
        Assert.Equal(["man"], groups[1].Terms.Select(term => term.Text));
        Assert.DoesNotContain(groups, group => group.IsCodeLike);
        Assert.Equal(
            ["фільтр", "масляний", "man"],
            Assert.Single(SearchQueryParser.Merge(groups)).Terms.Select(term => term.Text));
    }

    [Fact]
    public void Every_separator_splits_when_the_strict_reading_found_nothing() {
        IReadOnlyList<SearchTermGroup> strict = SearchQueryParser.ParseGroups("масляний/повітряний 1234567,7654321", 16);
        IReadOnlyList<SearchTermGroup> relaxed = SearchQueryParser.ParseGroups("масляний/повітряний 1234567,7654321", 16, splitEverySeparator: true);

        Assert.Single(strict);
        Assert.Equal(
            ["масляний", "повітряний 1234567", "7654321"],
            relaxed.Select(group => string.Join(' ', group.Terms.Select(term => term.Text))));
    }

    [Fact]
    public void Terms_keep_the_text_the_shopper_typed_next_to_the_normalized_form() {
        SearchTermGroup group = Assert.Single(SearchQueryParser.ParseGroups("Шайба - D=4 М8", 16));

        Assert.Equal(["шайба", "d4", "m8"], group.Terms.Select(term => term.Text));
        Assert.Equal(["шайба", "d=4", "м8"], group.Terms.Select(term => term.Original));
    }

    [Fact]
    public void The_term_limit_applies_across_all_groups() {
        string query = string.Join(", ", Enumerable.Range(0, 40).Select(index => $"term{index:D2}"));

        IReadOnlyList<SearchTermGroup> groups = SearchQueryParser.ParseGroups(query, 16);

        Assert.Equal(16, groups.Sum(group => group.Terms.Count));
    }

    [Theory]
    [InlineData("амортизатори", "амортизатор")]
    [InlineData("колодка", "колодк")]
    [InlineData("колодки", "колодк")]
    [InlineData("гальмівна", "гальмівн")]
    [InlineData("гальмівні", "гальмівн")]
    [InlineData("гальмівний", "гальмівн")]
    [InlineData("гальмівного", "гальмівн")]
    [InlineData("підшипники", "підшипник")]
    [InlineData("лампи", "ламп")]
    [InlineData("лампа", "ламп")]
    [InlineData("фільтри", "фільтр")]
    [InlineData("фільтрів", "фільтр")]
    [InlineData("тормозные", "тормозн")]
    [InlineData("тормозной", "тормозн")]
    public void Cyrillic_words_lose_their_noun_or_adjective_ending(string word, string stem) {
        Assert.True(CyrillicLightStemmer.TryStem(word, out string actual));
        Assert.Equal(stem, actual);
    }

    [Theory]
    [InlineData("фільтр")]
    [InlineData("амортизатор")]
    [InlineData("підшипник")]
    [InlineData("диск")]
    [InlineData("тяги")]
    [InlineData("кузов")]
    [InlineData("sem18487")]
    [InlineData("filters")]
    [InlineData("м8х30")]
    public void Short_words_codes_and_words_without_an_ending_are_not_stemmed(string word) {
        Assert.False(CyrillicLightStemmer.TryStem(word, out string actual));
        Assert.Equal(word, actual);
    }

    [Fact]
    public void Lookalike_unfolding_is_the_inverse_of_folding() {
        Assert.Equal("н7", NumberNormalizer.UnfoldLookalikes("h7"));
        Assert.Equal("h7", NumberNormalizer.FoldLookalikes(NumberNormalizer.UnfoldLookalikes("h7")));
        Assert.Equal("w5w", NumberNormalizer.UnfoldLookalikes("w5w"));
    }
}
