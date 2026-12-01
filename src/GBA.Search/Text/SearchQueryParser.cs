using System;
using System.Collections.Generic;
using System.Linq;
using GBA.Search.Sync;

namespace GBA.Search.Text;

internal sealed record SearchTerm(string Text, string Original);

internal sealed record SearchTermGroup(IReadOnlyList<SearchTerm> Terms) {
    public string CompactCode { get; } = NumberNormalizer.FoldLookalikes(string.Concat(Terms.Select(term => term.Text)));

    public bool IsCodeLike =>
        CompactCode.Length >= SearchQueryParser.MinListedCodeLength
        && Terms.Any(term => term.Text.Any(char.IsDigit));
}

internal static class SearchQueryParser {
    internal const int MinListedCodeLength = 5;

    public static IReadOnlyList<SearchTermGroup> ParseGroups(string? query, int maxTerms, bool splitEverySeparator = false) {
        List<SearchTermGroup> groups = [];
        int remaining = maxTerms;
        foreach (string part in NumberNormalizer.SplitQueryParts(query, splitEverySeparator)) {
            List<SearchTerm> terms = [];
            foreach (string token in part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) {
                if (remaining == 0) break;

                string text = NumberNormalizer.NormalizeQuery(token).ToLowerInvariant();
                if (text.Length == 0) continue;

                terms.Add(new SearchTerm(text, token.ToLowerInvariant()));
                remaining--;
            }

            if (terms.Count > 0) groups.Add(new SearchTermGroup(terms));
        }

        return groups;
    }

    public static IReadOnlyList<SearchTermGroup> Merge(IReadOnlyList<SearchTermGroup> groups) =>
        groups.Count <= 1
            ? groups
            : [new SearchTermGroup(groups.SelectMany(group => group.Terms).ToList())];
}
