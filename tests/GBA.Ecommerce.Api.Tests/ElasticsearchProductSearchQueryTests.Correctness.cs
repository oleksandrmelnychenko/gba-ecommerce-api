using System.Net;
using System.Text;
using System.Text.Json;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Models;
using GBA.Search.Services;
using GBA.Search.Services.Synonyms;
using GBA.Search.Text;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchProductSearchQueryTests {
    [Theory]
    [InlineData("06A115561B/06A115561")]
    [InlineData("06A115561B, 06A115561")]
    [InlineData("06A115561B;06A115561")]
    [InlineData("06A115561B|06A115561")]
    public async Task Codes_joined_by_a_list_separator_are_searched_as_alternatives(string query) {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync(query);

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        JsonElement alternatives = Assert.Single(Must(request).EnumerateArray())
            .GetProperty("bool")
            .GetProperty("should");
        Assert.Equal(2, alternatives.GetArrayLength());
        Assert.Equal(["06a115561b"], NgramQueries(alternatives[0]).Distinct());
        Assert.Equal(["06a115561"], NgramQueries(alternatives[1]).Distinct());
        Assert.Contains("06a115561b", ExactMatchQueries(request.RootElement, "mainOriginalNumberClean"));
        Assert.Contains("06a115561", ExactMatchQueries(request.RootElement, "mainOriginalNumberClean"));
        Assert.Contains("06a115561", ExactMatchQueries(request.RootElement, "vendorCodeClean"));
        Assert.DoesNotContain(NgramQueries(request.RootElement), value => value.Length == 15);
    }

    [Fact]
    public async Task A_slash_inside_one_code_keeps_the_query_it_builds_today() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("W 950/26");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        Assert.Contains("95026", NgramQueries(request.RootElement));
        Assert.Contains("w95026", NgramQueries(request.RootElement));
        Assert.DoesNotContain("950", NgramQueries(request.RootElement));
    }

    [Fact]
    public async Task Listed_words_are_searched_together_first_and_as_alternatives_only_when_that_finds_nothing() {
        SequencedSearchHandler handler = new(0, 1);
        ElasticsearchProductSearchService service = CreateService(handler);

        ProductSearchResultWithDocs result = await service.SearchWithDocsAsync("колодки, диски");

        Assert.Equal(2, handler.Requests.Count);
        using JsonDocument together = JsonDocument.Parse(handler.Requests[0]);
        using JsonDocument alternatives = JsonDocument.Parse(handler.Requests[1]);
        JsonElement togetherTerms = Assert.Single(Must(together).EnumerateArray())
            .GetProperty("bool").GetProperty("should")[0]
            .GetProperty("bool").GetProperty("must");
        Assert.Equal(2, togetherTerms.GetArrayLength());
        JsonElement either = Assert.Single(Must(alternatives).EnumerateArray())
            .GetProperty("bool").GetProperty("should");
        Assert.Equal(2, either.GetArrayLength());
        Assert.Contains("колодки", NgramQueries(either[0]));
        Assert.DoesNotContain("диски", NgramQueries(either[0]));
        Assert.Contains("диски", NgramQueries(either[1]));
        Assert.Single(result.Documents);
        Assert.False(result.IsFallback);
    }

    [Fact]
    public async Task Cyrillic_terms_also_match_their_stem_through_the_ngram_fields_ranked_below_the_exact_form() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("амортизатори");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        JsonElement term = Assert.Single(Must(request).EnumerateArray());
        Assert.Equal(["амортизатори", "амортизатор"], NgramQueries(term).Distinct());
        Assert.Equal(3000, FunctionWeight(request, "searchNameUA.ngram", "амортизатори"));
        Assert.Equal(1000, FunctionWeight(request, "searchNameUA.ngram", "амортизатор"));
        Assert.Equal(500, FunctionWeight(request, "searchDescriptionUA.ngram", "амортизатори"));
        Assert.Equal(150, FunctionWeight(request, "searchDescriptionUA.ngram", "амортизатор"));
    }

    [Theory]
    [InlineData("колодка гальмівна", "колодки гальмівні")]
    [InlineData("лампа", "лампи")]
    [InlineData("підшипник", "підшипники")]
    [InlineData("фільтр", "фільтри")]
    [InlineData("амортизатор", "амортизатори")]
    public async Task Singular_and_plural_forms_require_the_same_stems(string singular, string plural) {
        Assert.Equal(await RequiredStemsAsync(singular), await RequiredStemsAsync(plural));
    }

    [Fact]
    public async Task Latin_terms_and_codes_are_not_stemmed() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("filters SEM18487");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        Assert.Equal(
            ["filters", "filterssem18487", "sem18487"],
            NgramQueries(request.RootElement).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_two_character_term_next_to_a_longer_one_is_required_as_a_word_or_code_prefix() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("лампа h7");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        JsonElement terms = Assert.Single(Must(request).EnumerateArray())
            .GetProperty("bool").GetProperty("should")[0]
            .GetProperty("bool").GetProperty("must");
        Assert.Equal(2, terms.GetArrayLength());
        Assert.Contains("лампа", NgramQueries(terms[0]));
        Assert.Empty(NgramQueries(terms[1]));
        Assert.Equal(["h7", "н7"], PrefixQueries(terms[1], "nameUA"));
        Assert.Equal(["h7", "н7"], PrefixQueries(terms[1], "name"));
        Assert.Equal(["h7"], PrefixQueries(terms[1], "vendorCodeClean"));
        Assert.Equal(["h7"], PrefixQueries(terms[1], "mainOriginalNumberClean"));
        Assert.Equal(["h7"], PrefixQueries(terms[1], "originalNumbersClean"));
        Assert.Equal(["h7"], PrefixQueries(terms[1], "sizeClean"));
        Assert.Equal(1, terms[1].GetProperty("bool").GetProperty("minimum_should_match").GetInt32());
    }

    [Fact]
    public async Task A_two_character_term_typed_in_cyrillic_lookalikes_searches_both_alphabets() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("лампа Н7");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        Assert.Equal(["h7", "н7"], PrefixQueries(Must(request), "nameUA").Order(StringComparer.Ordinal));
        Assert.Equal(["h7"], PrefixQueries(Must(request), "vendorCodeClean"));
    }

    [Fact]
    public async Task Short_terms_do_not_make_a_longer_query_unmatchable() {
        SequencedSearchHandler handler = new(0, 1);
        ElasticsearchProductSearchService service = CreateService(handler);

        ProductSearchResultWithDocs result = await service.SearchWithDocsAsync("болт M8");

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"prefix\":{\"nameUA\":\"m8\"}", handler.Requests[0], StringComparison.Ordinal);
        using JsonDocument relaxed = JsonDocument.Parse(handler.Requests[1]);
        string[] ngramQueries = NgramQueries(relaxed.RootElement).ToArray();
        Assert.Contains("болт", ngramQueries);
        Assert.DoesNotContain("m8", ngramQueries);
        Assert.DoesNotContain("\"prefix\"", handler.Requests[1], StringComparison.Ordinal);
        Assert.Single(result.Documents);
        Assert.False(result.IsFallback);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_backend_error_is_not_reported_as_zero_hits(HttpStatusCode status) {
        ElasticsearchProductSearchService service = CreateService(new FailingSearchHandler(
            _ => new HttpResponseMessage(status) { Content = new StringContent("{\"error\":\"rejected\"}") }));

        await Assert.ThrowsAsync<SearchBackendUnavailableException>(() => service.SearchWithDocsAsync("амортизатор"));
        await Assert.ThrowsAsync<SearchBackendUnavailableException>(() => service.SearchAsync("амортизатор"));
    }

    [Fact]
    public async Task A_connection_failure_or_client_timeout_is_reported_as_backend_unavailable() {
        ElasticsearchProductSearchService refused = CreateService(new FailingSearchHandler(
            _ => throw new HttpRequestException("Connection refused")));
        ElasticsearchProductSearchService timedOut = CreateService(new FailingSearchHandler(
            _ => throw new TaskCanceledException("The request timed out", new TimeoutException())));

        await Assert.ThrowsAsync<SearchBackendUnavailableException>(() => refused.SearchWithDocsAsync("амортизатор"));
        await Assert.ThrowsAsync<SearchBackendUnavailableException>(() => timedOut.SearchWithDocsAsync("амортизатор"));
    }

    [Fact]
    public async Task A_request_cancelled_by_the_caller_is_not_reported_as_a_backend_failure() {
        using CancellationTokenSource cancellation = new();
        ElasticsearchProductSearchService service = CreateService(new FailingSearchHandler(token => {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.SearchWithDocsAsync("амортизатор", ct: cancellation.Token));
    }

    [Fact]
    public async Task A_search_cut_short_by_the_elasticsearch_timeout_is_not_served_as_a_page() {
        ElasticsearchProductSearchService service = CreateService(new FailingSearchHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(
                    "{\"took\":5000,\"timed_out\":true,\"hits\":{\"total\":{\"value\":3},\"hits\":[]}}",
                    Encoding.UTF8,
                    "application/json")
            }));

        await Assert.ThrowsAsync<SearchBackendUnavailableException>(() => service.SearchWithDocsAsync("амортизатор"));
    }

    [Fact]
    public async Task Search_requests_do_not_fetch_retail_price_fields() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("амортизатор");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        Assert.DoesNotContain(
            request.RootElement.GetProperty("_source").EnumerateArray().Select(field => field.GetString()!),
            field => field.StartsWith("retail", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Every_search_request_carries_a_five_second_timeout() {
        SequencedSearchHandler handler = new(0, 0);
        ElasticsearchProductSearchService service = CreateService(handler);

        await service.SearchWithDocsAsync("амартизатор");

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, body => {
            using JsonDocument request = JsonDocument.Parse(body);
            Assert.Equal("5s", request.RootElement.GetProperty("timeout").GetString());
        });
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("*")]
    [InlineData("?")]
    [InlineData("\\")]
    [InlineData("((( ")]
    [InlineData(" / , ; | ")]
    public async Task A_query_that_normalizes_to_nothing_returns_nothing_without_calling_elasticsearch(string query) {
        SequencedSearchHandler handler = new(20);
        ElasticsearchProductSearchService service = CreateService(handler);

        ProductSearchResultWithDocs documents = await service.SearchWithDocsAsync(query);
        ProductSearchResult ids = await service.SearchAsync(query);

        Assert.Empty(handler.Requests);
        Assert.Empty(documents.Documents);
        Assert.Equal(0, documents.TotalCount);
        Assert.Empty(ids.ProductIds);
    }

    [Fact]
    public async Task A_phrase_from_the_synonym_table_is_searched_as_an_additional_alternative() {
        CaptureSearchHandler handler = new();
        ElasticsearchProductSearchService service = CreateService(
            handler,
            new StubSynonymProvider(("колодки тормозные", "колодки гальмівні")));

        await service.SearchWithDocsAsync("Колодки тормозные");

        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        JsonElement alternatives = Assert.Single(Must(request).EnumerateArray())
            .GetProperty("bool").GetProperty("should");
        Assert.Equal(2, alternatives.GetArrayLength());
        Assert.Contains("тормозные", NgramQueries(alternatives[0]));
        Assert.DoesNotContain("гальмівні", NgramQueries(alternatives[0]));
        Assert.Contains("гальмівні", NgramQueries(alternatives[1]));
        Assert.DoesNotContain("тормозные", NgramQueries(alternatives[1]));
    }

    [Theory]
    [InlineData("колодки гальмівні")]
    [InlineData("колодка гальмівна")]
    public async Task The_form_the_synonym_table_maps_to_does_not_get_a_duplicate_alternative(string query) {
        CaptureSearchHandler plain = new();
        CaptureSearchHandler withSynonyms = new();

        await CreateService(plain).SearchWithDocsAsync(query);
        await CreateService(withSynonyms, new StubSynonymProvider((query, "колодки гальмівні")))
            .SearchWithDocsAsync(query);

        Assert.Equal(plain.RequestJson, withSynonyms.RequestJson);
    }

    [Theory]
    [InlineData("амортизатор кабіни")]
    [InlineData("SEM18487")]
    [InlineData("06A115561B/06A115561")]
    public async Task A_query_outside_the_synonym_table_is_built_exactly_as_without_it(string query) {
        CaptureSearchHandler plain = new();
        CaptureSearchHandler withSynonyms = new();

        await CreateService(plain).SearchWithDocsAsync(query);
        await CreateService(withSynonyms, new StubSynonymProvider(("колодки тормозные", "колодки гальмівні")))
            .SearchWithDocsAsync(query);

        Assert.Equal(plain.RequestJson, withSynonyms.RequestJson);
    }

    [Fact]
    public void The_synonym_file_maps_a_russian_phrase_to_its_ukrainian_form() {
        string directory = Path.Combine(Path.GetTempPath(), "gba-synonyms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try {
            File.WriteAllText(
                Path.Combine(directory, "search_synonyms.txt"),
                "колодки тормозные,колодки гальмівні\nфильтр масляный,фільтр масляний\n");
            SearchTextProcessor processor = new();
            using FileSynonymProvider provider = new(
                new StaticOptionsMonitor<SearchSynonymsSettings>(new SearchSynonymsSettings()),
                processor,
                new TestHostEnvironment(directory),
                NullLogger<FileSynonymProvider>.Instance);

            Assert.Equal("колодки гальмівні man", provider.Apply(processor.NormalizeText("Колодки тормозные MAN")));
            Assert.Equal("колодки гальмівні", provider.Apply("тормозные колодки"));
            Assert.Equal("колодки гальмівні", provider.Apply("колодка тормозная"));
            Assert.Equal("фільтр масляний", provider.Apply("масляные фильтры"));
            Assert.Equal("амортизатор", provider.Apply("амортизатор"));
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<string[]> RequiredStemsAsync(string query) {
        CaptureSearchHandler handler = new();
        await CreateService(handler).SearchWithDocsAsync(query);
        using JsonDocument request = JsonDocument.Parse(handler.RequestJson!);
        string[] nameTerms = MatchQueries(Must(request), "searchNameUA.ngram").Distinct().ToArray();
        return nameTerms
            .Where(term => !nameTerms.Any(other => other.Length < term.Length && term.StartsWith(other, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static JsonElement Must(JsonDocument request) => request.RootElement
        .GetProperty("query")
        .GetProperty("function_score")
        .GetProperty("query")
        .GetProperty("bool")
        .GetProperty("must");

    private static IEnumerable<string> NgramQueries(JsonElement element) =>
        EnumerateNgramMatchOptions(element).Select(options => options.GetProperty("query").GetString()!);

    private static IEnumerable<string> MatchQueries(JsonElement element, string field) =>
        ExactMatchQueries(element, field);

    private static List<string> PrefixQueries(JsonElement element, string field) {
        List<string> values = [];
        CollectPrefixQueries(element, field, values);
        return values;
    }

    private static void CollectPrefixQueries(JsonElement element, string field, List<string> values) {
        if (element.ValueKind == JsonValueKind.Object) {
            if (element.TryGetProperty("prefix", out JsonElement prefix)
                && prefix.TryGetProperty(field, out JsonElement value)) {
                values.Add(value.GetString()!);
            }

            foreach (JsonProperty property in element.EnumerateObject()) {
                CollectPrefixQueries(property.Value, field, values);
            }
        } else if (element.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement item in element.EnumerateArray()) {
                CollectPrefixQueries(item, field, values);
            }
        }
    }

    private static int FunctionWeight(JsonDocument request, string field, string term) {
        foreach (JsonElement function in request.RootElement
                     .GetProperty("query")
                     .GetProperty("function_score")
                     .GetProperty("functions")
                     .EnumerateArray()) {
            JsonElement filter = function.GetProperty("filter");
            if (filter.TryGetProperty("match", out JsonElement match)
                && match.TryGetProperty(field, out JsonElement options)
                && options.GetProperty("query").GetString() == term) {
                return function.GetProperty("weight").GetInt32();
            }
        }

        throw new Xunit.Sdk.XunitException($"No scoring function matches {field} = {term}.");
    }

    private static ElasticsearchProductSearchService CreateService(
        HttpMessageHandler handler,
        ISynonymProvider synonyms) {
        HttpClient client = new(handler) {
            BaseAddress = new Uri("http://elasticsearch/")
        };

        return new ElasticsearchProductSearchService(
            client,
            Options.Create(new ElasticsearchSettings { IndexName = "products" }),
            new SearchTextProcessor(),
            NullLogger<ElasticsearchProductSearchService>.Instance,
            synonyms);
    }

    private sealed class StubSynonymProvider(params (string From, string To)[] phrases) : ISynonymProvider {
        public string Apply(string normalizedQuery) {
            foreach ((string from, string to) in phrases) {
                normalizedQuery = normalizedQuery.Replace(from, to, StringComparison.Ordinal);
            }

            return normalizedQuery;
        }
    }

    private sealed class FailingSearchHandler(Func<CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(cancellationToken));
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T> {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class TestHostEnvironment(string contentRoot) : IHostEnvironment {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "GBA.Ecommerce.Api.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
