using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Classes;
using Phronesis.Application.Notifications;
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
        await sender.SendAsync(await renderer.RenderAsync<ClassNoticeTemplate>(to, notice.Text.Title, new Dictionary<string, object?>
        {
            [nameof(ClassNoticeTemplate.Name)] = to.DisplayName,
            [nameof(ClassNoticeTemplate.Title)] = notice.Text.Title,
            [nameof(ClassNoticeTemplate.Message)] = notice.Text.Email,
            [nameof(ClassNoticeTemplate.After)] = notice.After,
            [nameof(ClassNoticeTemplate.NoteIntro)] = notice.NoteIntro,
            [nameof(ClassNoticeTemplate.Note)] = notice.Note,
            [nameof(ClassNoticeTemplate.Button)] = notice.Button,
            [nameof(ClassNoticeTemplate.Link)] = web.Value.BaseUrl + notice.Path,
        }), cancellationToken);
    }
}
