using System;

namespace GBA.Search.Text;

internal static class CyrillicLightStemmer {
    private const int MinTermLength = 5;
    private const int MinStemLength = 4;

    private static readonly string[] Endings = [
        "ами", "ями", "ові", "еві", "єві", "ого", "ому", "его", "ему", "ими", "іми", "ыми",
        "ів", "їв", "ов", "ев", "ей", "ам", "ям", "ах", "ях", "ом", "ем", "єм", "ою", "ею", "єю",
        "ий", "ій", "ый", "ой", "ая", "яя", "ое", "ее", "ые", "ие", "ої", "ім", "им", "ым", "их", "іх", "ых", "ую", "юю",
        "а", "я", "и", "і", "ї", "ы", "у", "ю", "о", "е", "є", "ь", "й"
    ];

    public static bool TryStem(string term, out string stem) {
        stem = term;
        if (term.Length < MinTermLength || !IsCyrillicWord(term)) return false;

        foreach (string ending in Endings) {
            if (term.Length - ending.Length >= MinStemLength
                && term.EndsWith(ending, StringComparison.Ordinal)) {
                stem = term[..^ending.Length];
                return true;
            }
        }

        return false;
    }

    private static bool IsCyrillicWord(string term) {
        foreach (char c in term) {
            if (c is not (>= 'а' and <= 'я' or 'і' or 'ї' or 'є' or 'ґ' or 'ё')) return false;
        }

        return true;
    }
}
