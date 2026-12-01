using GBA.Search.Sync;

namespace GBA.Ecommerce.Api.Tests;

public sealed class ProductSyncRepositoryBatchTests {
    [Fact]
    public void Product_ids_are_sent_as_one_deduplicated_json_array() {
        Assert.Equal("[3,1,2]", ProductSyncRepository.SerializeIds([3, 1, 3, 2, 1]));
        Assert.Equal("[]", ProductSyncRepository.SerializeIds([]));
    }

    [Fact]
    public void Original_numbers_are_read_in_a_stable_order_so_unchanged_documents_compare_equal() {
        Assert.EndsWith(
            "ORDER BY pon.ProductID, pon.ID",
            ProductSyncRepository.OriginalNumbersByProductIdsSql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Product_ids_are_read_from_a_single_json_parameter() {
        foreach (string sql in new[] {
                     ProductSyncRepository.ProductsByIdsSql,
                     ProductSyncRepository.OriginalNumbersByProductIdsSql
                 }) {
            Assert.Contains("OPENJSON(@IdsJson)", sql, StringComparison.Ordinal);
            Assert.DoesNotContain(" IN @", sql, StringComparison.Ordinal);
        }
    }
}
