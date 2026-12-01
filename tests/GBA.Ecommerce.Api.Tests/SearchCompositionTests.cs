using GBA.Search.Elasticsearch;
using GBA.Search.Extensions;
using GBA.Search.Services;
using GBA.Search.Services.Synonyms;
using GBA.Search.Sync;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace GBA.Ecommerce.Api.Tests;

public sealed class SearchCompositionTests {
    [Fact]
    public void Every_search_service_resolves_from_the_container_the_host_builds() {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["Elasticsearch:Url"] = "http://127.0.0.1:1",
                ["SearchSync:Enabled"] = "false"
            })
            .Build();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment());
        services.AddElasticsearchSearch(configuration, () => new SqlConnection());

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        using IServiceScope scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IElasticsearchSyncService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IElasticsearchProductSearchService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IProductSearchService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ISearchSyncStateStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SearchSyncHealthProbe>());
        Assert.IsType<FileSynonymProvider>(scope.ServiceProvider.GetRequiredService<ISynonymProvider>());
        Assert.Contains(
            scope.ServiceProvider.GetServices<IHostedService>(),
            service => service is ProductSearchSyncBackgroundService);
    }

    private sealed class TestEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "GBA.Ecommerce.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
