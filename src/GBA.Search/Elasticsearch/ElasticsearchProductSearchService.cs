using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GBA.Search.Models;
using GBA.Search.Services;
using GBA.Search.Services.Synonyms;
using GBA.Search.Sync;
using GBA.Search.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GBA.Search.Elasticsearch;

public interface IElasticsearchProductSearchService : IProductSearchService {
    Task<ElasticsearchDebugResult> SearchDebugAsync(string query, string locale = "uk", int limit = 20, int offset = 0, CancellationToken ct = default);
}

public sealed class ElasticsearchProductSearchService : IElasticsearchProductSearchService {
    private const int MaxSearchTerms = 16;
    private const int MaxNgramSearchTermLength = 15;
    private const int MinNgramSearchTermLength = 3;
    private const int RequiredShortTermLength = 2;
    private const int MaxCompactCodeTerms = 6;
    private const int MinFuzzyLetters = 4;
    private const string SearchTimeout = "5s";

    private readonly HttpClient _http;
    private readonly ElasticsearchSettings _settings;
    private readonly SearchTextProcessor _textProcessor;
    private readonly ISynonymProvider? _synonyms;
    private readonly ILogger<ElasticsearchProductSearchService> _log;

    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Regex FuzzyWordRegex = new(@"[\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private static readonly Regex DimensionSeparatorRegex = new(
        @"\d\s*[xх×]\s*\d",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] SourceFields = {
        "id", "netUid", "vendorCode", "vendorCodeClean", "name", "nameUA",
        "description", "descriptionUA", "searchName", "searchNameUA",
        "searchDescription", "searchDescriptionUA", "mainOriginalNumber",
        "mainOriginalNumberClean", "originalNumbers", "originalNumbersClean",
        "size", "sizeClean", "packingStandard", "orderStandard", "ucgfea",
        "volume", "top", "weight", "hasAnalogue", "hasComponent", "hasImage",
        "image", "measureUnitId", "available", "availableQtyUk",
        "availableQtyUkVat", "availableQtyPl", "availableQtyPlVat",
        "availableQty", "isForWeb", "isForSale", "isForZeroSale", "slugId",
        "slugNetUid", "slugUrl", "slugLocale", "retailPrice", "retailPriceVat",
        "retailCurrencyCode", "updatedAt"
    };

    public ElasticsearchProductSearchService(
        HttpClient httpClient,
        IOptions<ElasticsearchSettings> settings,
        SearchTextProcessor textProcessor,
        ILogger<ElasticsearchProductSearchService> logger,
        ISynonymProvider? synonymProvider = null) {
        _http = httpClient;
        _settings = settings.Value;
        _textProcessor = textProcessor;
        _synonyms = synonymProvider;
        _log = logger;
    }

    public async Task<ProductSearchResult> SearchAsync(
        string query, string locale = "uk", int limit = 20, int offset = 0, CancellationToken ct = default) {
        ProductSearchResultWithDocs result = await SearchWithDocsAsync(query, locale, limit, offset, ct);

        return new ProductSearchResult {
            ProductIds = result.Documents.Select(document => document.Id).ToList(),
            TotalCount = result.TotalCount,
            SearchTimeMs = result.SearchTimeMs,
            IsFallback = result.IsFallback
        };
    }

    public async Task<ProductSearchResultWithDocs> SearchWithDocsAsync(
        string query, string locale = "uk", int limit = 20, int offset = 0, CancellationToken ct = default) {
        SearchPlan? strict = CreatePlan(query, relaxed: false);
        if (strict is null)
            return ProductSearchResultWithDocs.Empty;

        SearchResult result = await ExecuteSearchAsync(BuildSearchQuery(strict, locale, limit, offset), ct);
        if (result.Total == 0
            && CreatePlan(query, relaxed: true) is { } relaxed
            && !string.Equals(relaxed.Signature, strict.Signature, StringComparison.Ordinal)) {
            SearchResult second = await ExecuteSearchAsync(BuildSearchQuery(relaxed, locale, limit, offset), ct);
            result = second with { TookMs = result.TookMs + second.TookMs };
        }

        bool isFallback = false;
        if (result.Total == 0 && BuildFuzzyFallbackQuery(query, limit, offset) is { } fuzzyQuery) {
            SearchResult fuzzy = await ExecuteSearchAsync(fuzzyQuery, ct);
            if (fuzzy.Total > 0) {
                result = fuzzy with { TookMs = result.TookMs + fuzzy.TookMs };
                isFallback = true;
            }
        }

        return new ProductSearchResultWithDocs {
            Documents = result.Documents,
            TotalCount = result.Total,
            SearchTimeMs = result.TookMs,
            IsFallback = isFallback
        };
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct = default) {
        try {
            HttpResponseMessage response = await _http.GetAsync("_cluster/health", ct);
            return response.IsSuccessStatusCode;
        } catch {
            return false;
        }
    }

    public async Task<ElasticsearchDebugResult> SearchDebugAsync(
        string query, string locale = "uk", int limit = 20, int offset = 0, CancellationToken ct = default) {

        ElasticsearchDebugResult debug = new ElasticsearchDebugResult {
            OriginalQuery = query,
            Locale = locale
        };

        SearchPlan? plan = CreatePlan(query, relaxed: false);
        if (plan is null) {
            return debug;
        }

        debug.NormalizedQuery = NumberNormalizer.NormalizeQuery(query);
        debug.Terms = plan.Groups.SelectMany(group => group.Terms).Select(term => term.Text).ToList();

        object esQuery = BuildSearchQuery(plan, locale, limit, offset);
        debug.ElasticsearchQuery = JsonSerializer.Serialize(esQuery, new JsonSerializerOptions { WriteIndented = true });

        SearchResult result = await ExecuteSearchAsync(esQuery, ct);

        debug.TotalFound = result.Total;
        debug.SearchTimeMs = result.TookMs;
        debug.ProductIds = result.Documents.Select(document => document.Id).ToList();

        return debug;
    }

    private SearchPlan? CreatePlan(string? query, bool relaxed) {
        if (string.IsNullOrWhiteSpace(query)) return null;

        List<SearchTermGroup> groups = ParseAlternatives(query, relaxed).ToList();
        if (groups.Count == 0) return null;

        string normalized = _textProcessor.NormalizeText(query);
        string? rewritten = _synonyms?.Apply(normalized);
        if (!string.IsNullOrWhiteSpace(rewritten)
            && !string.Equals(rewritten, normalized, StringComparison.Ordinal)) {
            HashSet<string> known = groups.Select(GroupKey).ToHashSet(StringComparer.Ordinal);
            groups.AddRange(ParseAlternatives(rewritten, relaxed).Where(group => known.Add(GroupKey(group))));
        }

        return new SearchPlan(groups, !relaxed);
    }

    private static IReadOnlyList<SearchTermGroup> ParseAlternatives(string query, bool relaxed) {
        IReadOnlyList<SearchTermGroup> groups = SearchQueryParser.ParseGroups(query, MaxSearchTerms, relaxed);
        return relaxed || groups.All(group => group.IsCodeLike)
            ? groups
            : SearchQueryParser.Merge(groups);
    }

    private static string GroupKey(SearchTermGroup group) =>
        FileSynonymProvider.PhraseKey(group.Terms.Select(term => term.Text));

    private static object BuildSearchQuery(SearchPlan plan, string locale, int limit, int offset) {
        List<object> functions = new List<object>();
        List<List<object>> alternatives = new List<List<object>>();
        foreach (SearchTermGroup group in plan.Groups) {
            alternatives.Add(BuildGroupQuery(group, locale, plan.RequireShortTerms, functions, alternatives.Count == 0));
        }

        List<object> mustClauses = alternatives.Count == 1
            ? alternatives[0]
            : [
                new {
                    @bool = new {
                        should = alternatives.Select(clauses => (object)new { @bool = new { must = clauses } }).ToArray(),
                        minimum_should_match = 1
                    }
                }
            ];

        return new {
            from = offset,
            size = limit,
            timeout = SearchTimeout,
            _source = SourceFields,
            query = new {
                function_score = new {
                    query = new {
                        @bool = new {
                            must = mustClauses,
                            filter = new[] {
                                new { term = new { isForWeb = true } }
                            }
                        }
                    },
                    functions = functions,
                    score_mode = "sum",
                    boost_mode = "replace"
                }
            },
            sort = new object[] {
                "_score",
                new Dictionary<string, object> { ["nameUA.keyword"] = new { order = "asc" } },
                new { id = new { order = "asc" } }
            }
        };
    }

    private static List<object> BuildGroupQuery(
        SearchTermGroup group,
        string locale,
        bool requireShortTerms,
        List<object> functions,
        bool scoreAvailability) {
        string[] terms = group.Terms.Select(term => term.Text).ToArray();
        string[] originalTerms = group.Terms.Select(term => term.Original).ToArray();
        string compactCode = group.CompactCode;
        bool[] requiredTerms = terms
            .Select((term, i) => IsNgramSearchable(term) || IsDimensionSearchTerm(originalTerms[i]))
            .ToArray();
        bool hasRequiredTerm = requiredTerms.Any(required => required);
        bool useCompactCode = terms.Length is > 1 and <= MaxCompactCodeTerms
                              && compactCode.Length >= MinNgramSearchTermLength;

        // Build must clauses - each term must match somewhere (AND logic between terms)
        List<object> mustClauses = new List<object>();
        for (int i = 0; i < terms.Length; i++) {
            if (requiredTerms[i]) {
                mustClauses.Add(BuildTermMatchQuery(terms[i], locale, originalTerms[i]));
            } else if (!hasRequiredTerm || requireShortTerms && terms[i].Length == RequiredShortTermLength) {
                mustClauses.Add(BuildShortTermMatchQuery(terms[i], originalTerms[i]));
            }
        }

        if (useCompactCode) {
            mustClauses = [
                new {
                    @bool = new {
                        should = new object[] {
                            new { @bool = new { must = mustClauses } },
                            BuildCompactCodeMatchQuery(compactCode)
                        },
                        minimum_should_match = 1
                    }
                }
            ];
        }

        // Build scoring functions to match SQL V1 ranking:
        // SQL V1 ORDER BY:
        // 1. MainOriginalNumberExact DESC
        // 2. Available DESC
        // 3. HundredPercentMatch DESC (exact on SearchNameUA/VendorCode/MainOriginalNumber)
        // 4. OriginalNumber_Match DESC
        // 5. SearchVendorCode_Match DESC
        // 6. (OriginalNumber OR SearchName OR SearchNameUA) DESC
        // 7. (SearchDescription OR SearchDescriptionUA) DESC
        // 8. SearchSize_Match DESC

        // Analyze terms to determine scoring strategy
        bool hasCyrillicTerms = terms.Any(ContainsCyrillic);

        // Detect dimension-like queries (d=45, 15x5, M14x1.5)
        bool isDimensionQuery = originalTerms.Any(IsDimensionSearchTerm);

        // 1. Exact match on MainOriginalNumber
        // Lower weight for dimension queries - we don't want "d=45" to boost products with "D45" as their main number
        int mainOriginalNumberWeight = isDimensionQuery ? 5000 : 100000;
        functions.Add(new {
            filter = BuildExactMatchQuery("mainOriginalNumberClean", compactCode),
            weight = mainOriginalNumberWeight
        });

        // 2. Available (products in stock)
        if (scoreAvailability) {
            functions.Add(new {
                filter = new { term = new { available = true } },
                weight = 50000
            });
        }

        // 3. Exact match on SearchNameUA (for Cyrillic queries)
        if (hasCyrillicTerms) {
            functions.Add(new {
                filter = BuildExactMatchQuery("searchNameUA", string.Concat(terms)),
                weight = 40000
            });
        }

        // 3b. Exact match on VendorCode
        functions.Add(new {
            filter = BuildExactMatchQuery("vendorCodeClean", compactCode),
            weight = 40000
        });

        if (useCompactCode) {
            functions.Add(new {
                filter = BuildNgramMatchQuery("vendorCodeClean.ngram", compactCode),
                weight = 5000
            });
            functions.Add(new {
                filter = new {
                    @bool = new {
                        should = new object[] {
                            BuildNgramMatchQuery("mainOriginalNumberClean.ngram", compactCode),
                            BuildNgramMatchQuery("originalNumbersClean.ngram", compactCode)
                        }
                    }
                },
                weight = 3000
            });
        }

        (string primarySearchName, string secondarySearchName) = locale == "uk"
            ? ("searchNameUA", "searchName")
            : ("searchName", "searchNameUA");
        (string primaryDesc, string secondaryDesc) = locale == "uk"
            ? ("searchDescriptionUA", "searchDescription")
            : ("searchDescription", "searchDescriptionUA");

        // Per-term scoring with different weights based on term type
        for (int i = 0; i < terms.Length; i++) {
            string termLower = terms[i];
            string originalTerm = originalTerms[i];
            bool isNgramTerm = IsNgramSearchable(termLower);
            if (isNgramTerm && ContainsCyrillic(termLower)) {
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{primarySearchName}.ngram", termLower),
                    weight = 3000
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{secondarySearchName}.ngram", termLower),
                    weight = 2500
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{primaryDesc}.ngram", termLower),
                    weight = 500
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{secondaryDesc}.ngram", termLower),
                    weight = 400
                });
                if (CyrillicLightStemmer.TryStem(termLower, out string stem)) {
                    functions.Add(new {
                        filter = BuildNgramMatchQuery($"{primarySearchName}.ngram", stem),
                        weight = 1000
                    });
                    functions.Add(new {
                        filter = BuildNgramMatchQuery($"{secondarySearchName}.ngram", stem),
                        weight = 800
                    });
                    functions.Add(new {
                        filter = BuildNgramMatchQuery($"{primaryDesc}.ngram", stem),
                        weight = 150
                    });
                    functions.Add(new {
                        filter = BuildNgramMatchQuery($"{secondaryDesc}.ngram", stem),
                        weight = 100
                    });
                }
            } else if (isNgramTerm) {
                functions.Add(new {
                    filter = BuildNgramMatchQuery("vendorCodeClean.ngram", termLower),
                    weight = 5000
                });
                functions.Add(new {
                    filter = new {
                        @bool = new {
                            should = new object[] {
                                BuildNgramMatchQuery("mainOriginalNumberClean.ngram", termLower),
                                BuildNgramMatchQuery("originalNumbersClean.ngram", termLower)
                            }
                        }
                    },
                    weight = 3000
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{primarySearchName}.ngram", termLower),
                    weight = 1500
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{secondarySearchName}.ngram", termLower),
                    weight = 1200
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{primaryDesc}.ngram", termLower),
                    weight = 300
                });
                functions.Add(new {
                    filter = BuildNgramMatchQuery($"{secondaryDesc}.ngram", termLower),
                    weight = 200
                });
            }

            // 8. Size match (for all terms)
            // Higher weight for dimension-like terms (e.g., "d=45", "15x5", "M14x1.5")
            bool isDimensionTerm = IsDimensionSearchTerm(originalTerm);
            // Very high weight for size when it looks like a dimension query - must beat originalNumbers (3000)
            int sizeWeight = isDimensionTerm ? 8000 : 100;

            if (isDimensionTerm) {
                // Size substring matching is intentionally limited to dimension-shaped terms.
                // Leading wildcards across every ordinary name/vendor query force Elasticsearch
                // to scan the size terms dictionary and make every new search substantially slower.
                functions.Add(new {
                    filter = new { wildcard = new Dictionary<string, object> { ["size"] = new { value = $"*{originalTerm}*", case_insensitive = true } } },
                    weight = sizeWeight
                });

                string termCleanForSize = Regex.Replace(termLower, @"[^a-z0-9а-яіїєґ]", "");
                if (!string.IsNullOrEmpty(termCleanForSize)) {
                    functions.Add(new {
                        filter = new { wildcard = new Dictionary<string, object> { ["sizeClean"] = new { value = $"*{termCleanForSize}*" } } },
                        weight = sizeWeight
                    });
                }
            }
        }

        return mustClauses;
    }

    private static bool ContainsCyrillic(string term) =>
        term.Any(c => c is >= 'а' and <= 'я' or >= 'А' and <= 'Я'
            or 'і' or 'ї' or 'є' or 'ґ' or 'І' or 'Ї' or 'Є' or 'Ґ');

    private static object BuildTermMatchQuery(string term, string locale, string originalTerm) {
        // Each term can match in ANY of these fields (OR logic within term)
        // N-gram fields provide PATINDEX-like substring matching without broad wildcards.
        List<object> shouldClauses = new List<object>();

        AddNgramFieldMatches(shouldClauses, term, locale);
        if (CyrillicLightStemmer.TryStem(term, out string stem)) {
            AddNgramFieldMatches(shouldClauses, stem, locale);
        }

        if (IsDimensionSearchTerm(originalTerm)) {
            // Preserve substring semantics for explicit dimensions without penalizing
            // ordinary product-name, OEM, and vendor-code searches.
            shouldClauses.Add(new { wildcard = new Dictionary<string, object> { ["size"] = new { value = $"*{originalTerm}*", case_insensitive = true } } });

            string termClean = Regex.Replace(term, @"[^a-z0-9а-яіїєґ]", "");
            if (!string.IsNullOrEmpty(termClean)) {
                shouldClauses.Add(new { wildcard = new Dictionary<string, object> { ["sizeClean"] = new { value = $"*{termClean}*" } } });
            }
        }

        return new {
            @bool = new {
                should = shouldClauses,
                minimum_should_match = 1
            }
        };
    }

    private static void AddNgramFieldMatches(List<object> clauses, string term, string locale) {
        clauses.Add(BuildNgramMatchQuery("vendorCodeClean.ngram", term));

        clauses.Add(BuildNgramMatchQuery("mainOriginalNumberClean.ngram", term));
        clauses.Add(BuildNgramMatchQuery("originalNumbersClean.ngram", term));

        (string primaryName, string secondaryName) = locale == "uk"
            ? ("searchNameUA", "searchName")
            : ("searchName", "searchNameUA");
        clauses.Add(BuildNgramMatchQuery($"{primaryName}.ngram", term));
        clauses.Add(BuildNgramMatchQuery($"{secondaryName}.ngram", term));

        (string primaryDesc, string secondaryDesc) = locale == "uk"
            ? ("searchDescriptionUA", "searchDescription")
            : ("searchDescription", "searchDescriptionUA");
        clauses.Add(BuildNgramMatchQuery($"{primaryDesc}.ngram", term));
        clauses.Add(BuildNgramMatchQuery($"{secondaryDesc}.ngram", term));
    }

    private static bool IsNgramSearchable(string term) => term.Length >= MinNgramSearchTermLength;

    private static object BuildExactMatchQuery(string field, string value) {
        return new {
            match = new Dictionary<string, object> {
                [field] = new {
                    query = value,
                    analyzer = "lowercase_analyzer"
                }
            }
        };
    }

    private static object BuildCompactCodeMatchQuery(string compactCode) {
        return new {
            @bool = new {
                should = new object[] {
                    BuildNgramMatchQuery("vendorCodeClean.ngram", compactCode),
                    BuildNgramMatchQuery("mainOriginalNumberClean.ngram", compactCode),
                    BuildNgramMatchQuery("originalNumbersClean.ngram", compactCode)
                },
                minimum_should_match = 1
            }
        };
    }

    private static object BuildShortTermMatchQuery(string term, string originalTerm) {
        string codePrefix = NumberNormalizer.FoldLookalikes(term);
        string wordPrefix = new string(originalTerm.Where(char.IsLetterOrDigit).ToArray());
        List<object> shouldClauses = [
            new { prefix = new Dictionary<string, object> { ["vendorCodeClean"] = codePrefix } },
            new { prefix = new Dictionary<string, object> { ["mainOriginalNumberClean"] = codePrefix } },
            new { prefix = new Dictionary<string, object> { ["originalNumbersClean"] = codePrefix } },
            new { prefix = new Dictionary<string, object> { ["sizeClean"] = codePrefix } }
        ];
        foreach (string prefix in new[] { wordPrefix, codePrefix, NumberNormalizer.UnfoldLookalikes(codePrefix) }
                     .Where(value => value.Length > 0)
                     .Distinct(StringComparer.Ordinal)) {
            shouldClauses.Add(new { prefix = new Dictionary<string, object> { ["nameUA"] = prefix } });
            shouldClauses.Add(new { prefix = new Dictionary<string, object> { ["name"] = prefix } });
        }

        return new {
            @bool = new {
                should = shouldClauses,
                minimum_should_match = 1
            }
        };
    }

    internal static object? BuildFuzzyFallbackQuery(string query, int limit, int offset) {
        string[] words = FuzzyWordRegex.Matches(query ?? string.Empty)
            .Select(match => match.Value.ToLowerInvariant())
            .Take(MaxSearchTerms)
            .ToArray();
        if (words.Length == 0 || words.Sum(word => word.Count(char.IsLetter)) < MinFuzzyLetters) {
            return null;
        }

        return new {
            from = offset,
            size = limit,
            timeout = SearchTimeout,
            _source = SourceFields,
            query = new {
                function_score = new {
                    query = new {
                        @bool = new {
                            must = new object[] {
                                new {
                                    multi_match = new {
                                        query = string.Join(' ', words),
                                        fields = new[] { "nameUA", "name" },
                                        fuzziness = "AUTO",
                                        prefix_length = 1,
                                        max_expansions = 50,
                                        @operator = "and"
                                    }
                                }
                            },
                            filter = new[] {
                                new { term = new { isForWeb = true } }
                            }
                        }
                    },
                    functions = new object[] {
                        new {
                            filter = new { term = new { available = true } },
                            weight = 10
                        }
                    },
                    score_mode = "sum",
                    boost_mode = "sum"
                }
            },
            sort = new object[] {
                "_score",
                new Dictionary<string, object> { ["nameUA.keyword"] = new { order = "asc" } },
                new { id = new { order = "asc" } }
            }
        };
    }

    private static object BuildNgramMatchQuery(string field, string term) {
        // The field's index analyzer emits every 3..15 character n-gram. Reusing it as
        // the search analyzer multiplies each user term into many Lucene bool clauses,
        // once for every searched field and scoring function. A keyword-style search
        // analyzer keeps this to one clause and works with existing indices. Since the
        // index stores n-grams only up to 15 characters, use a matching bounded token.
        string searchTerm = term.Length <= MaxNgramSearchTermLength
            ? term
            : term[..MaxNgramSearchTermLength];

        return new {
            match = new Dictionary<string, object> {
                [field] = new {
                    query = searchTerm,
                    analyzer = "lowercase_analyzer"
                }
            }
        };
    }

    private static bool IsDimensionSearchTerm(string term) {
        if (string.IsNullOrWhiteSpace(term) || !term.Any(char.IsDigit)) {
            return false;
        }

        return term.Contains('=') || DimensionSeparatorRegex.IsMatch(term);
    }

    private async Task<SearchResult> ExecuteSearchAsync(object query, CancellationToken ct) {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(query, JsonOptions);
        ByteArrayContent content = new ByteArrayContent(json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage response;
        try {
            response = await _http.PostAsync($"{_settings.IndexName}/_search", content, ct);
        } catch (HttpRequestException exception) {
            throw new SearchBackendUnavailableException("Elasticsearch is unreachable.", exception);
        } catch (TaskCanceledException exception) when (!ct.IsCancellationRequested) {
            throw new SearchBackendUnavailableException("Elasticsearch did not answer in time.", exception);
        }

        if (!response.IsSuccessStatusCode) {
            string error = await response.Content.ReadAsStringAsync(ct);
            _log.LogWarning(
                "Elasticsearch search failed with HTTP {StatusCode}: {Error}",
                (int)response.StatusCode,
                error);
            throw new SearchBackendUnavailableException(
                $"Elasticsearch rejected the search with HTTP {(int)response.StatusCode}.");
        }

        await using Stream responseStream = await response.Content.ReadAsStreamAsync(ct);
        using JsonDocument doc = await JsonDocument.ParseAsync(responseStream, cancellationToken: ct);
        JsonElement root = doc.RootElement;

        if (root.TryGetProperty("timed_out", out JsonElement timedOut) && timedOut.ValueKind == JsonValueKind.True) {
            throw new SearchBackendUnavailableException(
                $"Elasticsearch did not finish the search within {SearchTimeout}.");
        }

        int took = root.GetProperty("took").GetInt32();
        int total = root.GetProperty("hits").GetProperty("total").GetProperty("value").GetInt32();
        JsonElement hits = root.GetProperty("hits").GetProperty("hits");

        List<ProductSearchDocument> documents = new List<ProductSearchDocument>();
        foreach (JsonElement hit in hits.EnumerateArray()) {
            if (hit.TryGetProperty("_source", out JsonElement source)) {
                ProductSearchDocument document = ParseDocument(source);
                documents.Add(document);
            }
        }

        return new SearchResult(documents, total, took);
    }

    private static ProductSearchDocument ParseDocument(JsonElement source) {
        return new ProductSearchDocument {
            Id = source.TryGetProperty("id", out JsonElement id) ? id.GetInt64() : 0,
            NetUid = source.TryGetProperty("netUid", out JsonElement netUid) ? netUid.GetString() ?? "" : "",
            VendorCode = source.TryGetProperty("vendorCode", out JsonElement vc) ? vc.GetString() ?? "" : "",
            VendorCodeClean = source.TryGetProperty("vendorCodeClean", out JsonElement vcc) ? vcc.GetString() ?? "" : "",
            Name = source.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "",
            NameUA = source.TryGetProperty("nameUA", out JsonElement nameUA) ? nameUA.GetString() ?? "" : "",
            Description = source.TryGetProperty("description", out JsonElement desc) ? desc.GetString() ?? "" : "",
            DescriptionUA = source.TryGetProperty("descriptionUA", out JsonElement descUA) ? descUA.GetString() ?? "" : "",
            SearchName = source.TryGetProperty("searchName", out JsonElement sn) ? sn.GetString() ?? "" : "",
            SearchNameUA = source.TryGetProperty("searchNameUA", out JsonElement snUA) ? snUA.GetString() ?? "" : "",
            SearchDescription = source.TryGetProperty("searchDescription", out JsonElement sd) ? sd.GetString() ?? "" : "",
            SearchDescriptionUA = source.TryGetProperty("searchDescriptionUA", out JsonElement sdUA) ? sdUA.GetString() ?? "" : "",
            MainOriginalNumber = source.TryGetProperty("mainOriginalNumber", out JsonElement mon) ? mon.GetString() ?? "" : "",
            MainOriginalNumberClean = source.TryGetProperty("mainOriginalNumberClean", out JsonElement monc) ? monc.GetString() ?? "" : "",
            OriginalNumbers = ParseStringArray(source, "originalNumbers"),
            OriginalNumbersClean = ParseStringArray(source, "originalNumbersClean"),
            Size = source.TryGetProperty("size", out JsonElement size) ? size.GetString() ?? "" : "",
            SizeClean = source.TryGetProperty("sizeClean", out JsonElement sc) ? sc.GetString() ?? "" : "",
            PackingStandard = source.TryGetProperty("packingStandard", out JsonElement ps) ? ps.GetString() ?? "" : "",
            OrderStandard = source.TryGetProperty("orderStandard", out JsonElement os) ? os.GetString() ?? "" : "",
            Ucgfea = source.TryGetProperty("ucgfea", out JsonElement ucg) ? ucg.GetString() ?? "" : "",
            Volume = source.TryGetProperty("volume", out JsonElement vol) ? vol.GetString() ?? "" : "",
            Top = source.TryGetProperty("top", out JsonElement top) ? top.GetString() ?? "" : "",
            Weight = source.TryGetProperty("weight", out JsonElement weight) ? weight.GetDouble() : 0,
            HasAnalogue = source.TryGetProperty("hasAnalogue", out JsonElement ha) && ha.GetBoolean(),
            HasComponent = source.TryGetProperty("hasComponent", out JsonElement hc) && hc.GetBoolean(),
            HasImage = source.TryGetProperty("hasImage", out JsonElement hi) && hi.GetBoolean(),
            Image = source.TryGetProperty("image", out JsonElement img) ? img.GetString() ?? "" : "",
            MeasureUnitId = source.TryGetProperty("measureUnitId", out JsonElement mui) ? mui.GetInt64() : 0,
            Available = source.TryGetProperty("available", out JsonElement avail) && avail.GetBoolean(),
            AvailableQtyUk = source.TryGetProperty("availableQtyUk", out JsonElement aqUk) ? aqUk.GetDouble() : 0,
            AvailableQtyUkVat = source.TryGetProperty("availableQtyUkVat", out JsonElement aqUkVat) ? aqUkVat.GetDouble() : 0,
            AvailableQtyPl = source.TryGetProperty("availableQtyPl", out JsonElement aqPl) ? aqPl.GetDouble() : 0,
            AvailableQtyPlVat = source.TryGetProperty("availableQtyPlVat", out JsonElement aqPlVat) ? aqPlVat.GetDouble() : 0,
            AvailableQty = source.TryGetProperty("availableQty", out JsonElement aq) ? aq.GetDouble() : 0,
            IsForWeb = source.TryGetProperty("isForWeb", out JsonElement ifw) && ifw.GetBoolean(),
            IsForSale = source.TryGetProperty("isForSale", out JsonElement ifs) && ifs.GetBoolean(),
            IsForZeroSale = source.TryGetProperty("isForZeroSale", out JsonElement ifzs) && ifzs.GetBoolean(),
            SlugId = source.TryGetProperty("slugId", out JsonElement slugId) ? slugId.GetInt64() : 0,
            SlugNetUid = source.TryGetProperty("slugNetUid", out JsonElement slugNetUid) ? slugNetUid.GetString() ?? "" : "",
            SlugUrl = source.TryGetProperty("slugUrl", out JsonElement slugUrl) ? slugUrl.GetString() ?? "" : "",
            SlugLocale = source.TryGetProperty("slugLocale", out JsonElement slugLocale) ? slugLocale.GetString() ?? "" : "",
            RetailPrice = source.TryGetProperty("retailPrice", out JsonElement rp) ? rp.GetDecimal() : 0,
            RetailPriceVat = source.TryGetProperty("retailPriceVat", out JsonElement rpv) ? rpv.GetDecimal() : 0,
            RetailCurrencyCode = source.TryGetProperty("retailCurrencyCode", out JsonElement rcc) ? rcc.GetString() ?? "EUR" : "EUR",
            UpdatedAt = source.TryGetProperty("updatedAt", out JsonElement updatedAt) && updatedAt.TryGetDateTime(out DateTime dt)
                ? new DateTimeOffset(dt).ToUnixTimeSeconds()
                : 0
        };
    }

    private static List<string> ParseStringArray(JsonElement source, string propertyName) {
        if (!source.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
            return [];

        List<string> result = new List<string>();
        foreach (JsonElement item in prop.EnumerateArray()) {
            if (item.ValueKind == JsonValueKind.String) {
                result.Add(item.GetString() ?? "");
            }
        }
        return result;
    }

    private sealed record SearchResult(List<ProductSearchDocument> Documents, int Total, int TookMs);

    private sealed record SearchPlan(IReadOnlyList<SearchTermGroup> Groups, bool RequireShortTerms) {
        public string Signature { get; } =
            string.Join('|', Groups.Select(group => string.Join(' ', group.Terms.Select(term => term.Text))))
            + (RequireShortTerms && Groups.Any(HasRequiredShortTerm) ? "!" : string.Empty);

        private static bool HasRequiredShortTerm(SearchTermGroup group) =>
            group.Terms.Any(term => term.Text.Length == RequiredShortTermLength && !IsDimensionSearchTerm(term.Original))
            && group.Terms.Any(term => IsNgramSearchable(term.Text) || IsDimensionSearchTerm(term.Original));
    }
}

public sealed class ElasticsearchDebugResult {
    public string OriginalQuery { get; set; } = "";
    public string NormalizedQuery { get; set; } = "";
    public string Locale { get; set; } = "";
    public List<string> Terms { get; set; } = [];
    public string ElasticsearchQuery { get; set; } = "";
    public int TotalFound { get; set; }
    public int SearchTimeMs { get; set; }
    public List<long> ProductIds { get; set; } = [];
}
