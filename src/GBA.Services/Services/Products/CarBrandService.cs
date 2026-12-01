using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Products;
using GBA.Domain.Repositories.Products.Contracts;
using GBA.Services.Services.Products.Contracts;

namespace GBA.Services.Services.Products;

public sealed class CarBrandService : ICarBrandService {
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IProductRepositoriesFactory _productRepositoriesFactory;

    public CarBrandService(
        IDbConnectionFactory connectionFactory,
        IProductRepositoriesFactory productRepositoriesFactory) {
        _connectionFactory = connectionFactory;
        _productRepositoriesFactory = productRepositoriesFactory;
    }

    public Task<IEnumerable<CarBrand>> GetAllCarBrands() {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
        return Task.FromResult(
            _productRepositoriesFactory
                .NewCarBrandRepository(connection)
                .GetAllCarBrands()
        );
    }
}
