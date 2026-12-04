using Phronesis.Application.Identity;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

/// <summary>The licence a new resource starts with (D-026): staff make it for Phronesis; a teacher's work stays theirs, licensed to Phronesis.</summary>
internal static class AuthorLicence
{
    public static async Task<Result<ResourceLicence>> ForAsync(ContentAccess access, IIdentityRepository identity, CancellationToken ct)
    {
        if (access.IsStaff)
        {
            return ResourceLicence.Create(LicenceType.PhronesisOriginal, "Phronesis", null, null);
        }

        var author = await identity.FindUserAsync(access.UserId, ct);
        return ResourceLicence.Create(LicenceType.ContributorLicence, author?.DisplayName, "Phronesis teacher agreement", null);
    }
}
