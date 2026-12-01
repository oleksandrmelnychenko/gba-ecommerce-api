using System.Collections.Generic;
using System.Threading.Tasks;
using GBA.Domain.Entities.Products;

namespace GBA.Services.Services.Products.Contracts;

public interface ICarBrandService {
    Task<IEnumerable<CarBrand>> GetAllCarBrands();
}