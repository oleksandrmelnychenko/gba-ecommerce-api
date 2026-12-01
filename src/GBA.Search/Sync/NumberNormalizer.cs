using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GBA.Search.Sync;

public static partial class NumberNormalizer {
    private static readonly Dictionary<char, char> LookalikeToLatinMap = new() {
        { 'а', 'a' },
        { 'в', 'b' },
        { 'е', 'e' },
        { 'і', 'i' },
        { 'к', 'k' },
        { 'м', 'm' },
        { 'н', 'h' },
        { 'о', 'o' },
        { 'р', 'p' },
        { 'с', 'c' },
        { 'т', 't' },
        { 'у', 'y' },
        { 'х', 'x' }
    };

    public static IEnumerable<string> LookalikeCharFilterMappings() {
        foreach ((char cyrillic, char latin) in LookalikeToLatinMap) {
            yield return $"{cyrillic} => {latin}";
            yield return $"{char.ToUpperInvariant(cyrillic)} => {latin}";
        }
    }

    private static readonly Dictionary<char, char> LatinToLookalikeMap =
        LookalikeToLatinMap.ToDictionary(pair => pair.Value, pair => pair.Key);

    public static string UnfoldLookalikes(string value) {
        if (string.IsNullOrEmpty(value)) {
            return string.Empty;
        }

        StringBuilder result = new(value.Length);
        foreach (char c in value) {
            char lower = char.ToLowerInvariant(c);
            result.Append(LatinToLookalikeMap.TryGetValue(lower, out char cyrillic) ? cyrillic : lower);
        }

        return result.ToString();
    }

    public static string FoldLookalikes(string value) {
        if (string.IsNullOrEmpty(value)) {
            return string.Empty;
        }

        StringBuilder result = new(value.Length);
        foreach (char c in value) {
            char lower = char.ToLowerInvariant(c);
            result.Append(LookalikeToLatinMap.TryGetValue(lower, out char latin) ? latin : lower);
        }

        return result.ToString();
    }

    [GeneratedRegex("[^a-zA-Z0-9а-яА-ЯіІїЇєЄґҐ]", RegexOptions.Compiled)]
    private static partial Regex NonAlphanumericRegex();

    public static string Normalize(string? value) {
        if (string.IsNullOrWhiteSpace(value)) {
            return string.Empty;
        }

        if (!ContainsSpecialChars(value)) {
            return FoldLookalikes(value);
        }

        string result = NonAlphanumericRegex().Replace(value, string.Empty);
        return FoldLookalikes(result);
    }

    private const int MinListedCodeLength = 5;

    public static string NormalizeQuery(string? query) {
        return string.Join(
            ' ',
            SplitQueryParts(query)
                .Select(NormalizeQueryPart)
                .Where(part => part.Length > 0));
    }

    internal static IReadOnlyList<string> SplitQueryParts(string? query, bool splitEverySeparator = false) {
        List<string> parts = [];
        if (string.IsNullOrWhiteSpace(query)) {
            return parts;
        }

        int start = 0;
        for (int i = 0; i < query.Length; i++) {
            if (!IsListSeparator(query[i]) || !(splitEverySeparator || SeparatesListItems(query, i))) {
                continue;
            }

            parts.Add(query[start..i]);
            start = i + 1;
        }

        parts.Add(query[start..]);
        parts.RemoveAll(string.IsNullOrWhiteSpace);
        return parts;
    }

    private static bool IsListSeparator(char c) => c is '/' or ',' or ';' or '|';

    private static bool SeparatesListItems(string query, int index) {
        char separator = query[index];
        if (separator is ';' or '|') {
            return true;
        }

        char previous = index > 0 ? query[index - 1] : ' ';
        char next = index + 1 < query.Length ? query[index + 1] : ' ';
        if (separator == ',') {
            return !(char.IsDigit(previous) && char.IsDigit(next));
        }

        if (char.IsWhiteSpace(previous) || char.IsWhiteSpace(next)) {
            return true;
        }

        int left = index;
        while (left > 0 && !char.IsWhiteSpace(query[left - 1]) && !IsListSeparator(query[left - 1])) left--;
        int right = index + 1;
        while (right < query.Length && !char.IsWhiteSpace(query[right]) && !IsListSeparator(query[right])) right++;
        return IsListedCode(query.AsSpan(left, index - left)) && IsListedCode(query.AsSpan(index + 1, right - index - 1));
    }

    private static bool IsListedCode(ReadOnlySpan<char> segment) {
        int length = 0;
        bool hasDigit = false;
        foreach (char c in segment) {
            if (!char.IsLetterOrDigit(c)) continue;
            length++;
            hasDigit |= char.IsDigit(c);
        }

        return hasDigit && length >= MinListedCodeLength;
    }

    private static string NormalizeQueryPart(string query) {
        StringBuilder result = new(query.Length);
        bool lastWasSpace = true;
        bool isStartOfCyrillicWord = true;

        foreach (char c in query) {
            if (char.IsWhiteSpace(c)) {
                if (!lastWasSpace && result.Length > 0) {
                    result.Append(' ');
                    lastWasSpace = true;
                    isStartOfCyrillicWord = true;
                }
            } else if (char.IsDigit(c)) {
                result.Append(c);
                lastWasSpace = false;
                isStartOfCyrillicWord = false;
            } else if (char.IsLetter(c)) {
                if (IsCyrillicChar(c) && isStartOfCyrillicWord) {
                    result.Append(char.ToUpperInvariant(c));
                } else {
                    result.Append(char.ToLowerInvariant(c));
                }
                isStartOfCyrillicWord = false;
                lastWasSpace = false;
            }
        }

        if (result.Length > 0 && result[^1] == ' ') {
            result.Length--;
        }

        string[] tokens = result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++) {
            if (tokens[i].Any(char.IsDigit)) {
                tokens[i] = FoldLookalikes(tokens[i]);
            }
        }

        return string.Join(' ', tokens);
    }

    private static bool IsCyrillicChar(char c) {
        return c is >= 'а' and <= 'я' || (c >= 'А' && c <= 'Я') ||
               c == 'і' || c == 'І' || c == 'ї' || c == 'Ї' ||
               c == 'є' || c == 'Є' || c == 'ґ' || c == 'Ґ';
    }

    private static bool ContainsSpecialChars(string value) {
        return value.Any(c => !char.IsLetterOrDigit(c));
    }
}
