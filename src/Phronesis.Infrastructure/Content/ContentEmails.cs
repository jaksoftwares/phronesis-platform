using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;

namespace Phronesis.Infrastructure.Content;

/// <summary>Resource emails from the Razor templates; the button opens the resource in the Staff Console or the Teacher Arena.</summary>
internal sealed class RazorContentEmails(IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web) : IContentEmails
{
    public async Task SendResourceUpdateAsync(
        EmailAddress to, string subject, string message, string? note, Guid resourceId, bool forStaff, CancellationToken cancellationToken)
    {
        var link = forStaff ? $"{web.Value.BaseUrl}/staff/content/{resourceId}" : $"{web.Value.BaseUrl}/teach/resources/{resourceId}";
        await sender.SendAsync(await renderer.RenderAsync<ResourceUpdateTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(ResourceUpdateTemplate.Name)] = to.DisplayName,
            [nameof(ResourceUpdateTemplate.Title)] = subject,
            [nameof(ResourceUpdateTemplate.Message)] = message,
            [nameof(ResourceUpdateTemplate.Note)] = note,
            [nameof(ResourceUpdateTemplate.Link)] = link,
        }), cancellationToken);
    }
}
