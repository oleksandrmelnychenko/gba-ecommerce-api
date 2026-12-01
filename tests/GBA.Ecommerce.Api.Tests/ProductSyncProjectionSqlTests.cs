using Dapper;
using GBA.Search.Sync;
using Microsoft.Data.SqlClient;

namespace GBA.Ecommerce.Api.Tests;

[Collection(CheckoutSqlCollection.Name)]
public sealed class ProductSyncProjectionSqlTests : IDisposable {
    private readonly CheckoutSqlFixture fixture;
    private readonly string? databaseName;
    private readonly string? connectionString;

    public ProductSyncProjectionSqlTests(CheckoutSqlFixture fixture) {
        this.fixture = fixture;
        if (!fixture.IsConfigured) return;

        string name = "GbaSearchProjectionTest_" + Guid.NewGuid().ToString("N");
        using SqlConnection server = fixture.Open();
        server.Execute($"CREATE DATABASE [{name}]");
        databaseName = name;
        connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) {
            InitialCatalog = name, Pooling = false
        }.ConnectionString;
        try {
            using SqlConnection db = Open();
            db.Execute(SchemaSql);
            db.Execute(SeedSql);
        } catch {
            Dispose();
            throw;
        }
    }

    public void Dispose() {
        if (databaseName == null) return;
        SqlConnection.ClearAllPools();
        using SqlConnection server = fixture.Open();
        server.Execute($"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}]");
    }

    [ProductSyncSqlFact]
    public async Task Without_a_retail_client_the_projection_reports_no_retail_configuration_and_total_stock_only() {
        ProductSyncRepository repository = new(() => new SqlConnection(connectionString));

        string signature = await repository.GetRetailConfigurationSignatureAsync();
        List<ProductSyncData> all = await repository.GetAllProductsAsync();
        List<ProductSyncData> byIds = await repository.GetProductsByIdsAsync([2, 1, 3, 999, 1]);

        Assert.Equal(ProductSyncRepository.MissingRetailConfigurationSignature, signature);
        foreach (List<ProductSyncData> products in new[] { all, byIds }) {
            Assert.Equal([1L, 2L], products.Select(product => product.Id));
            Assert.All(products, product => Assert.False(product.HasRetailConfiguration));
            Assert.All(products, product => Assert.Equal(0, product.AvailableQtyUk));
            Assert.Equal([8d, 7d], products.Select(product => product.AvailableQty));
        }
    }

    [ProductSyncSqlFact]
    public async Task With_a_retail_client_stock_comes_from_the_one_retail_storage_and_every_column_maps() {
        ProductSyncRepository repository = new(() => new SqlConnection(connectionString));
        using (SqlConnection db = Open()) {
            db.Execute(RetailClientSql);
        }

        string signature = await repository.GetRetailConfigurationSignatureAsync();
        List<ProductSyncData> all = await repository.GetAllProductsAsync();
        List<ProductSyncData> byIds = await repository.GetProductsByIdsAsync([2, 1, 3, 999, 1]);
        Dictionary<long, List<string>> numbers = await repository.GetOriginalNumbersForProductsAsync([1, 2, 3]);

        Assert.Matches("^[0-9A-F]{64}$", signature);
        foreach (List<ProductSyncData> products in new[] { all, byIds }) {
            Assert.Equal([1L, 2L], products.Select(product => product.Id));
            Assert.All(products, product => Assert.True(product.HasRetailConfiguration));
            Assert.Equal([5d, 0d], products.Select(product => product.AvailableQtyUk));
            Assert.Equal([8d, 7d], products.Select(product => product.AvailableQty));
        }

        ProductSyncData lamp = byIds[0];
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), lamp.NetUid);
        Assert.Equal("H7 24V", lamp.VendorCode);
        Assert.Equal("H724V", lamp.SearchVendorCode);
        Assert.Equal("Лампа H7 24V", lamp.NameUA);
        Assert.Equal("лампаh724v", lamp.SearchNameUA);
        Assert.Equal("d=45", lamp.Size);
        Assert.Equal(0.25, lamp.Weight);
        Assert.True(lamp.IsForWeb);
        Assert.True(lamp.IsForSale);
        Assert.Equal(11, lamp.MeasureUnitId);
        Assert.Equal(101, lamp.SlugId);
        Assert.Equal("lampa-h7", lamp.SlugUrl);
        Assert.Equal("uk", lamp.SlugLocale);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 19, 55), lamp.Updated);
        Assert.Equal(string.Empty, byIds[1].Image);
        Assert.Equal(0, byIds[1].SlugId);
        Assert.Equal(["B-200", "A-100"], numbers[1]);
        Assert.False(numbers.ContainsKey(2));
    }

    [ProductSyncSqlFact]
    public async Task The_retail_signature_changes_with_the_storage_and_not_with_prices() {
        ProductSyncRepository repository = new(() => new SqlConnection(connectionString));
        using SqlConnection db = Open();
        db.Execute(RetailClientSql);

        string initial = await repository.GetRetailConfigurationSignatureAsync();
        db.Execute("UPDATE dbo.Agreement SET IsSelected = 0, CurrencyID = 2 WHERE ID = 1; INSERT dbo.Currency(ID, Deleted) VALUES (2, 0);");
        string afterAgreementEdit = await repository.GetRetailConfigurationSignatureAsync();
        db.Execute("UPDATE dbo.Storage SET RetailPriority = 0, ForEcommerce = 1, OrganizationID = 10 WHERE ID = 2");
        string afterStorageSwitch = await repository.GetRetailConfigurationSignatureAsync();
        db.Execute("UPDATE dbo.Client SET IsForRetail = 0 WHERE ID = 1");
        string afterClientRemoved = await repository.GetRetailConfigurationSignatureAsync();

        Assert.Equal(initial, afterAgreementEdit);
        Assert.NotEqual(initial, afterStorageSwitch);
        Assert.Equal(ProductSyncRepository.MissingRetailConfigurationSignature, afterClientRemoved);
    }

    private SqlConnection Open() {
        SqlConnection connection = new(connectionString);
        connection.Open();
        return connection;
    }

    private const string SchemaSql = """
        CREATE TABLE dbo.Product(
            ID bigint NOT NULL PRIMARY KEY, NetUID uniqueidentifier NOT NULL, VendorCode nvarchar(40) NULL, SearchVendorCode nvarchar(40) NULL,
            Name nvarchar(120) NULL, NameUA nvarchar(120) NULL, Description nvarchar(2000) NULL, DescriptionUA nvarchar(2000) NULL,
            MainOriginalNumber nvarchar(80) NULL, Size nvarchar(100) NULL, SearchName nvarchar(120) NULL, SearchNameUA nvarchar(120) NULL,
            SearchDescription nvarchar(2000) NULL, SearchDescriptionUA nvarchar(2000) NULL, PackingStandard nvarchar(max) NULL,
            OrderStandard nvarchar(max) NULL, UCGFEA nvarchar(max) NULL, Volume nvarchar(max) NULL, [Top] nvarchar(3) NULL, Weight float NULL,
            HasAnalogue bit NOT NULL, HasComponent bit NOT NULL, HasImage bit NOT NULL, Image nvarchar(max) NULL, MeasureUnitID bigint NOT NULL,
            IsForWeb bit NOT NULL, IsForSale bit NOT NULL, IsForZeroSale bit NOT NULL, Deleted bit NOT NULL, Updated datetime2 NOT NULL);
        CREATE TABLE dbo.ProductSlug(ID bigint NOT NULL PRIMARY KEY, NetUID uniqueidentifier NOT NULL, ProductID bigint NOT NULL, Url nvarchar(250) NULL, Locale nvarchar(4) NULL, Deleted bit NOT NULL, Updated datetime2 NOT NULL);
        CREATE TABLE dbo.Storage(ID bigint NOT NULL PRIMARY KEY, OrganizationID bigint NULL, ForVatProducts bit NOT NULL, ForEcommerce bit NOT NULL, ForDefective bit NOT NULL, Locale nvarchar(4) NULL, RetailPriority int NOT NULL, Deleted bit NOT NULL);
        CREATE TABLE dbo.ProductAvailability(ID bigint NOT NULL PRIMARY KEY, ProductID bigint NOT NULL, StorageID bigint NOT NULL, Amount float NOT NULL, Deleted bit NOT NULL);
        CREATE TABLE dbo.Agreement(ID bigint NOT NULL PRIMARY KEY, OrganizationID bigint NULL, WithVATAccounting bit NOT NULL, CurrencyID bigint NULL, IsActive bit NOT NULL, IsSelected bit NOT NULL, Deleted bit NOT NULL);
        CREATE TABLE dbo.ClientAgreement(ID bigint NOT NULL PRIMARY KEY, AgreementID bigint NOT NULL, ClientID bigint NOT NULL, Deleted bit NOT NULL);
        CREATE TABLE dbo.Client(ID bigint NOT NULL PRIMARY KEY, IsForRetail bit NOT NULL, Deleted bit NOT NULL);
        CREATE TABLE dbo.Currency(ID bigint NOT NULL PRIMARY KEY, Deleted bit NOT NULL);
        CREATE TABLE dbo.OriginalNumber(ID bigint NOT NULL PRIMARY KEY, Number nvarchar(max) NULL);
        CREATE TABLE dbo.ProductOriginalNumber(ID bigint NOT NULL PRIMARY KEY, ProductID bigint NOT NULL, OriginalNumberID bigint NOT NULL, Deleted bit NOT NULL);
        """;

    private const string SeedSql = """
        INSERT dbo.Product(ID, NetUID, VendorCode, SearchVendorCode, Name, NameUA, MainOriginalNumber, Size, SearchName, SearchNameUA, Weight,
                           HasAnalogue, HasComponent, HasImage, Image, MeasureUnitID, IsForWeb, IsForSale, IsForZeroSale, Deleted, Updated) VALUES
            (1, '11111111-1111-1111-1111-111111111111', N'H7 24V', N'H724V', N'Лампа', N'Лампа H7 24V', N'H7', N'd=45', N'лампа', N'лампаh724v', 0.25,
             1, 0, 1, N'lamp.png', 11, 1, 1, 0, 0, '2026-12-01T00:19:55'),
            (2, '22222222-2222-2222-2222-222222222222', N'SEM18487', N'SEM18487', N'Амортизатор', N'Амортизатор кабіни', NULL, NULL, N'амортизатор', N'амортизаторкабіни', NULL,
             0, 0, 0, NULL, 11, 1, 0, 0, 0, '2026-11-26T19:42:18'),
            (3, '33333333-3333-3333-3333-333333333333', N'GONE', N'GONE', N'Deleted', N'Deleted', NULL, NULL, N'deleted', N'deleted', NULL,
             0, 0, 0, NULL, 11, 1, 1, 0, 1, '2026-11-26T19:42:18');
        INSERT dbo.ProductSlug(ID, NetUID, ProductID, Url, Locale, Deleted, Updated) VALUES
            (100, NEWID(), 1, N'lampa-h7-old', N'uk', 0, '2026-01-01'),
            (101, NEWID(), 1, N'lampa-h7', N'uk', 0, '2026-06-01'),
            (102, NEWID(), 1, N'lampa-h7-pl', N'pl', 0, '2026-07-01');
        INSERT dbo.Storage(ID, OrganizationID, ForVatProducts, ForEcommerce, ForDefective, Locale, RetailPriority, Deleted) VALUES
            (1, 10, 0, 1, 0, N'uk', 1, 0),
            (2, 20, 0, 0, 0, N'uk', 5, 0),
            (3, 10, 0, 0, 1, N'uk', 9, 0);
        INSERT dbo.ProductAvailability(ID, ProductID, StorageID, Amount, Deleted) VALUES
            (1, 1, 1, 5, 0), (2, 1, 2, 3, 0), (3, 2, 2, 7, 0), (4, 2, 3, 40, 0), (5, 1, 1, 90, 1);
        INSERT dbo.OriginalNumber(ID, Number) VALUES (1, N'A-100'), (2, N'B-200'), (3, N'C-300');
        INSERT dbo.ProductOriginalNumber(ID, ProductID, OriginalNumberID, Deleted) VALUES
            (1, 1, 2, 0), (2, 1, 1, 0), (3, 1, 3, 1), (4, 1, 2, 0);
        """;

    private const string RetailClientSql = """
        INSERT dbo.Currency(ID, Deleted) VALUES (1, 0);
        INSERT dbo.Client(ID, IsForRetail, Deleted) VALUES (1, 1, 0);
        INSERT dbo.Agreement(ID, OrganizationID, WithVATAccounting, CurrencyID, IsActive, IsSelected, Deleted) VALUES (1, 10, 0, 1, 1, 1, 0);
        INSERT dbo.ClientAgreement(ID, AgreementID, ClientID, Deleted) VALUES (1, 1, 1, 0);
        """;
}
