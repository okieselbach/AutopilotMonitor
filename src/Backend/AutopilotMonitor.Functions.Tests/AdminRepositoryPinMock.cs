using System.Threading.Tasks;
using AutopilotMonitor.Shared.DataAccess;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The member pin (D-456) on a mocked <see cref="IAdminRepository"/>, the way the table repository does it:
/// the row <see cref="IAdminRepository.GetTenantMemberAsync"/> returns gets the caller's object id when it has
/// none, and the stored row comes back. Without this a loose mock answers the pin with null, which the
/// service correctly reads as "the row is gone".
/// </summary>
internal static class AdminRepositoryPinMock
{
    public static Mock<IAdminRepository> PinsMembersLikeStorage(this Mock<IAdminRepository> repo)
    {
        repo.Setup(r => r.TryPinTenantMemberObjectIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns<string, string, string>(async (tenantId, upn, objectId) =>
            {
                var member = await repo.Object.GetTenantMemberAsync(tenantId, upn);
                if (member != null && string.IsNullOrEmpty(member.ObjectId))
                    member.ObjectId = objectId.ToLowerInvariant();
                return member;
            });
        return repo;
    }
}
