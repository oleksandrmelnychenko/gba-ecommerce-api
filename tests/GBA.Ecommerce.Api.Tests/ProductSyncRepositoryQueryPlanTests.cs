using System.Text.RegularExpressions;
using GBA.Search.Sync;

namespace GBA.Ecommerce.Api.Tests;

public sealed class ProductSyncRepositoryQueryPlanTests {
    private static readonly string[] PriceInputTables = [
        "ProductPricing", "ProductProductGroup", "PricingProductGroupDiscount", "ProductGroupDiscount"
    ];

    [Fact]
    public void Change_probe_ignores_tables_the_index_does_not_use() {
        foreach (string table in PriceInputTables.Append("ClientAgreement").Append("Pricing")) {
            Assert.DoesNotContain(table, ProductSyncRepository.DirectChangedProductIdsSql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Projection_reads_no_price_tables() {
        foreach (string sql in new[] { ProductSyncRepository.AllProductsSql, ProductSyncRepository.ProductsByIdsSql }) {
            Assert.DoesNotContain("Pricing", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("ProductProductGroup", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("Discount", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("RetailPrice", sql, StringComparison.Ordinal);
            Assert.Contains("pa.StorageID = rc.StorageId", sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Price_inputs_are_watched_only_by_the_price_fingerprint() {
        string sql = ProductSyncRepository.PriceChangeFingerprintSql;

        foreach (string table in PriceInputTables) {
            Assert.Contains($"FROM {table} WHERE Updated > @Since", sql, StringComparison.Ordinal);
            Assert.Contains($"FROM {table} WHERE Created > @Since", sql, StringComparison.Ordinal);
        }
        Assert.Contains("FROM Product WHERE Updated > @Since", sql, StringComparison.Ordinal);
        Assert.Contains("FROM Pricing pr", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("JOIN", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Change_detection_uses_one_timestamp_range_per_branch() {
        foreach (string sql in new[] {
                     ProductSyncRepository.DirectChangedProductIdsSql,
                     ProductSyncRepository.PriceChangeFingerprintSql
                 }) {
            Assert.DoesNotMatch(new Regex(@"@Since\s+OR\b", RegexOptions.IgnoreCase), sql);
            Assert.DoesNotMatch(new Regex(@"\bOR\s+[\w.]*(Updated|Created)\s*>", RegexOptions.IgnoreCase), sql);
        }

        string direct = Regex.Replace(ProductSyncRepository.DirectChangedProductIdsSql, @"\s+", " ");
        foreach (string branch in new[] {
                     "SELECT ID FROM Product WHERE Updated > @Since",
                     "SELECT ProductID FROM ProductOriginalNumber WHERE Updated > @Since",
                     "SELECT ProductID FROM ProductOriginalNumber WHERE Created > @Since",
                     "SELECT pon.ProductID FROM OriginalNumber on_ INNER JOIN ProductOriginalNumber pon ON pon.OriginalNumberID = on_.ID AND pon.Deleted = 0 WHERE on_.Updated > @Since",
                     "SELECT ProductID FROM ProductAvailability WHERE Updated > @Since",
                     "SELECT ProductID FROM ProductSlug WHERE Updated > @Since",
                     "SELECT ProductID FROM ProductSlug WHERE Created > @Since"
                 }) {
            Assert.Contains(branch, direct, StringComparison.Ordinal);
        }

        Assert.Equal(7, Regex.Matches(direct, @"> @Since").Count);
        Assert.Equal(6, Regex.Matches(direct, @"\bUNION SELECT\b").Count);
        Assert.DoesNotContain("UNION ALL", direct, StringComparison.Ordinal);
        Assert.Contains("SELECT TOP (1) p.ID FROM Product p WHERE p.ID = changed.ID AND p.Deleted = 0", direct, StringComparison.Ordinal);
    }

    [Fact]
    public void Change_detection_plan_does_not_depend_on_the_first_watermark() {
        string direct = Regex.Replace(ProductSyncRepository.DirectChangedProductIdsSql, @"\s+", " ");

        Assert.EndsWith(
            "OPTION (MAXDOP 1, OPTIMIZE FOR (@Since = '9999-12-31T23:59:59.997'), " +
            "USE HINT ('DISABLE_ROW_MODE_MEMORY_GRANT_FEEDBACK', 'DISABLE_BATCH_MODE_MEMORY_GRANT_FEEDBACK'))",
            direct,
            StringComparison.Ordinal);
    }
}
