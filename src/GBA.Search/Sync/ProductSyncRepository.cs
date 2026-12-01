using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using GBA.Search.Models;

namespace GBA.Search.Sync;

/// <summary>
/// Reads the SQL product projection consumed by Elasticsearch synchronization.
/// </summary>
public interface IProductSyncRepository {
    /// <summary>Returns every active product for a full index rebuild.</summary>
    Task<List<ProductSyncData>> GetAllProductsAsync();

    /// <summary>Returns product identifiers affected since the supplied watermark.</summary>
    Task<List<long>> GetChangedProductIdsAsync(DateTime since);

    /// <summary>Returns the current active projection for the supplied identifiers.</summary>
    Task<List<ProductSyncData>> GetProductsByIdsAsync(
        IReadOnlyCollection<long> ids);

    /// <summary>Returns identifiers deleted since the supplied watermark.</summary>
    Task<List<long>> GetDeletedProductIdsAsync(DateTime since);

    /// <summary>Returns original-number search aliases for the supplied products.</summary>
    Task<Dictionary<long, List<string>>> GetOriginalNumbersForProductsAsync(
        IEnumerable<long> productIds);

    Task<long> GetLiveProductCountAsync();

    Task<List<long>> GetLiveProductIdsAsync();

    Task<string> GetSourceFingerprintAsync(CancellationToken ct = default);

    Task<string> GetRetailConfigurationSignatureAsync();

    Task<DateTime?> GetOldestActiveWriteTransactionBeginUtcAsync(CancellationToken ct = default);

    Task<string> GetPriceChangeFingerprintAsync(DateTime since);
}

/// <summary>
/// Builds the Elasticsearch catalogue projection.
///
/// <para>
/// The AvailableQtyUk/UkVat/Pl/PlVat buckets are restricted to the single retail storage selected
/// by <c>StorageRepository.GetWithHighestPriority</c>. Anonymous checkout binds its agreement and
/// every reservation to that storage, so summing multiple ecommerce warehouses would advertise
/// stock that checkout cannot reserve. <c>AvailableQty</c> remains the whole-company diagnostic
/// figure; it is never used as the storefront's stock promise.
/// </para>
/// </summary>
public sealed class ProductSyncRepository(Func<IDbConnection> connectionFactory)
    : IProductSyncRepository {
    internal const string MissingRetailConfigurationSignature = "missing";

    internal static string ToRetailConfigurationSignature(string? signature) =>
        string.IsNullOrEmpty(signature) ? MissingRetailConfigurationSignature : signature;
    internal const string DirectChangedProductIdsSql = @"
SELECT live.ID
FROM (
    SELECT ID FROM Product WHERE Updated > @Since
    UNION SELECT ProductID FROM ProductOriginalNumber WHERE Updated > @Since
    UNION SELECT ProductID FROM ProductOriginalNumber WHERE Created > @Since
    UNION SELECT pon.ProductID FROM OriginalNumber on_ INNER JOIN ProductOriginalNumber pon ON pon.OriginalNumberID = on_.ID AND pon.Deleted = 0 WHERE on_.Updated > @Since
    UNION SELECT ProductID FROM ProductAvailability WHERE Updated > @Since
    UNION SELECT ProductID FROM ProductPricing WHERE Updated > @Since
    UNION SELECT ProductID FROM ProductPricing WHERE Created > @Since
    UNION SELECT ProductID FROM ProductProductGroup WHERE Updated > @Since
    UNION SELECT ProductID FROM ProductProductGroup WHERE Created > @Since
    UNION SELECT ProductID FROM ProductSlug WHERE Updated > @Since
    UNION SELECT ProductID FROM ProductSlug WHERE Created > @Since
) AS changed
CROSS APPLY (
    SELECT TOP (1) p.ID FROM Product p WHERE p.ID = changed.ID AND p.Deleted = 0
) AS live
OPTION (MAXDOP 1, OPTIMIZE FOR (@Since = '9999-12-31T23:59:59.997'), USE HINT ('DISABLE_ROW_MODE_MEMORY_GRANT_FEEDBACK', 'DISABLE_BATCH_MODE_MEMORY_GRANT_FEEDBACK'))";

    internal const string HasGlobalRetailDependencyChangesSql = @"
SELECT CAST(CASE
    WHEN EXISTS (SELECT 1 FROM PricingProductGroupDiscount WHERE Updated > @Since)
      OR EXISTS (SELECT 1 FROM PricingProductGroupDiscount WHERE Created > @Since)
      OR EXISTS (SELECT 1 FROM ProductGroupDiscount WHERE Updated > @Since)
      OR EXISTS (SELECT 1 FROM ProductGroupDiscount WHERE Created > @Since)
    THEN 1 ELSE 0
END AS bit)";

    internal const string RetailConfigurationSignatureSql = @"
;WITH RetailConfiguration AS (
    SELECT TOP (1)
        s.ID AS StorageId,
        ca.NetUID AS AgreementNetUid,
        a.PricingID AS PricingId,
        a.WithVATAccounting AS WithVat,
        c.Code AS CurrencyCode,
        s.Locale AS StorageLocale,
        s.ForDefective AS StorageForDefective,
        s.ForVatProducts AS StorageForVatProducts
    FROM Storage s
    INNER JOIN Agreement a
        ON a.OrganizationID = s.OrganizationID
        AND a.WithVATAccounting = s.ForVatProducts
        AND a.Deleted = 0
        AND a.IsActive = 1
    INNER JOIN ClientAgreement ca
        ON ca.AgreementID = a.ID
        AND ca.Deleted = 0
    INNER JOIN Client client
        ON client.ID = ca.ClientID
        AND client.IsForRetail = 1
        AND client.Deleted = 0
    INNER JOIN Currency c
        ON c.ID = a.CurrencyID
        AND c.Deleted = 0
    WHERE s.Deleted = 0
      AND s.ForEcommerce = 1
    ORDER BY s.RetailPriority, s.ID, a.IsSelected DESC, ca.ID
),
BasePricingHierarchy AS (
    SELECT rc.PricingId AS OriginalPricingId, pr.ID AS CurrentPricingId, pr.BasePricingID
    FROM RetailConfiguration rc
    INNER JOIN Pricing pr ON pr.ID = rc.PricingId AND pr.Deleted = 0
    UNION ALL
    SELECT bph.OriginalPricingId, pr.ID, pr.BasePricingID
    FROM Pricing pr
    INNER JOIN BasePricingHierarchy bph ON pr.ID = bph.BasePricingID
    WHERE pr.Deleted = 0
)
SELECT CASE WHEN EXISTS (SELECT 1 FROM RetailConfiguration) THEN CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
    (SELECT CONCAT(rc.StorageId, '|', rc.AgreementNetUid, '|', rc.PricingId, '|', rc.WithVat, '|', rc.CurrencyCode, '|', rc.StorageLocale, '|', rc.StorageForDefective, '|', rc.StorageForVatProducts) FROM RetailConfiguration rc),
    '#',
    (SELECT STRING_AGG(CONCAT(pr.ID, ':', pr.BasePricingID, ':', CONVERT(varchar(64), pr.CalculatedExtraCharge)), ',') WITHIN GROUP (ORDER BY pr.ID)
     FROM (SELECT DISTINCT CurrentPricingId FROM BasePricingHierarchy) h
     INNER JOIN Pricing pr ON pr.ID = h.CurrentPricingId)
)), 2) END";

    internal const string GlobalRetailDependencyProductIdsSql = @"
SELECT ppg.ProductID
FROM PricingProductGroupDiscount ppgd
INNER JOIN ProductProductGroup ppg ON ppg.ProductGroupID = ppgd.ProductGroupID AND ppg.Deleted = 0
INNER JOIN Product p ON p.ID = ppg.ProductID AND p.Deleted = 0
WHERE ppgd.Updated > @Since OR ppgd.Created > @Since
UNION
SELECT ppg.ProductID
FROM ProductGroupDiscount pgd
INNER JOIN ClientAgreement ca ON ca.ID = pgd.ClientAgreementID AND ca.Deleted = 0
INNER JOIN Client client ON client.ID = ca.ClientID AND client.IsForRetail = 1 AND client.Deleted = 0
INNER JOIN ProductProductGroup ppg ON ppg.ProductGroupID = pgd.ProductGroupID AND ppg.Deleted = 0
INNER JOIN Product p ON p.ID = ppg.ProductID AND p.Deleted = 0
WHERE pgd.Updated > @Since OR pgd.Created > @Since";

    internal const string LiveProductCountSql = "SELECT COUNT_BIG(*) FROM Product WHERE Deleted = 0";

    internal const string LiveProductIdsSql = "SELECT ID FROM Product WHERE Deleted = 0";

    internal const string SourceFingerprintSql = @"
SELECT CONCAT(
    CONVERT(varchar(33), d.create_date, 126), '|',
    CONVERT(varchar(36), drs.recovery_fork_guid), '|',
    (SELECT MIN(ID) FROM Product))
FROM sys.databases d
LEFT JOIN sys.database_recovery_status drs ON drs.database_id = d.database_id
WHERE d.database_id = DB_ID()";

    internal const string PriceChangeFingerprintSql = @"
SELECT CONCAT(
    (SELECT CONCAT(COUNT_BIG(*), ':', ISNULL(CHECKSUM_AGG(CHECKSUM(changed.Source, changed.ID, changed.Stamp)), 0))
     FROM (
        SELECT 1 AS Source, ID, Updated AS Stamp FROM Product WHERE Updated > @Since
        UNION ALL SELECT 2, ID, Updated FROM ProductPricing WHERE Updated > @Since
        UNION ALL SELECT 3, ID, Created FROM ProductPricing WHERE Created > @Since
        UNION ALL SELECT 4, ID, Updated FROM ProductProductGroup WHERE Updated > @Since
        UNION ALL SELECT 5, ID, Created FROM ProductProductGroup WHERE Created > @Since
        UNION ALL SELECT 6, ID, Updated FROM PricingProductGroupDiscount WHERE Updated > @Since
        UNION ALL SELECT 7, ID, Created FROM PricingProductGroupDiscount WHERE Created > @Since
        UNION ALL SELECT 8, ID, Updated FROM ProductGroupDiscount WHERE Updated > @Since
        UNION ALL SELECT 9, ID, Created FROM ProductGroupDiscount WHERE Created > @Since
     ) AS changed),
    '#',
    (SELECT ISNULL(CHECKSUM_AGG(CHECKSUM(pr.ID, pr.BasePricingID, pr.ExtraCharge, pr.CalculatedExtraCharge, pr.Deleted)), 0) FROM Pricing pr))
OPTION (MAXDOP 1, OPTIMIZE FOR (@Since = '9999-12-31T23:59:59.997'))";

    public async Task<string> GetPriceChangeFingerprintAsync(DateTime since) {
        using IDbConnection connection = connectionFactory();
        connection.Open();
        string? fingerprint = await connection.ExecuteScalarAsync<string>(
            PriceChangeFingerprintSql,
            new { Since = since },
            commandTimeout: 60);
        return fingerprint ?? string.Empty;
    }

    internal const string OldestActiveWriteTransactionSql = @"
SELECT MIN(DATEADD(MINUTE, -DATEPART(TZOFFSET, SYSDATETIMEOFFSET()), at.transaction_begin_time))
FROM sys.dm_tran_database_transactions dt
INNER JOIN sys.dm_tran_active_transactions at ON at.transaction_id = dt.transaction_id
WHERE dt.database_id = DB_ID()
  AND dt.database_transaction_type = 1";

    public async Task<DateTime?> GetOldestActiveWriteTransactionBeginUtcAsync(CancellationToken ct = default) {
        using IDbConnection connection = connectionFactory();
        CommandDefinition command = new(OldestActiveWriteTransactionSql, commandTimeout: 15, cancellationToken: ct);
        DateTime? oldest = await connection.ExecuteScalarAsync<DateTime?>(command);
        return oldest.HasValue ? DateTime.SpecifyKind(oldest.Value, DateTimeKind.Utc) : null;
    }

    public async Task<long> GetLiveProductCountAsync() {
        using IDbConnection connection = connectionFactory();
        connection.Open();
        return await connection.ExecuteScalarAsync<long>(LiveProductCountSql, commandTimeout: 60);
    }

    public async Task<List<long>> GetLiveProductIdsAsync() {
        using IDbConnection connection = connectionFactory();
        connection.Open();
        IEnumerable<long> ids = await connection.QueryAsync<long>(LiveProductIdsSql, commandTimeout: 120);
        return ids.AsList();
    }

    public async Task<string> GetRetailConfigurationSignatureAsync() {
        using IDbConnection connection = connectionFactory();
        connection.Open();
        string? signature = await connection.ExecuteScalarAsync<string>(RetailConfigurationSignatureSql, commandTimeout: 30);
        return ToRetailConfigurationSignature(signature);
    }

    public async Task<string> GetSourceFingerprintAsync(CancellationToken ct = default) {
        using IDbConnection connection = connectionFactory();
        CommandDefinition command = new(SourceFingerprintSql, commandTimeout: 30, cancellationToken: ct);
        string? fingerprint = await connection.ExecuteScalarAsync<string>(command);
        return fingerprint ?? string.Empty;
    }

    internal static string SerializeIds(IEnumerable<long> ids) =>
        "[" + string.Join(',', ids.Distinct()) + "]";

    public async Task<List<ProductSyncData>> GetAllProductsAsync() {
        using IDbConnection connection = connectionFactory();
        connection.Open();

        const string sql = @"
;WITH RetailConfiguration AS (
    SELECT TOP (1)
        s.ID AS StorageId,
        ca.NetUID AS AgreementNetUid,
        a.PricingID AS PricingId,
        a.WithVATAccounting AS WithVat,
        c.Code AS CurrencyCode
    FROM Storage s
    INNER JOIN Agreement a
        ON a.OrganizationID = s.OrganizationID
        AND a.WithVATAccounting = s.ForVatProducts
        AND a.Deleted = 0
        AND a.IsActive = 1
    INNER JOIN ClientAgreement ca
        ON ca.AgreementID = a.ID
        AND ca.Deleted = 0
    INNER JOIN Client client
        ON client.ID = ca.ClientID
        AND client.IsForRetail = 1
        AND client.Deleted = 0
    INNER JOIN Currency c
        ON c.ID = a.CurrencyID
        AND c.Deleted = 0
    WHERE s.Deleted = 0
      AND s.ForEcommerce = 1
    ORDER BY s.RetailPriority, s.ID, a.IsSelected DESC, ca.ID
),
BasePricingHierarchy AS (
    SELECT rc.PricingId AS OriginalPricingId, pr.ID AS CurrentPricingId, pr.BasePricingID
    FROM RetailConfiguration rc
    INNER JOIN Pricing pr ON pr.ID = rc.PricingId AND pr.Deleted = 0
    UNION ALL
    SELECT bph.OriginalPricingId, pr.ID, pr.BasePricingID
    FROM Pricing pr
    INNER JOIN BasePricingHierarchy bph ON pr.ID = bph.BasePricingID
    WHERE pr.Deleted = 0
),
BasePricingIds AS (
    SELECT OriginalPricingId, CurrentPricingId AS BasePricingId
    FROM BasePricingHierarchy
    WHERE BasePricingID IS NULL
)
SELECT
    p.ID AS Id,
    p.NetUID AS NetUid,
    p.VendorCode,
    ISNULL(p.SearchVendorCode, '') AS SearchVendorCode,
    ISNULL(p.Name, '') AS Name,
    ISNULL(p.NameUA, '') AS NameUA,
    ISNULL(p.Description, '') AS Description,
    ISNULL(p.DescriptionUA, '') AS DescriptionUA,
    ISNULL(p.MainOriginalNumber, '') AS MainOriginalNumber,
    ISNULL(p.Size, '') AS Size,
    LTRIM(RTRIM(CONCAT(ISNULL(p.SynonymsUA, ''), ' ', ISNULL(p.SearchSynonymsUA, '')))) AS Synonyms,
    ISNULL(p.SearchName, '') AS SearchName,
    ISNULL(p.SearchNameUA, '') AS SearchNameUA,
    ISNULL(p.SearchDescription, '') AS SearchDescription,
    ISNULL(p.SearchDescriptionUA, '') AS SearchDescriptionUA,
    ISNULL(p.SearchSize, '') AS SearchSize,
    ISNULL(p.PackingStandard, '') AS PackingStandard,
    ISNULL(p.OrderStandard, '') AS OrderStandard,
    ISNULL(p.UCGFEA, '') AS Ucgfea,
    ISNULL(p.Volume, '') AS Volume,
    ISNULL(p.[Top], '') AS [Top],
    ISNULL(p.Weight, 0) AS Weight,
    p.HasAnalogue,
    p.HasComponent,
    p.HasImage,
    ISNULL(p.Image, '') AS Image,
    p.MeasureUnitID AS MeasureUnitId,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'uk' AND s.ForVatProducts = 0 ORDER BY pa.ID), 0) AS AvailableQtyUk,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'uk' AND s.ForVatProducts = 1 ORDER BY pa.ID), 0) AS AvailableQtyUkVat,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'pl' AND s.ForVatProducts = 0 ORDER BY pa.ID), 0) AS AvailableQtyPl,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'pl' AND s.ForVatProducts = 1 ORDER BY pa.ID), 0) AS AvailableQtyPlVat,
    ISNULL((SELECT SUM(pa.Amount) FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.Deleted = 0 AND s.ForDefective = 0), 0) AS AvailableQty,
    p.IsForWeb,
    p.IsForSale,
    p.IsForZeroSale,
    CAST(CASE WHEN rc.StorageId IS NULL THEN 0 ELSE 1 END AS bit) AS HasRetailConfiguration,
    ISNULL(ps.ID, 0) AS SlugId,
    ISNULL(ps.NetUID, '00000000-0000-0000-0000-000000000000') AS SlugNetUid,
    ISNULL(ps.Url, '') AS SlugUrl,
    ISNULL(ps.Locale, '') AS SlugLocale,
    ISNULL(ROUND(
        pp.Price + (pp.Price * COALESCE(
            charge.CalculatedExtraCharge, pricing.CalculatedExtraCharge, 0) / 100.0)
    , 2), 0) AS RetailPrice,
    ISNULL(ROUND(
        pp.Price + (pp.Price * COALESCE(
            charge.CalculatedExtraCharge, pricing.CalculatedExtraCharge, 0) / 100.0)
    , 2), 0) AS RetailPriceVat,
    'EUR' AS RetailCurrencyCode,
    p.Updated
FROM Product p
OUTER APPLY (
    SELECT TOP (1) ps.ID, ps.NetUID, ps.Url, ps.Locale
    FROM ProductSlug ps
    WHERE ps.ProductID = p.ID
      AND ps.Locale = 'uk'
      AND ps.Deleted = 0
    ORDER BY ps.Updated DESC, ps.ID DESC
) ps
LEFT JOIN RetailConfiguration rc ON 1 = 1
OUTER APPLY (
    SELECT TOP (1) ppg.ProductGroupID
    FROM ProductProductGroup ppg
    WHERE ppg.ProductID = p.ID
      AND ppg.Deleted = 0
) pg
OUTER APPLY (
    SELECT TOP (1) ppgd.CalculatedExtraCharge
    FROM PricingProductGroupDiscount ppgd
    WHERE ppgd.PricingID = rc.PricingId
      AND ppgd.ProductGroupID = pg.ProductGroupID
      AND ppgd.Deleted = 0
) charge
LEFT JOIN BasePricingIds bpi ON bpi.OriginalPricingId = rc.PricingId
OUTER APPLY (
    SELECT TOP (1) pp.Price
    FROM ProductPricing pp
    WHERE pp.ProductID = p.ID
      AND pp.PricingID = bpi.BasePricingId
      AND pp.Deleted = 0
    ORDER BY pp.Updated DESC, pp.ID DESC
) pp
LEFT JOIN Pricing pricing ON pricing.ID = rc.PricingId AND pricing.Deleted = 0
WHERE p.Deleted = 0
ORDER BY p.ID";

        IEnumerable<ProductSyncData> products = await connection.QueryAsync<ProductSyncData>(sql, commandTimeout: 600);
        return products.AsList();
    }

    public async Task<List<ProductSyncData>> GetChangedProductsAsync(DateTime since) {
        using IDbConnection connection = connectionFactory();
        connection.Open();

        const string sql = @"
;WITH ChangedProductIds AS (
    SELECT p.ID FROM Product p WHERE p.Deleted = 0 AND p.Updated > @Since
    UNION
    SELECT pon.ProductID AS ID FROM ProductOriginalNumber pon INNER JOIN Product p ON p.ID = pon.ProductID AND p.Deleted = 0 WHERE pon.Updated > @Since OR pon.Created > @Since
    UNION
    SELECT pon.ProductID AS ID FROM OriginalNumber on_ INNER JOIN ProductOriginalNumber pon ON pon.OriginalNumberID = on_.ID AND pon.Deleted = 0 INNER JOIN Product p ON p.ID = pon.ProductID AND p.Deleted = 0 WHERE on_.Updated > @Since
    UNION
    SELECT pa.ProductID AS ID FROM ProductAvailability pa INNER JOIN Product p ON p.ID = pa.ProductID AND p.Deleted = 0 WHERE pa.Updated > @Since
    UNION
    SELECT pp.ProductID AS ID FROM ProductPricing pp INNER JOIN Product p ON p.ID = pp.ProductID AND p.Deleted = 0 WHERE pp.Updated > @Since OR pp.Created > @Since
    UNION
    SELECT ppg.ProductID AS ID FROM ProductProductGroup ppg INNER JOIN Product p ON p.ID = ppg.ProductID AND p.Deleted = 0 WHERE ppg.Updated > @Since OR ppg.Created > @Since
    UNION
    SELECT ps.ProductID AS ID FROM ProductSlug ps INNER JOIN Product p ON p.ID = ps.ProductID AND p.Deleted = 0 WHERE ps.Updated > @Since OR ps.Created > @Since
    UNION
    SELECT ppg.ProductID AS ID
    FROM PricingProductGroupDiscount ppgd
    INNER JOIN ProductProductGroup ppg ON ppg.ProductGroupID = ppgd.ProductGroupID AND ppg.Deleted = 0
    INNER JOIN Product p ON p.ID = ppg.ProductID AND p.Deleted = 0
    WHERE ppgd.Updated > @Since OR ppgd.Created > @Since
    UNION
    SELECT ppg.ProductID AS ID
    FROM ProductGroupDiscount pgd
    INNER JOIN ClientAgreement ca ON ca.ID = pgd.ClientAgreementID AND ca.Deleted = 0
    INNER JOIN Client client ON client.ID = ca.ClientID AND client.IsForRetail = 1 AND client.Deleted = 0
    INNER JOIN ProductProductGroup ppg ON ppg.ProductGroupID = pgd.ProductGroupID AND ppg.Deleted = 0
    INNER JOIN Product p ON p.ID = ppg.ProductID AND p.Deleted = 0
    WHERE pgd.Updated > @Since OR pgd.Created > @Since
),
RetailConfiguration AS (
    SELECT TOP (1)
        s.ID AS StorageId,
        ca.NetUID AS AgreementNetUid,
        a.PricingID AS PricingId,
        a.WithVATAccounting AS WithVat,
        c.Code AS CurrencyCode
    FROM Storage s
    INNER JOIN Agreement a
        ON a.OrganizationID = s.OrganizationID
        AND a.WithVATAccounting = s.ForVatProducts
        AND a.Deleted = 0
        AND a.IsActive = 1
    INNER JOIN ClientAgreement ca
        ON ca.AgreementID = a.ID
        AND ca.Deleted = 0
    INNER JOIN Client client
        ON client.ID = ca.ClientID
        AND client.IsForRetail = 1
        AND client.Deleted = 0
    INNER JOIN Currency c
        ON c.ID = a.CurrencyID
        AND c.Deleted = 0
    WHERE s.Deleted = 0
      AND s.ForEcommerce = 1
    ORDER BY s.RetailPriority, s.ID, a.IsSelected DESC, ca.ID
),
BasePricingHierarchy AS (
    SELECT rc.PricingId AS OriginalPricingId, pr.ID AS CurrentPricingId, pr.BasePricingID
    FROM RetailConfiguration rc
    INNER JOIN Pricing pr ON pr.ID = rc.PricingId AND pr.Deleted = 0
    UNION ALL
    SELECT bph.OriginalPricingId, pr.ID, pr.BasePricingID
    FROM Pricing pr
    INNER JOIN BasePricingHierarchy bph ON pr.ID = bph.BasePricingID
    WHERE pr.Deleted = 0
),
BasePricingIds AS (
    SELECT OriginalPricingId, CurrentPricingId AS BasePricingId
    FROM BasePricingHierarchy
    WHERE BasePricingID IS NULL
)
SELECT
    p.ID AS Id, p.NetUID AS NetUid, p.VendorCode,
    ISNULL(p.SearchVendorCode, '') AS SearchVendorCode,
    ISNULL(p.Name, '') AS Name, ISNULL(p.NameUA, '') AS NameUA,
    ISNULL(p.Description, '') AS Description, ISNULL(p.DescriptionUA, '') AS DescriptionUA,
    ISNULL(p.MainOriginalNumber, '') AS MainOriginalNumber, ISNULL(p.Size, '') AS Size,
    LTRIM(RTRIM(CONCAT(ISNULL(p.SynonymsUA, ''), ' ', ISNULL(p.SearchSynonymsUA, '')))) AS Synonyms,
    ISNULL(p.SearchName, '') AS SearchName, ISNULL(p.SearchNameUA, '') AS SearchNameUA,
    ISNULL(p.SearchDescription, '') AS SearchDescription, ISNULL(p.SearchDescriptionUA, '') AS SearchDescriptionUA,
    ISNULL(p.SearchSize, '') AS SearchSize,
    ISNULL(p.PackingStandard, '') AS PackingStandard, ISNULL(p.OrderStandard, '') AS OrderStandard,
    ISNULL(p.UCGFEA, '') AS Ucgfea, ISNULL(p.Volume, '') AS Volume,
    ISNULL(p.[Top], '') AS [Top], ISNULL(p.Weight, 0) AS Weight,
    p.HasAnalogue, p.HasComponent, p.HasImage, ISNULL(p.Image, '') AS Image, p.MeasureUnitID AS MeasureUnitId,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'uk' AND s.ForVatProducts = 0 ORDER BY pa.ID), 0) AS AvailableQtyUk,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'uk' AND s.ForVatProducts = 1 ORDER BY pa.ID), 0) AS AvailableQtyUkVat,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'pl' AND s.ForVatProducts = 0 ORDER BY pa.ID), 0) AS AvailableQtyPl,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'pl' AND s.ForVatProducts = 1 ORDER BY pa.ID), 0) AS AvailableQtyPlVat,
    ISNULL((SELECT SUM(pa.Amount) FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.Deleted = 0 AND s.ForDefective = 0), 0) AS AvailableQty,
    p.IsForWeb, p.IsForSale, p.IsForZeroSale,
    CAST(CASE WHEN rc.StorageId IS NULL THEN 0 ELSE 1 END AS bit) AS HasRetailConfiguration,
    ISNULL(ps.ID, 0) AS SlugId, ISNULL(ps.NetUID, '00000000-0000-0000-0000-000000000000') AS SlugNetUid,
    ISNULL(ps.Url, '') AS SlugUrl, ISNULL(ps.Locale, '') AS SlugLocale,
    ISNULL(ROUND(
        pp.Price + (pp.Price * COALESCE(
            charge.CalculatedExtraCharge, pricing.CalculatedExtraCharge, 0) / 100.0)
    , 2), 0) AS RetailPrice,
    ISNULL(ROUND(
        pp.Price + (pp.Price * COALESCE(
            charge.CalculatedExtraCharge, pricing.CalculatedExtraCharge, 0) / 100.0)
    , 2), 0) AS RetailPriceVat,
    'EUR' AS RetailCurrencyCode, p.Updated
FROM Product p
INNER JOIN ChangedProductIds c ON c.ID = p.ID
OUTER APPLY (
    SELECT TOP (1) ps.ID, ps.NetUID, ps.Url, ps.Locale
    FROM ProductSlug ps
    WHERE ps.ProductID = p.ID
      AND ps.Locale = 'uk'
      AND ps.Deleted = 0
    ORDER BY ps.Updated DESC, ps.ID DESC
) ps
LEFT JOIN RetailConfiguration rc ON 1 = 1
OUTER APPLY (
    SELECT TOP (1) ppg.ProductGroupID
    FROM ProductProductGroup ppg
    WHERE ppg.ProductID = p.ID
      AND ppg.Deleted = 0
) pg
OUTER APPLY (
    SELECT TOP (1) ppgd.CalculatedExtraCharge
    FROM PricingProductGroupDiscount ppgd
    WHERE ppgd.PricingID = rc.PricingId
      AND ppgd.ProductGroupID = pg.ProductGroupID
      AND ppgd.Deleted = 0
) charge
LEFT JOIN BasePricingIds bpi ON bpi.OriginalPricingId = rc.PricingId
OUTER APPLY (
    SELECT TOP (1) pp.Price
    FROM ProductPricing pp
    WHERE pp.ProductID = p.ID
      AND pp.PricingID = bpi.BasePricingId
      AND pp.Deleted = 0
    ORDER BY pp.Updated DESC, pp.ID DESC
) pp
LEFT JOIN Pricing pricing ON pricing.ID = rc.PricingId AND pricing.Deleted = 0
WHERE p.Deleted = 0
ORDER BY p.ID";

        IEnumerable<ProductSyncData> products = await connection.QueryAsync<ProductSyncData>(sql, new { Since = since }, commandTimeout: 300);
        return products.AsList();
    }

    public async Task<List<long>> GetChangedProductIdsAsync(DateTime since) {
        using IDbConnection connection = connectionFactory();
        connection.Open();

        IEnumerable<long> directIds = await connection.QueryAsync<long>(
            DirectChangedProductIdsSql,
            new { Since = since },
            commandTimeout: 120);

        HashSet<long> ids = new(directIds);

        // Pricing/group discount mutations can fan out to every product in an affected
        // group. Keep that expensive expansion out of the common incremental-sync plan:
        // first use two index-friendly EXISTS probes, and compile/run the joins only when
        // a global retail dependency actually changed inside the watermark window.
        bool hasGlobalDependencyChanges = await connection.ExecuteScalarAsync<bool>(
            HasGlobalRetailDependencyChangesSql,
            new { Since = since },
            commandTimeout: 30);

        if (!hasGlobalDependencyChanges) {
            return ids.ToList();
        }

        IEnumerable<long> dependencyIds = await connection.QueryAsync<long>(
            GlobalRetailDependencyProductIdsSql,
            new { Since = since },
            commandTimeout: 120);

        ids.UnionWith(dependencyIds);
        return ids.ToList();
    }

    internal const string ProductsByIdsSql = @"
;WITH ChangedProductIds AS (
    SELECT p.ID FROM (SELECT DISTINCT CAST([value] AS bigint) AS ID FROM OPENJSON(@IdsJson)) ids INNER JOIN Product p ON p.ID = ids.ID WHERE p.Deleted = 0
),
RetailConfiguration AS (
    SELECT TOP (1)
        s.ID AS StorageId,
        ca.NetUID AS AgreementNetUid,
        a.PricingID AS PricingId,
        a.WithVATAccounting AS WithVat,
        c.Code AS CurrencyCode
    FROM Storage s
    INNER JOIN Agreement a
        ON a.OrganizationID = s.OrganizationID
        AND a.WithVATAccounting = s.ForVatProducts
        AND a.Deleted = 0
        AND a.IsActive = 1
    INNER JOIN ClientAgreement ca
        ON ca.AgreementID = a.ID
        AND ca.Deleted = 0
    INNER JOIN Client client
        ON client.ID = ca.ClientID
        AND client.IsForRetail = 1
        AND client.Deleted = 0
    INNER JOIN Currency c
        ON c.ID = a.CurrencyID
        AND c.Deleted = 0
    WHERE s.Deleted = 0
      AND s.ForEcommerce = 1
    ORDER BY s.RetailPriority, s.ID, a.IsSelected DESC, ca.ID
),
BasePricingHierarchy AS (
    SELECT rc.PricingId AS OriginalPricingId, pr.ID AS CurrentPricingId, pr.BasePricingID
    FROM RetailConfiguration rc
    INNER JOIN Pricing pr ON pr.ID = rc.PricingId AND pr.Deleted = 0
    UNION ALL
    SELECT bph.OriginalPricingId, pr.ID, pr.BasePricingID
    FROM Pricing pr
    INNER JOIN BasePricingHierarchy bph ON pr.ID = bph.BasePricingID
    WHERE pr.Deleted = 0
),
BasePricingIds AS (
    SELECT OriginalPricingId, CurrentPricingId AS BasePricingId
    FROM BasePricingHierarchy
    WHERE BasePricingID IS NULL
)
SELECT
    p.ID AS Id, p.NetUID AS NetUid, p.VendorCode,
    ISNULL(p.SearchVendorCode, '') AS SearchVendorCode,
    ISNULL(p.Name, '') AS Name, ISNULL(p.NameUA, '') AS NameUA,
    ISNULL(p.Description, '') AS Description, ISNULL(p.DescriptionUA, '') AS DescriptionUA,
    ISNULL(p.MainOriginalNumber, '') AS MainOriginalNumber, ISNULL(p.Size, '') AS Size,
    LTRIM(RTRIM(CONCAT(ISNULL(p.SynonymsUA, ''), ' ', ISNULL(p.SearchSynonymsUA, '')))) AS Synonyms,
    ISNULL(p.SearchName, '') AS SearchName, ISNULL(p.SearchNameUA, '') AS SearchNameUA,
    ISNULL(p.SearchDescription, '') AS SearchDescription, ISNULL(p.SearchDescriptionUA, '') AS SearchDescriptionUA,
    ISNULL(p.SearchSize, '') AS SearchSize,
    ISNULL(p.PackingStandard, '') AS PackingStandard, ISNULL(p.OrderStandard, '') AS OrderStandard,
    ISNULL(p.UCGFEA, '') AS Ucgfea, ISNULL(p.Volume, '') AS Volume,
    ISNULL(p.[Top], '') AS [Top], ISNULL(p.Weight, 0) AS Weight,
    p.HasAnalogue, p.HasComponent, p.HasImage, ISNULL(p.Image, '') AS Image, p.MeasureUnitID AS MeasureUnitId,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'uk' AND s.ForVatProducts = 0 ORDER BY pa.ID), 0) AS AvailableQtyUk,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'uk' AND s.ForVatProducts = 1 ORDER BY pa.ID), 0) AS AvailableQtyUkVat,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'pl' AND s.ForVatProducts = 0 ORDER BY pa.ID), 0) AS AvailableQtyPl,
    ISNULL((SELECT TOP (1) CASE WHEN pa.Amount > 0 THEN pa.Amount ELSE 0 END FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.StorageID = rc.StorageId AND pa.Deleted = 0 AND s.ForDefective = 0 AND s.ForEcommerce = 1 AND s.Locale = 'pl' AND s.ForVatProducts = 1 ORDER BY pa.ID), 0) AS AvailableQtyPlVat,
    ISNULL((SELECT SUM(pa.Amount) FROM ProductAvailability pa INNER JOIN Storage s ON s.ID = pa.StorageID WHERE pa.ProductID = p.ID AND pa.Deleted = 0 AND s.ForDefective = 0), 0) AS AvailableQty,
    p.IsForWeb, p.IsForSale, p.IsForZeroSale,
    CAST(CASE WHEN rc.StorageId IS NULL THEN 0 ELSE 1 END AS bit) AS HasRetailConfiguration,
    ISNULL(ps.ID, 0) AS SlugId, ISNULL(ps.NetUID, '00000000-0000-0000-0000-000000000000') AS SlugNetUid,
    ISNULL(ps.Url, '') AS SlugUrl, ISNULL(ps.Locale, '') AS SlugLocale,
    ISNULL(ROUND(
        pp.Price + (pp.Price * COALESCE(
            charge.CalculatedExtraCharge, pricing.CalculatedExtraCharge, 0) / 100.0)
    , 2), 0) AS RetailPrice,
    ISNULL(ROUND(
        pp.Price + (pp.Price * COALESCE(
            charge.CalculatedExtraCharge, pricing.CalculatedExtraCharge, 0) / 100.0)
    , 2), 0) AS RetailPriceVat,
    'EUR' AS RetailCurrencyCode, p.Updated
FROM Product p
INNER JOIN ChangedProductIds c ON c.ID = p.ID
OUTER APPLY (
    SELECT TOP (1) ps.ID, ps.NetUID, ps.Url, ps.Locale
    FROM ProductSlug ps
    WHERE ps.ProductID = p.ID
      AND ps.Locale = 'uk'
      AND ps.Deleted = 0
    ORDER BY ps.Updated DESC, ps.ID DESC
) ps
LEFT JOIN RetailConfiguration rc ON 1 = 1
OUTER APPLY (
    SELECT TOP (1) ppg.ProductGroupID
    FROM ProductProductGroup ppg
    WHERE ppg.ProductID = p.ID
      AND ppg.Deleted = 0
) pg
OUTER APPLY (
    SELECT TOP (1) ppgd.CalculatedExtraCharge
    FROM PricingProductGroupDiscount ppgd
    WHERE ppgd.PricingID = rc.PricingId
      AND ppgd.ProductGroupID = pg.ProductGroupID
      AND ppgd.Deleted = 0
) charge
LEFT JOIN BasePricingIds bpi ON bpi.OriginalPricingId = rc.PricingId
OUTER APPLY (
    SELECT TOP (1) pp.Price
    FROM ProductPricing pp
    WHERE pp.ProductID = p.ID
      AND pp.PricingID = bpi.BasePricingId
      AND pp.Deleted = 0
    ORDER BY pp.Updated DESC, pp.ID DESC
) pp
LEFT JOIN Pricing pricing ON pricing.ID = rc.PricingId AND pricing.Deleted = 0
WHERE p.Deleted = 0
ORDER BY p.ID";

    public async Task<List<ProductSyncData>> GetProductsByIdsAsync(IReadOnlyCollection<long> ids) {
        if (ids.Count == 0) return new List<ProductSyncData>();

        using IDbConnection connection = connectionFactory();
        connection.Open();

        IEnumerable<ProductSyncData> products = await connection.QueryAsync<ProductSyncData>(
            ProductsByIdsSql,
            new { IdsJson = new DbString { Value = SerializeIds(ids), Length = -1 } },
            commandTimeout: 120);
        return products.AsList();
    }

    public async Task<List<long>> GetDeletedProductIdsAsync(DateTime since) {
        using IDbConnection connection = connectionFactory();
        connection.Open();

        const string sql = @"
SELECT p.ID
FROM Product p
WHERE p.Deleted = 1 AND p.Updated > @Since";

        IEnumerable<long> ids = await connection.QueryAsync<long>(sql, new { Since = since });
        return ids.AsList();
    }

    internal const string OriginalNumbersByProductIdsSql = @"
SELECT
    pon.ProductID,
    on_.Number
FROM (SELECT DISTINCT CAST([value] AS bigint) AS ID FROM OPENJSON(@IdsJson)) ids
INNER JOIN ProductOriginalNumber pon ON pon.ProductID = ids.ID AND pon.Deleted = 0
INNER JOIN OriginalNumber on_ ON on_.ID = pon.OriginalNumberID
ORDER BY pon.ProductID, pon.ID";

    public async Task<Dictionary<long, List<string>>> GetOriginalNumbersForProductsAsync(IEnumerable<long> productIds) {
        string idsJson = SerializeIds(productIds);
        Dictionary<long, List<string>> result = new Dictionary<long, List<string>>();
        if (idsJson.Length == 2) return result;

        using IDbConnection connection = connectionFactory();
        connection.Open();

        IEnumerable<(long ProductId, string Number)> rows = await connection.QueryAsync<(long ProductId, string Number)>(
            OriginalNumbersByProductIdsSql,
            new { IdsJson = new DbString { Value = idsJson, Length = -1 } },
            commandTimeout: 120);

        foreach ((long productId, string number) in rows) {
            AppendOriginalNumber(result, productId, number);
        }

        return result;
    }

    internal static void AppendOriginalNumber(
        Dictionary<long, List<string>> numbersByProduct,
        long productId,
        string? number) {
        if (!numbersByProduct.TryGetValue(productId, out List<string>? list)) {
            list = [];
            numbersByProduct[productId] = list;
        }

        if (!string.IsNullOrWhiteSpace(number)
            && !list.Contains(number, StringComparer.OrdinalIgnoreCase)) {
            list.Add(number);
        }
    }
}

public sealed class ProductSyncData {
    public long Id { get; set; }
    public Guid NetUid { get; set; }
    public string VendorCode { get; set; } = string.Empty;
    public string SearchVendorCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NameUA { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DescriptionUA { get; set; } = string.Empty;
    public string MainOriginalNumber { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public string Synonyms { get; set; } = string.Empty;
    public string SearchName { get; set; } = string.Empty;
    public string SearchNameUA { get; set; } = string.Empty;
    public string SearchDescription { get; set; } = string.Empty;
    public string SearchDescriptionUA { get; set; } = string.Empty;
    public string SearchSize { get; set; } = string.Empty;

    // Product details
    public string PackingStandard { get; set; } = string.Empty;
    public string OrderStandard { get; set; } = string.Empty;
    public string Ucgfea { get; set; } = string.Empty;
    public string Volume { get; set; } = string.Empty;
    public string Top { get; set; } = string.Empty;
    public double Weight { get; set; }
    public bool HasAnalogue { get; set; }
    public bool HasComponent { get; set; }
    public bool HasImage { get; set; }
    public string Image { get; set; } = string.Empty;
    public long MeasureUnitId { get; set; }

    // Availability
    public double AvailableQtyUk { get; set; }
    public double AvailableQtyUkVat { get; set; }
    public double AvailableQtyPl { get; set; }
    public double AvailableQtyPlVat { get; set; }
    public double AvailableQty { get; set; }

    // Flags
    public bool IsForWeb { get; set; }
    public bool IsForSale { get; set; }
    public bool IsForZeroSale { get; set; }
    public bool HasRetailConfiguration { get; set; }

    // Slug
    public long SlugId { get; set; }
    public Guid SlugNetUid { get; set; }
    public string SlugUrl { get; set; } = string.Empty;
    public string SlugLocale { get; set; } = string.Empty;

    // Retail pricing
    public decimal RetailPrice { get; set; }
    public decimal RetailPriceVat { get; set; }
    public string RetailCurrencyCode { get; set; } = "EUR";

    public DateTime Updated { get; set; }
}
