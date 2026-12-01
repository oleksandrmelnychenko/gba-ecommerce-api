using System;

namespace GBA.Domain.EntityHelpers.ProductAvailabilityModels;

public sealed class ProductStockBusyException : InvalidOperationException {
    public ProductStockBusyException(int sqlErrorNumber)
        : base($"Product stock rows stayed locked by another transaction (SQL error {sqlErrorNumber}).") {
        SqlErrorNumber = sqlErrorNumber;
    }

    public int SqlErrorNumber { get; }
}
