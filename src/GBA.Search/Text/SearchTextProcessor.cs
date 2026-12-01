using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace GBA.Search.Text;

public sealed class SearchTextProcessor {
    private static readonly Regex TokenRegex = new(@"[\p{L}\p{Nd}]+", RegexOptions.Compiled);

    public string NormalizeText(string? input) {
        if (string.IsNullOrWhiteSpace(input)) {
            return string.Empty;
        }

        StringBuilder sb = new StringBuilder(input.Length);
        bool lastWasSpace = false;

        foreach (char c in input) {
            if (char.IsLetterOrDigit(c)) {
                char normalized = NormalizeChar(c);
                sb.Append(char.ToLowerInvariant(normalized));
                lastWasSpace = false;
                continue;
            }

            if (!lastWasSpace) {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    public IReadOnlyList<string> Tokenize(string? input) {
        if (string.IsNullOrWhiteSpace(input)) {
            return [];
        }

        string normalized = NormalizeText(input);
        if (string.IsNullOrWhiteSpace(normalized)) {
            return [];
        }

        List<string> tokens = [];
        foreach (Match match in TokenRegex.Matches(normalized)) {
            if (!string.IsNullOrWhiteSpace(match.Value)) {
                tokens.Add(match.Value);
            }
        }

        return tokens;
    }

    private static char NormalizeChar(char c) {
        return c switch {
            'ё' => 'е',
            'Ё' => 'е',
            _ => c
        };
    }
}
