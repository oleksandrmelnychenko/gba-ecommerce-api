using System.Threading.Tasks;
using GBA.Domain.EntityHelpers;
using GBA.Domain.Repositories.Identities.Contracts;
using GBA.Services.Services.UserManagement.Contracts;

namespace GBA.Services.Services.UserManagement;

public sealed class EmailAvailabilityService : IEmailAvailabilityService {
    private readonly IIdentityRepositoriesFactory _identityRepositoriesFactory;

    private readonly IStaleClientIdentityService _staleClientIdentityService;

    public EmailAvailabilityService(
        IIdentityRepositoriesFactory identityRepositoriesFactory,
        IStaleClientIdentityService staleClientIdentityService) {
        _identityRepositoriesFactory = identityRepositoriesFactory;
        _staleClientIdentityService = staleClientIdentityService;
    }

    public async Task<IdentityResponse> IsEmailAvailableAsync(string email) {
        IIdentityRepository identityRepository = _identityRepositoriesFactory.NewIdentityRepository();
        IdentityResponse response = await identityRepository.IsEmailAvailableAsync(email);
        if (response.Succeeded) return response;

        return _staleClientIdentityService.IsStale(await identityRepository.FindByEmail(email))
            ? new IdentityResponse { Succeeded = true }
            : response;
    }
}
