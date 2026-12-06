using System.Threading.Tasks;
using GBA.Domain.IdentityEntities;

namespace GBA.Services.Services.UserManagement.Contracts;

public interface IStaleClientIdentityService {
    bool IsStale(UserIdentity user);

    Task<bool> TryRemove(UserIdentity user);
}
