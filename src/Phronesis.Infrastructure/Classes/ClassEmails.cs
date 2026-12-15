using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Classes;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;

namespace Phronesis.Infrastructure.Classes;

/// <summary>Class emails from the Razor template; the button opens the class in the learner's, guardian's or teacher's area.</summary>
internal sealed class RazorClassEmails(IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web) : IClassEmails
{
    public async Task SendAsync(EmailAddress to, ClassNotice notice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(notice);
        var path = notice.Page switch
        {
            ClassPageFor.Learner => $"/learn/classes/bookings/{notice.PageId}",
            ClassPageFor.Guardian => $"/family/classes/bookings/{notice.PageId}",
            ClassPageFor.Teacher => $"/teach/classes/bookings/{notice.PageId}",
            ClassPageFor.StaffIncident => $"/staff/classes/incidents/{notice.PageId}",
            ClassPageFor.TeacherEarnings => "/teach/earnings",
            _ => $"/teach/classes/sessions/{notice.PageId}",
        };
        await sender.SendAsync(await renderer.RenderAsync<ClassNoticeTemplate>(to, notice.Subject, new Dictionary<string, object?>
        {
            [nameof(ClassNoticeTemplate.Name)] = to.DisplayName,
            [nameof(ClassNoticeTemplate.Title)] = notice.Subject,
            [nameof(ClassNoticeTemplate.Message)] = notice.Message,
            [nameof(ClassNoticeTemplate.After)] = notice.After,
            [nameof(ClassNoticeTemplate.NoteIntro)] = notice.NoteIntro,
            [nameof(ClassNoticeTemplate.Note)] = notice.Note,
            [nameof(ClassNoticeTemplate.Button)] = notice.Button,
            [nameof(ClassNoticeTemplate.Link)] = web.Value.BaseUrl + path,
        }), cancellationToken);
    }
}
