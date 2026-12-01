using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.People;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.People;

internal sealed class EfGuardianLinkRepository(PhronesisDbContext db) : IGuardianLinkRepository
{
    public Task<LearnerProfile?> FindLearnerAsync(Guid learnerId, CancellationToken cancellationToken) =>
        db.Set<LearnerProfile>().SingleOrDefaultAsync(l => l.Id == learnerId, cancellationToken);

    public Task<GuardianLink?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<GuardianLink>().SingleOrDefaultAsync(l => l.Id == id, cancellationToken);

    public Task<GuardianLink?> FindByTokenAsync(string tokenHash, CancellationToken cancellationToken) =>
        db.Set<GuardianLink>().SingleOrDefaultAsync(l => l.TokenHash == tokenHash, cancellationToken);

    public async Task<IReadOnlyList<GuardianLink>> ActiveForLearnerAsync(Guid learnerId, CancellationToken cancellationToken) =>
        await db.Set<GuardianLink>().Where(l => l.LearnerId == learnerId && l.Status == LinkStatus.Active).ToListAsync(cancellationToken);

    public Task<bool> ActiveLinkExistsAsync(Guid learnerId, Guid guardianUserId, CancellationToken cancellationToken) =>
        db.Set<GuardianLink>().AnyAsync(l => l.LearnerId == learnerId && l.GuardianUserId == guardianUserId && l.Status == LinkStatus.Active, cancellationToken);

    public Task<int> PendingSentByGuardianAsync(Guid guardianUserId, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.Set<GuardianLink>().CountAsync(
            l => l.GuardianUserId == guardianUserId && l.Initiator == LinkInitiator.Guardian && l.Status == LinkStatus.Invited && l.ExpiresAt > at, cancellationToken);

    public Task<int> PendingSentByLearnerAsync(Guid learnerId, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.Set<GuardianLink>().CountAsync(
            l => l.LearnerId == learnerId && l.Initiator == LinkInitiator.Learner && l.Status == LinkStatus.Invited && l.ExpiresAt > at, cancellationToken);

    public void Add(GuardianLink link) => db.Add(link);
}

internal sealed class EfGuardianLinkDirectory(PhronesisDbContext db) : IGuardianLinkDirectory
{
    public async Task<IReadOnlyList<LinkedLearnerItem>> LearnersOfAsync(Guid guardianUserId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var rows = await Visible(at).Where(l => l.GuardianUserId == guardianUserId)
            .Select(l => new
            {
                Link = l,
                Learner = db.Set<LearnerProfile>().Where(p => p.Id == l.LearnerId).Select(p => new { p.UserId, p.AdmissionNumber, p.Grade, p.DateOfBirth }).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        var userIds = rows.Where(r => r.Learner != null).Select(r => r.Learner!.UserId).ToList();
        var names = await db.Set<User>().AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        var today = KenyaTime.Today(at);

        return rows
            .OrderBy(r => r.Link.Status == LinkStatus.Active ? 0 : 1).ThenByDescending(r => r.Link.InvitedAt)
            .Select(r => new LinkedLearnerItem(
                r.Link.Id, r.Link.Status, r.Link.Status == LinkStatus.Invited ? r.Link.InvitedEmail : null, r.Link.Status == LinkStatus.Invited ? r.Link.ExpiresAt : null,
                r.Link.LearnerId, r.Learner is null ? null : names.GetValueOrDefault(r.Learner.UserId), r.Learner?.AdmissionNumber, r.Learner?.Grade,
                r.Learner is null ? null : Age(r.Learner.DateOfBirth, today) < 18,
                r.Link.Relationship, r.Link.IsPrimaryPayer, r.Link.Visibility))
            .ToList();
    }

    public async Task<IReadOnlyList<LinkedGuardianItem>> GuardiansOfAsync(Guid learnerId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var rows = await Visible(at).Where(l => l.LearnerId == learnerId)
            .Select(l => new { Link = l, Guardian = db.Set<User>().Where(u => u.Id == l.GuardianUserId).Select(u => new { u.DisplayName, u.Email }).FirstOrDefault() })
            .ToListAsync(cancellationToken);

        return rows
            .OrderBy(r => r.Link.Status == LinkStatus.Active ? 0 : 1).ThenByDescending(r => r.Link.InvitedAt)
            .Select(r => new LinkedGuardianItem(
                r.Link.Id, r.Link.Status, r.Link.Status == LinkStatus.Invited ? r.Link.InvitedEmail : null, r.Link.Status == LinkStatus.Invited ? r.Link.ExpiresAt : null,
                r.Guardian?.DisplayName, r.Guardian?.Email, r.Link.Relationship, r.Link.IsPrimaryPayer, r.Link.Visibility, r.Link.ConsentGivenAt))
            .ToList();
    }

    /// <summary>Active links and invitations still open; ended links and expired invitations are left out.</summary>
    private IQueryable<GuardianLink> Visible(DateTimeOffset at) =>
        db.Set<GuardianLink>().AsNoTracking().Where(l => l.Status == LinkStatus.Active || (l.Status == LinkStatus.Invited && l.ExpiresAt > at));

    private static int Age(DateOnly born, DateOnly today)
    {
        var age = today.Year - born.Year;
        return born.AddYears(age) > today ? age - 1 : age;
    }
}

internal sealed class RazorLinkEmails(IEmailRenderer renderer, IEmailSender sender) : ILinkEmails
{
    public async Task SendInvitationAsync(EmailRecipient to, string inviterName, LinkInitiator initiator, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        var subject = initiator == LinkInitiator.Guardian
            ? $"{inviterName} wants to link to your Phronesis account"
            : $"{inviterName} has asked you to be their parent or guardian on Phronesis";
        await sender.SendAsync(await renderer.RenderAsync<LinkInvitationTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(LinkInvitationTemplate.Title)] = subject,
            [nameof(LinkInvitationTemplate.InviterName)] = inviterName,
            [nameof(LinkInvitationTemplate.FromGuardian)] = initiator == LinkInitiator.Guardian,
            [nameof(LinkInvitationTemplate.Until)] = PasswordEmails.InNairobi(expiresAt),
            [nameof(LinkInvitationTemplate.Link)] = link.ToString(),
        }), cancellationToken);
    }

    public async Task SendNoticeAsync(EmailRecipient to, string subject, string message, Uri accountLink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountLink);
        await sender.SendAsync(await renderer.RenderAsync<LinkNoticeTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(LinkNoticeTemplate.Name)] = to.DisplayName,
            [nameof(LinkNoticeTemplate.Title)] = subject,
            [nameof(LinkNoticeTemplate.Message)] = message,
            [nameof(LinkNoticeTemplate.Link)] = accountLink.ToString(),
        }), cancellationToken);
    }
}

internal sealed class PeopleLinks(IOptions<WebOptions> options) : IPeopleLinks
{
    public Uri AcceptLink(string token) => new($"{options.Value.BaseUrl}/accept-link?token={Uri.EscapeDataString(token)}");

    public Uri ManageLinks(LinkInitiator side) =>
        new(side == LinkInitiator.Guardian ? $"{options.Value.BaseUrl}/family" : $"{options.Value.BaseUrl}/account/guardians");
}
