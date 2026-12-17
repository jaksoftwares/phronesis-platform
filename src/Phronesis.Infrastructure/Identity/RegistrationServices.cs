using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Compliance;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Persistence;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Identity;

/// <summary>Where the web app lives (<c>Web:BaseUrl</c>), for links in emails.</summary>
public sealed class WebOptions : IValidatableObject
{
    public const string Section = "Web";

    [Required]
    public string BaseUrl { get; init; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" || BaseUrl.EndsWith('/'))
        {
            yield return new ValidationResult("Web:BaseUrl must be the web app's origin, e.g. https://phronesishomeschool.com (no path or trailing slash).");
        }
    }
}

internal sealed class WebLinks(IOptions<WebOptions> options) : IWebLinks, Application.Staff.IStaffLinks
{
    public Uri AcceptInvitation(string token) => new($"{options.Value.BaseUrl}/accept-invitation?token={Uri.EscapeDataString(token)}");

    public Uri VerifyEmail(string token) => new($"{options.Value.BaseUrl}/verify-email?token={Uri.EscapeDataString(token)}");

    public Uri ResetPassword(string token) => new($"{options.Value.BaseUrl}/reset-password?token={Uri.EscapeDataString(token)}");

    public Uri ForgotPassword() => new($"{options.Value.BaseUrl}/forgot-password");

    public Uri SignIn() => new($"{options.Value.BaseUrl}/login");

    public Uri ConfirmEmailChange(string token) => new($"{options.Value.BaseUrl}/confirm-email?token={Uri.EscapeDataString(token)}");

    public Uri UndoEmailChange(string token) => new($"{options.Value.BaseUrl}/undo-email-change?token={Uri.EscapeDataString(token)}");
}

internal sealed class RazorIdentityEmails(IEmailRenderer renderer, IEmailSender sender) : IIdentityEmails
{
    public async Task SendVerificationAsync(EmailRecipient to, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<VerifyEmailTemplate>(to, "Confirm your email address", new Dictionary<string, object?>
        {
            [nameof(VerifyEmailTemplate.Name)] = to.DisplayName,
            [nameof(VerifyEmailTemplate.Link)] = link.ToString(),
        }), cancellationToken);

    public async Task SendSignUpAttemptAsync(EmailRecipient to, Uri signInLink, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<SignUpAttemptTemplate>(to, "Someone tried to sign up with your email address", new Dictionary<string, object?>
        {
            [nameof(SignUpAttemptTemplate.Name)] = to.DisplayName,
            [nameof(SignUpAttemptTemplate.Link)] = signInLink.ToString(),
        }), cancellationToken);

    public async Task SendPasswordResetAsync(EmailRecipient to, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<ResetPasswordTemplate>(to, "Reset your password", new Dictionary<string, object?>
        {
            [nameof(ResetPasswordTemplate.Name)] = to.DisplayName,
            [nameof(ResetPasswordTemplate.Link)] = link.ToString(),
        }), cancellationToken);

    public async Task SendEmailChangeConfirmationAsync(EmailRecipient to, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<ConfirmEmailChangeTemplate>(to, "Confirm your new email address", new Dictionary<string, object?>
        {
            [nameof(ConfirmEmailChangeTemplate.Name)] = to.DisplayName,
            [nameof(ConfirmEmailChangeTemplate.Email)] = to.Address,
            [nameof(ConfirmEmailChangeTemplate.Link)] = link.ToString(),
        }), cancellationToken);

    public async Task SendEmailChangedAsync(EmailRecipient to, string newEmail, DateTimeOffset changedAt, Uri undoLink, DateTimeOffset undoExpiresAt, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<EmailChangedTemplate>(to, "Your email address was changed", new Dictionary<string, object?>
        {
            [nameof(EmailChangedTemplate.Name)] = to.DisplayName,
            [nameof(EmailChangedTemplate.NewEmail)] = newEmail,
            [nameof(EmailChangedTemplate.When)] = PasswordEmails.InNairobi(changedAt),
            [nameof(EmailChangedTemplate.Until)] = PasswordEmails.InNairobi(undoExpiresAt),
            [nameof(EmailChangedTemplate.Link)] = undoLink.ToString(),
        }), cancellationToken);

    public async Task SendEmailInUseAsync(EmailRecipient to, Uri signInLink, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<EmailInUseTemplate>(to, "Someone tried to use your email address", new Dictionary<string, object?>
        {
            [nameof(EmailInUseTemplate.Name)] = to.DisplayName,
            [nameof(EmailInUseTemplate.Link)] = signInLink.ToString(),
        }), cancellationToken);

    public async Task SendSecurityAlertAsync(EmailRecipient to, string subject, string message, Uri resetLink, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<SecurityAlertTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(SecurityAlertTemplate.Name)] = to.DisplayName,
            [nameof(SecurityAlertTemplate.Title)] = subject,
            [nameof(SecurityAlertTemplate.Message)] = message,
            [nameof(SecurityAlertTemplate.Link)] = resetLink.ToString(),
        }), cancellationToken);

    public async Task SendPasswordChangedAsync(EmailRecipient to, DateTimeOffset changedAt, Uri resetLink, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<PasswordChangedTemplate>(to, "Your password was changed", new Dictionary<string, object?>
        {
            [nameof(PasswordChangedTemplate.Name)] = to.DisplayName,
            [nameof(PasswordChangedTemplate.When)] = PasswordEmails.InNairobi(changedAt),
            [nameof(PasswordChangedTemplate.Link)] = resetLink.ToString(),
        }), cancellationToken);
}

internal static class PasswordEmails
{
    /// <summary>Times in emails are East Africa Time, the platform's only time zone.</summary>
    public static string InNairobi(DateTimeOffset at) =>
        at.ToOffset(TimeSpan.FromHours(3)).ToString("ddd d MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture).Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal) + " EAT";
}

internal sealed class EfVerificationTokenRepository(PhronesisDbContext db) : IVerificationTokenRepository
{
    public Task<VerificationToken?> FindAsync(string tokenHash, TokenPurpose purpose, CancellationToken cancellationToken) =>
        db.Set<VerificationToken>().SingleOrDefaultAsync(t => t.TokenHash == tokenHash && t.Purpose == purpose, cancellationToken);

    public async Task<IReadOnlyList<VerificationToken>> UsableForAsync(Guid userId, TokenPurpose purpose, DateTimeOffset at, CancellationToken cancellationToken) =>
        await db.Set<VerificationToken>()
            .Where(t => t.UserId == userId && t.Purpose == purpose && t.ConsumedAt == null && t.ExpiresAt > at)
            .ToListAsync(cancellationToken);

    public async Task<DateTimeOffset?> LastIssuedAtAsync(Guid userId, TokenPurpose purpose, CancellationToken cancellationToken) =>
        await db.Set<VerificationToken>().Where(t => t.UserId == userId && t.Purpose == purpose)
            .MaxAsync(t => (DateTimeOffset?)t.IssuedAt, cancellationToken);

    public void Add(VerificationToken token) => db.Add(token);
}

internal sealed class EfRoleGranter(PhronesisDbContext db) : IRoleGranter
{
    public async Task GrantAsync(Guid userId, RoleDefinition role, Guid? grantedBy, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        var stored = await db.Set<Role>().SingleOrDefaultAsync(r => r.Key == role.Key, cancellationToken)
            ?? throw new InvalidOperationException($"Role '{role.Key}' is not seeded. Run the seed command.");
        db.Add(RoleAssignment.Create(userId, stored, grantedBy, at));
    }
}

internal sealed class EfLegalDocumentRepository(PhronesisDbContext db) : ILegalDocumentRepository
{
    public Task<LegalDocument?> CurrentAsync(LegalDocumentKind kind, CancellationToken cancellationToken) =>
        db.Set<LegalDocument>().Where(d => d.Kind == kind).OrderByDescending(d => d.Version).FirstOrDefaultAsync(cancellationToken);

    public Task<LegalDocument?> FindAsync(LegalDocumentKind kind, int version, CancellationToken cancellationToken) =>
        db.Set<LegalDocument>().AsNoTracking().SingleOrDefaultAsync(d => d.Kind == kind && d.Version == version, cancellationToken);

    public async Task<IReadOnlyList<AcceptanceRecord>> AcceptancesForAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Set<AgreementAcceptance>().AsNoTracking()
            .Where(a => a.UserId == userId)
            .Join(db.Set<LegalDocument>(), a => a.LegalDocumentId, d => d.Id, (a, d) => new AcceptanceRecord(a.Kind, a.Version, d.Title, a.AcceptedAt))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<LegalDocument>> CurrentOfEachKindAsync(CancellationToken cancellationToken)
    {
        var latest = await db.Set<LegalDocument>().GroupBy(d => d.Kind)
            .Select(g => new { Kind = g.Key, Version = g.Max(d => d.Version) })
            .ToListAsync(cancellationToken);
        var result = new List<LegalDocument>();
        foreach (var l in latest)
        {
            result.Add(await db.Set<LegalDocument>().SingleAsync(d => d.Kind == l.Kind && d.Version == l.Version, cancellationToken));
        }

        return result;
    }

    public async Task<IReadOnlyList<LegalDocumentSummary>> CurrentSummariesAsync(CancellationToken cancellationToken) =>
        (await db.Set<LegalDocument>()
            .Where(d => !db.Set<LegalDocument>().Any(later => later.Kind == d.Kind && later.Version > d.Version))
            .Select(d => new LegalDocumentSummary(d.Kind, d.Version, d.Title, d.ChangeSummary, d.PublishedAt))
            .ToListAsync(cancellationToken))
            .OrderBy(d => d.Kind).ToList();

    public async Task<IReadOnlyList<LegalDocument>> ListAsync(CancellationToken cancellationToken) =>
        await db.Set<LegalDocument>().AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlySet<Guid>> AcceptedDocumentIdsAsync(Guid userId, CancellationToken cancellationToken) =>
        (await db.Set<AgreementAcceptance>().Where(a => a.UserId == userId).Select(a => a.LegalDocumentId).ToListAsync(cancellationToken))
            .ToHashSet();

    public void Add(LegalDocument document) => db.Add(document);

    public void Add(AgreementAcceptance acceptance) => db.Add(acceptance);
}
