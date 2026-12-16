using System.Collections.Frozen;
using System.Reflection;
using System.Text.RegularExpressions;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Notifications;

/// <summary>A word in curly brackets that is filled in when a notice is sent.</summary>
/// <param name="Sample">What previews show in its place.</param>
public sealed record NoticePlaceholder(string Name, string Description, string Sample);

/// <summary>
/// One notice the platform sends: its built-in wording and what may be filled into it. Staff can replace the wording
/// (P10.1), using only the placeholders the built-in wording uses, because those are the values the sender supplies.
/// </summary>
/// <param name="Code">The event in the notification matrix, with a variant when one event says different things.</param>
/// <param name="Recipient">Who gets it.</param>
/// <param name="Name">When it is sent, as the editor lists it.</param>
public sealed partial record NoticeTemplate(string Code, NotificationTopic Topic, string Recipient, string Name, NoticeWords BuiltIn)
{
    /// <summary>The names that may be used, in the order the built-in wording first uses them.</summary>
    public IReadOnlyList<string> Placeholders { get; } = NamesIn(BuiltIn);

    public static IReadOnlyList<string> NamesIn(NoticeWords words)
    {
        ArgumentNullException.ThrowIfNull(words);
        return NamesIn(words.Title).Concat(NamesIn(words.Message)).Concat(NamesIn(words.Email)).Distinct(StringComparer.Ordinal).ToList();
    }

    public static IEnumerable<string> NamesIn(string? text) => Placeholder().Matches(text ?? string.Empty).Select(m => m.Groups[1].Value);

    /// <summary>Fills in one pass, so a value that itself contains curly brackets is never filled again.</summary>
    internal static string Fill(string text, IReadOnlyDictionary<string, string> values) =>
        Placeholder().Replace(text, m => values[m.Groups[1].Value]);

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Placeholder();
}

/// <summary>What may be filled into notices.</summary>
public static class NoticePlaceholders
{
    public static readonly IReadOnlyList<NoticePlaceholder> All =
    [
        new("activity", "What the person can or can't do", "book live classes"),
        new("amount", "The amount of money", "KES 1,500"),
        new("balance", "What is still to pay", "KES 500"),
        new("booked", "How many learners are booked in", "3 learners are"),
        new("by", "Who did it", "Mr Otieno"),
        new("category", "What the request is about", "Payment"),
        new("class", "The class's title", "Fractions made easy"),
        new("code", "The M-PESA code", "SFT4XK2P9L"),
        new("day", "The day and time, without the time zone", "Tuesday 16 December at 16:00"),
        new("days", "A number of days", "7"),
        new("due", "When it was or is due", "16 Dec 2026, 4:00 pm EAT"),
        new("export", "The report and its dates", "Classes report, 1 Dec 2026 to 31 Dec 2026"),
        new("from", "The old time", "Tuesday 16 December at 16:00 (Nairobi time)"),
        new("learner", "The learner's name", "Amina Hassan"),
        new("paper", "The exam paper's title", "Grade 7 Mathematics, Term 1"),
        new("papers", "The exam papers bought", "Grade 7 Mathematics, Term 1; Grade 7 English, Term 1"),
        new("payer", "Who paid", "Brian Kamau"),
        new("person", "The other person's name", "Brian Kamau"),
        new("plan", "The plan's name", "Termly"),
        new("priority", "How urgent the request is", "high"),
        new("reference", "The reference number", "PHX-10023"),
        new("report", "What was reported", "missed class"),
        new("reporter", "Who reported it and their part in the class", "Brian Kamau, for the learner,"),
        new("resource", "The resource's title", "Photosynthesis notes"),
        new("subject", "The subject line the person wrote", "I can't open my paper"),
        new("teacher", "The teacher's name", "Mr Otieno"),
        new("time", "The day and time", "Wed 17 Dec, 10:00 AM EAT"),
        new("to", "The new time", "Wednesday 17 December at 10:00 (Nairobi time)"),
        new("version", "The version number", "2"),
        new("when", "The day and time", "Tuesday 16 December at 16:00 (Nairobi time)"),
        new("whoIs", "“you are” or “Amina Hassan is”", "you are"),
        new("whose", "“your” or “Amina Hassan's”, inside a sentence", "your"),
        new("Whose", "“Your” or “Amina Hassan's”, to start a sentence", "Your"),
    ];

    public static readonly IReadOnlyDictionary<string, string> Samples = All.ToFrozenDictionary(p => p.Name, p => p.Sample, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, NoticePlaceholder> ByName = All.ToFrozenDictionary(p => p.Name, StringComparer.Ordinal);

    public static NoticePlaceholder? Find(string name) => ByName.GetValueOrDefault(name);
}

/// <summary>
/// Every notice with wording staff may edit. Sign-in, password and email-address emails, invitations with secret links
/// and the digest are left out on purpose: their wording is part of keeping accounts safe. Announcements are written
/// whole by staff, so they have no template.
/// </summary>
public static class NoticeTemplates
{
    private const string LearnerSide = "Learner, and the guardian who booked";
    private const string Teacher = "Teacher";
    private const string Checkers = "Staff who check payments";
    private const string Safeguarding = "Safeguarding staff";
    private const string Payer = "Payer";
    private const string Subscriber = "Plan holder, and the payer";
    private const string Applicant = "Applicant";
    private const string Authors = "Lead author and co-authors";
    private const string Requester = "Requester";
    private const string Agents = "Help desk";
    private const string Exporter = "Staff member who asked for it";
    private const string DataSubject = "The person who asked";

    // ---------------------------------------------------------------- classes

    public static readonly NoticeTemplate ClassRequested = Class("classes.booking_requested", Teacher, "One-to-one class requested",
        "Class request: {class}", "{learner} would like a one-to-one class, {class}, on {when}.");

    public static readonly NoticeTemplate ClassConfirmed = Class("classes.booking_confirmed", LearnerSide, "Class confirmed",
        "Class confirmed: {class}", "{Whose} place in {class} on {when} is confirmed.");

    public static readonly NoticeTemplate RequestLapsed = Class("classes.booking_cancelled.lapsed", LearnerSide, "Request lapsed",
        "Request lapsed: {class}", "{teacher} didn't confirm {whose} request for {class} on {when} in time, so it has lapsed.");

    public static readonly NoticeTemplate ClassNotHeld = Class("classes.booking_cancelled.not_held", LearnerSide, "Class not held by the teacher",
        "Class not held: {class}", "{Whose} class, {class}, on {when} is recorded as not held by the teacher.");

    public static readonly NoticeTemplate RequestDeclined = Class("classes.booking_cancelled.declined", LearnerSide, "Request declined",
        "Request declined: {class}", "{teacher} can't take {whose} class, {class}, on {when}.");

    public static readonly NoticeTemplate ClassCancelled = Class("classes.booking_cancelled", LearnerSide, "Class cancelled by the teacher or staff",
        "Class cancelled: {class}", "{Whose} class, {class}, on {when} has been cancelled by {by}.");

    public static readonly NoticeTemplate RequestLapsedForTeacher = Class("classes.booking_cancelled.teacher_lapsed", Teacher, "Request lapsed",
        "Request lapsed: {class}", "The request from {learner} for {class} on {when} lapsed because it wasn't confirmed in time.");

    public static readonly NoticeTemplate ClassCancelledByStaff = Class("classes.booking_cancelled.teacher_staff", Teacher, "Class cancelled by staff",
        "Class cancelled: {class}", "{by} cancelled {class} with {learner} on {when}.");

    public static readonly NoticeTemplate RequestWithdrawn = Class("classes.booking_cancelled.teacher_withdrawn", Teacher, "Request withdrawn",
        "Request withdrawn: {class}", "{learner} withdrew the request for {class} on {when}.");

    public static readonly NoticeTemplate ClassCancelledByLearner = Class("classes.booking_cancelled.teacher_learner", Teacher, "Class cancelled by the learner",
        "Class cancelled: {class}", "{learner} cancelled {class} on {when}.");

    public static readonly NoticeTemplate ClassMoved = Class("classes.booking_moved", LearnerSide, "One-to-one class moved",
        "Class moved: {class}", "{by} moved {whose} class, {class}, from {from} to {to}.");

    public static readonly NoticeTemplate ClassMovedForTeacher = Class("classes.booking_moved.teacher", Teacher, "One-to-one class moved",
        "Class moved: {class}", "{by} moved {class} with {learner} from {from} to {to}.");

    public static readonly NoticeTemplate SessionMoved = Class("classes.session_moved", LearnerSide, "Group session moved",
        "Class moved: {class}", "{by} moved the {class} session {whoIs} booked into from {from} to {to}.");

    public static readonly NoticeTemplate SessionMovedForTeacher = Class("classes.session_moved.teacher", Teacher, "Group session moved",
        "Session moved: {class}", "{by} moved your {class} session from {from} to {to}.");

    public static readonly NoticeTemplate SessionCancelled = Class("classes.session_cancelled", Teacher, "Group session cancelled",
        "Session cancelled: {class}", "{by} cancelled your {class} session on {when}.");

    public static readonly NoticeTemplate LinkReady = Class("classes.meet_link_set", LearnerSide, "Joining link ready",
        "Joining link ready: {class}", "The joining link for {whose} class, {class}, on {when} is ready.");

    public static readonly NoticeTemplate LinkChanged = Class("classes.meet_link_set.changed", LearnerSide, "Joining link changed",
        "Joining link changed: {class}", "The joining link for {whose} class, {class}, on {when} has changed.");

    public static readonly NoticeTemplate LinkReadyForTeacher = Class("classes.meet_link_set.teacher", Teacher, "Meet link added by staff",
        "Meet link added: {class}", "{by} added the Meet link for your {class} session on {when}.");

    public static readonly NoticeTemplate LinkChangedForTeacher = Class("classes.meet_link_set.teacher_changed", Teacher, "Meet link changed by staff",
        "Meet link changed: {class}", "{by} changed the Meet link for your {class} session on {when}.");

    public static readonly NoticeTemplate Reminder = Class("classes.reminder_due", LearnerSide, "Class reminder",
        "Reminder: {class}, {day}", "{Whose} class, {class} with {teacher}, starts on {when}.");

    public static readonly NoticeTemplate ReminderForTeacher = Class("classes.reminder_due.teacher", Teacher, "Class reminder",
        "Reminder: {class}, {day}", "{class} starts on {when}. {booked} booked in.");

    public static readonly NoticeTemplate ReminderNoLink = Class("classes.reminder_due.teacher_no_link", Teacher, "Class reminder, Meet link missing",
        "Add the Meet link: {class}, {day}", "{class} starts on {when} and has no Meet link yet. {booked} booked in and can't join until you add one.");

    public static readonly NoticeTemplate MarkedAbsent = Class("classes.attendance_marked.absent", LearnerSide, "Marked absent",
        "Marked absent: {class}", "{Whose} class, {class}, on {when} was marked as missed.");

    public static readonly NoticeTemplate AbsenceExcused = Class("classes.attendance_marked.excused", LearnerSide, "Absence excused",
        "Absence excused: {class}", "The teacher excused {whose} absence from {class} on {when}.");

    public static readonly NoticeTemplate Attended = Class("classes.attendance_marked", LearnerSide, "Attended: please rate",
        "How was it? {class}", "{Whose} class, {class}, on {when} is marked as attended.");

    public static readonly NoticeTemplate MissedClassReported = new("classes.incident_raised.missed_class", NotificationTopic.Safeguarding, Safeguarding, "Missed class reported",
        new("Missed class reported: {class}", "{reporter} reports that {teacher} didn't hold {class} on {when}."));

    public static readonly NoticeTemplate ConcernRaised = new("classes.incident_raised", NotificationTopic.Safeguarding, Safeguarding, "Class concern raised",
        new("Class concern raised: {class}", "{reporter} raised a concern about {class} with {teacher} on {when}."));

    public static readonly NoticeTemplate MissedClassUpheld = Class("classes.incident_resolved.missed_class", "Whoever reported it", "Missed class report upheld",
        "Your missed class report: {class}",
        "Thank you for reporting the missed class about {class}. We upheld it: the class is recorded as not held, and any session credits used for it have been returned.");

    public static readonly NoticeTemplate ConcernUpheld = Class("classes.incident_resolved.concern", "Whoever reported it", "Concern upheld",
        "Your concern report: {class}", "Thank you for reporting the concern about {class}. We looked into it and upheld it.");

    public static readonly NoticeTemplate ReportClosed = Class("classes.incident_resolved", "Whoever reported it", "Report closed without action",
        "Your {report} report: {class}", "Thank you for reporting the {report} about {class}. We looked into it and closed it without further action.");

    public static readonly NoticeTemplate MissedClassRecorded = Class("classes.incident_resolved.teacher", Teacher, "Missed class recorded against them",
        "Missed class recorded: {class}",
        "A report that you didn't hold {class} was upheld after review. The class is recorded as not held and the learners' credits have been returned.");

    public static readonly NoticeTemplate PayoutRecorded = Teaching("classes.payout_recorded", Teacher, "Payout recorded",
        "Payout recorded: {amount}", "Phronesis finance has recorded a payment to you of {amount} for your classes.");

    public static readonly NoticeTemplate QuestionAsked = Class("classes.question_asked", "The class's teachers", "New question in a class",
        "New question in {class}", "Someone in your class “{class}” asked a question. Everyone in the class will see your answer.");

    public static readonly NoticeTemplate QuestionAnswered = Class("classes.question_answered", "Whoever asked", "Question answered",
        "Your question in {class} was answered", "The teacher answered your question in “{class}”.");

    // ---------------------------------------------------------------- payments

    public static readonly NoticeTemplate PaymentSubmitted = Payment("payments.payment_submitted", Checkers, "Payment to check",
        "Payment to check: {reference}, {amount}", "{payer} reports paying {amount} on M-PESA with code {code}.",
        "{payer} reports paying {amount} on M-PESA for invoice {reference}, with code {code}.");

    public static readonly NoticeTemplate PaymentCheckOverdue = Payment("payments.check_overdue", Checkers, "Payment check overdue",
        "Overdue: payment to check for {reference}", "The {amount} payment with M-PESA code {code} is still waiting to be checked.",
        "The {amount} payment reported for invoice {reference} (M-PESA code {code}) was due to be checked by {due} and is still waiting.");

    public static readonly NoticeTemplate PaymentConfirmed = Payment("payments.payment_confirmed", Payer, "Payment confirmed, paid in full",
        "Payment confirmed: {reference}", "We confirmed your payment of {amount}. It is paid in full and your receipt is on the order.",
        "Thank you. We have confirmed your payment of {amount} for invoice {reference}. It is paid in full and what you bought is ready to use now.");

    public static readonly NoticeTemplate PartPaymentConfirmed = Payment("payments.payment_confirmed.part", Payer, "Part payment received",
        "Part payment received for {reference}", "We confirmed your payment of {amount}. {balance} is still to pay.",
        "We have confirmed your payment of {amount} for invoice {reference}. {balance} is still to pay, with the same Paybill and account number.");

    public static readonly NoticeTemplate PaymentRejected = Payment("payments.payment_rejected", Payer, "Payment not confirmed",
        "We couldn't confirm your payment for {reference}", "We couldn't confirm the payment reported with M-PESA code {code}.",
        "We couldn't confirm the payment you reported for invoice {reference} with M-PESA code {code}.");

    public static readonly NoticeTemplate RefundSent = Payment("payments.refund_recorded", Payer, "Refund sent",
        "Refund for {reference}", "We refunded {amount} on M-PESA. The M-PESA code is {code}.",
        "We have refunded {amount} for invoice {reference} on M-PESA. The M-PESA code is {code}.");

    public static readonly NoticeTemplate SubscriptionEnding = Payment("subscriptions.ending", Subscriber, "Plan ends soon",
        "{plan} ends soon", "{Whose} {plan} plan ends on {due}. Renew it before then to keep access without a break; a renewal starts when the current plan ends.");

    public static readonly NoticeTemplate SubscriptionEnded = Payment("subscriptions.ended", Subscriber, "Plan ended",
        "{plan} has ended", "{Whose} {plan} plan ended on {due}, so premium access has stopped. You can buy a new plan at any time.");

    public static readonly NoticeTemplate SubscriptionSuspended = Payment("subscriptions.suspended", Subscriber, "Plan suspended",
        "{plan} is suspended", "{Whose} {plan} plan has been suspended, so its access is paused. It still ends on {due}.");

    public static readonly NoticeTemplate SubscriptionReinstated = Payment("subscriptions.active", Subscriber, "Plan active again",
        "{plan} is active again", "{Whose} {plan} plan is active again, until {due}.");

    public static readonly NoticeTemplate SubscriptionCancelled = Payment("subscriptions.cancelled", Subscriber, "Plan cancelled",
        "{plan} has been cancelled", "{Whose} {plan} plan has been cancelled and its access has stopped. If a refund is due, finance will be in touch.");

    // ---------------------------------------------------------------- store

    public static readonly NoticeTemplate PapersReady = Store("store.papers_ready", "Buyer", "Exam papers ready",
        "Your papers are ready", "Ready in your purchases: {papers}.",
        "Your payment for invoice {reference} is confirmed and your exam papers are ready in your purchases.");

    public static readonly NoticeTemplate PapersReadyForLearner = Store("store.papers_ready.learner", "Learner they were bought for", "Exam papers ready",
        "Your papers are ready", "Ready in your purchases: {papers}.",
        "Exam papers bought for you on invoice {reference} are ready in your purchases.");

    public static readonly NoticeTemplate PaperRevised = Store("store.paper_revised", "Everyone who holds the paper", "Bought paper updated",
        "A paper you bought has been updated",
        "{paper} ({reference}) has a new edition. The next time you open or download it from your purchases, you get the updated paper.");

    public static readonly NoticeTemplate SchemeUnderReview = Store("store.marking_scheme_underreview", Requester, "Marking scheme request received",
        "We've received your marking-scheme request",
        "Your request for the marking scheme of {paper} is with our academic team. We'll tell you as soon as it is decided.");

    public static readonly NoticeTemplate SchemeAwaitingPayment = Store("store.marking_scheme_awaitingpayment", Requester, "Marking scheme approved, to be paid",
        "Your marking scheme is approved: pay to receive it",
        "Your request for the marking scheme of {paper} is approved. Pay the invoice on M-PESA and it will be in your purchases as soon as the payment is confirmed.");

    public static readonly NoticeTemplate SchemeReady = Store("store.marking_scheme_fulfilled", Requester, "Marking scheme ready",
        "Your marking scheme is ready", "The marking scheme of {paper} is in your purchases. Each copy you open carries your name.");

    public static readonly NoticeTemplate SchemeDeclined = Store("store.marking_scheme_declined", Requester, "Marking scheme declined",
        "About your marking-scheme request", "We couldn't release the marking scheme of {paper} this time.");

    public static readonly NoticeTemplate SchemeCancelled = Store("store.marking_scheme_cancelled", Requester, "Marking scheme request cancelled",
        "Your marking-scheme request is cancelled", "Your request for the marking scheme of {paper} is cancelled. You can ask again at any time.");

    // ---------------------------------------------------------------- family

    public static readonly NoticeTemplate LinkStartedForGuardian = Family("family.link_started.guardian", "Guardian", "Linked to a learner",
        "You're now linked to {person}", "{person} and you are now linked on Phronesis Homeschool.");

    public static readonly NoticeTemplate LinkStartedForLearner = Family("family.link_started", "Learner", "Linked to a guardian",
        "You're now linked to {person}", "{person} is now linked to your Phronesis Homeschool account as your parent or guardian.");

    public static readonly NoticeTemplate LinkEndedForGuardian = Family("family.link_ended.guardian", "Guardian", "Link to a learner ended",
        "You're no longer linked to {person}", "The link between you and {person} on Phronesis Homeschool has ended.");

    public static readonly NoticeTemplate LinkEndedForLearner = Family("family.link_ended", "Learner", "Link to a guardian ended",
        "{person} is no longer linked to you", "The link between you and {person} on Phronesis Homeschool has ended.");

    // ---------------------------------------------------------------- teaching

    public static readonly NoticeTemplate ApplicationSubmitted = Teaching("teaching.application_submitted", Applicant, "Application received",
        "We've received your application to teach",
        "Thank you for applying to teach with Phronesis Homeschool. An academic reviewer will check your details and documents, and we'll email you when anything changes.");

    public static readonly NoticeTemplate ApplicationResubmitted = Teaching("teaching.application_submitted.updated", Applicant, "Updated application received",
        "We've received your updated application",
        "Thank you for making the changes. Your reviewer will look at your application again and we'll email you when anything changes.");

    public static readonly NoticeTemplate ApplicationUnderReview = Teaching("teaching.application_underreview", Applicant, "Application under review",
        "A reviewer is checking your application",
        "An academic reviewer has started checking your application to teach. You don't need to do anything for now.");

    public static readonly NoticeTemplate ApplicationChangesRequested = Teaching("teaching.application_changesrequested", Applicant, "Changes needed",
        "Your application to teach needs some changes",
        "Our reviewer has asked for some changes before your application can go further. Make them, then submit your application again.");

    public static readonly NoticeTemplate ApplicationApproved = Teaching("teaching.application_approved", Applicant, "Application approved",
        "Your application to teach has been approved",
        "Congratulations! Your application to teach with Phronesis Homeschool has been approved. Next, sign in to complete your onboarding.");

    public static readonly NoticeTemplate ApplicationRejected = Teaching("teaching.application_rejected", Applicant, "Application not approved",
        "Your application to teach was not approved",
        "Thank you for applying to teach with Phronesis Homeschool. After review, your application was not approved.");

    public static readonly NoticeTemplate InterviewScheduled = Teaching("teaching.interview_scheduled", Applicant, "Invited to an interview",
        "You're invited to an interview",
        "Our reviewer would like to meet you for a short online interview: {time}. The joining link is in your email.",
        "Our reviewer would like to meet you for a short online interview about your application to teach. Join with the Google Meet link below.");

    public static readonly NoticeTemplate InterviewMoved = Teaching("teaching.interview_scheduled.moved", Applicant, "Interview moved",
        "Your interview has moved",
        "Your interview has a new time: {time}. The joining link is in your email.",
        "Your interview with Phronesis Homeschool has a new time. Join with the Google Meet link below.");

    public static readonly NoticeTemplate StandingSuspended = Teaching("teaching.standing_suspended", Teacher, "Teaching suspended",
        "Your teaching on Phronesis is suspended",
        "Your teaching account on Phronesis Homeschool has been suspended. You can still sign in, but you can't teach or change your teacher details until the suspension is lifted.");

    public static readonly NoticeTemplate StandingRevoked = Teaching("teaching.standing_revoked", Teacher, "Approval to teach revoked",
        "Your approval to teach on Phronesis has been revoked",
        "Your approval to teach on Phronesis Homeschool has been revoked. You can still sign in to your account, but you can no longer teach on Phronesis.");

    public static readonly NoticeTemplate StandingActive = Teaching("teaching.standing_active", Teacher, "Ready to teach",
        "You're ready to teach on Phronesis", "Your onboarding is complete and you can now teach on Phronesis Homeschool.");

    public static readonly NoticeTemplate StandingReinstated = Teaching("teaching.standing_reinstated", Teacher, "Suspension lifted",
        "Your suspension has been lifted", "The suspension on your teaching account has been lifted. You can carry on where you left off.");

    // ---------------------------------------------------------------- content

    public static readonly NoticeTemplate ReviewChangesRequested = Content("content.review_changesrequested", Authors, "Changes requested",
        "Changes requested: {resource}",
        "Our reviewer has asked for some changes to “{resource}” ({reference}) before it can be published. Make them, then send it for review again.");

    public static readonly NoticeTemplate ReviewRejected = Content("content.review_rejected", Authors, "Not approved",
        "Not approved: {resource}", "After review, “{resource}” ({reference}) was not approved for publishing.");

    public static readonly NoticeTemplate ReviewRejectedUpdate = Content("content.review_rejected.update", Authors, "New version not approved",
        "Not approved: {resource}", "Version {version} of “{resource}” ({reference}) was not approved. The version already published stays live.");

    public static readonly NoticeTemplate ReviewApproved = Content("content.review_approved", Authors, "Approved",
        "Approved: {resource}", "“{resource}” ({reference}) has passed review. It will be published, or is being published now.");

    public static readonly NoticeTemplate Published = Content("content.published", Authors, "Published",
        "Published: {resource}", "“{resource}” ({reference}) is now live in the Phronesis library. Thank you for your work.");

    public static readonly NoticeTemplate PublishedUpdate = Content("content.published.update", Authors, "New version published",
        "Published: {resource}", "Version {version} of “{resource}” ({reference}) is now live in the Phronesis library, replacing the earlier version.");

    public static readonly NoticeTemplate CoAuthorAdded = Content("content.co_author_added", "The co-author", "Added as a co-author",
        "You're a co-author of {resource}",
        "{by} added you as a co-author of “{resource}” ({reference}). You can edit its draft and join the review conversation; the lead author sends it for review.");

    // ---------------------------------------------------------------- support

    public static readonly NoticeTemplate TicketReceived = Support("support.ticket_received", Requester, "Request received",
        "We've received your request {reference}", "Thank you. Your request \"{subject}\" is with our help desk. We'll reply here and by email.");

    public static readonly NoticeTemplate TicketRaised = Support("support.ticket_raised", Agents, "New request",
        "New support request {reference}: {subject}", "{person} asked for help ({category}, {priority} priority).");

    public static readonly NoticeTemplate TicketReply = Support("support.reply", Requester, "Help desk replied",
        "Reply on your request {reference}", "Our help desk has replied about \"{subject}\".");

    public static readonly NoticeTemplate TicketRequesterReply = Support("support.requester_reply", "The assignee, or the help desk", "Requester replied",
        "{reference}: {person} replied", "{person} replied on \"{subject}\".");

    public static readonly NoticeTemplate TicketAssigned = Support("support.assigned", "The assignee", "Request assigned",
        "{reference} assigned to you", "\"{subject}\" is yours. Reply by {due}.");

    public static readonly NoticeTemplate TicketEscalated = Support("support.escalated", "Admins and the assignee", "Escalated by the help desk",
        "Escalated: {reference} {subject}", "A member of the help desk escalated this request.");

    public static readonly NoticeTemplate TicketEscalatedLate = Support("support.escalated.late", "Admins and the assignee", "Escalated because nobody replied in time",
        "Escalated: {reference} {subject}", "Nobody has replied to this request within its target time.");

    public static readonly NoticeTemplate TicketResolved = Support("support.resolved", Requester, "Request resolved",
        "Your request {reference} is resolved",
        "Our help desk has resolved \"{subject}\". If you still need help, reply within {days} days to reopen it. You can also rate the help you got.");

    // ---------------------------------------------------------------- reports

    public static readonly NoticeTemplate ExportReady = new("reports.export_ready", NotificationTopic.Account, Exporter, "Report file ready",
        new("Your report file is ready", "{export} is ready to download. The file is deleted after {days} days."));

    public static readonly NoticeTemplate ExportFailed = new("reports.export_failed", NotificationTopic.Account, Exporter, "Report file couldn't be made",
        new("Your report file couldn't be made", "{export} couldn't be made. Open your report files to see why."));

    // ---------------------------------------------------------------- personal data

    public static readonly NoticeTemplate DataCopyReady = new("privacy.copy_ready", NotificationTopic.Account, DataSubject, "Copy of your data ready",
        new("The copy of your data is ready", "You can download the copy of your data. It is deleted after {days} days."));

    public static readonly NoticeTemplate DataCopyFailed = new("privacy.copy_failed", NotificationTopic.Account, DataSubject, "Copy of your data couldn't be made",
        new("The copy of your data couldn't be made", "Something went wrong while we made the copy of your data. Please ask for it again, or contact our help desk."));

    public static readonly NoticeTemplate DeletionRequested = new("privacy.deletion_requested", NotificationTopic.Account, "The person, and the guardian who asked", "Account deletion requested",
        new("We received a request to delete an account",
            "We received a request to delete {person}'s account. Our staff check it first, and nothing is deleted until they approve it. If this is a mistake, take the request back from your privacy page."));

    public static readonly NoticeTemplate DeletionWaiting = new("privacy.deletion_waiting", NotificationTopic.Account, "Staff who decide on data requests", "Deletion request waiting",
        new("Deletion request from {person}", "A request to delete {person}'s account is waiting for a decision."));

    public static readonly NoticeTemplate DeletionRefused = new("privacy.deletion_refused", NotificationTopic.Account, "The person, and the guardian who asked", "Account deletion refused",
        new("The account wasn't deleted", "We looked at the request to delete {person}'s account and couldn't approve it. Your privacy page says why."));

    public static readonly NoticeTemplate DeletionDone = new("privacy.deletion_done", NotificationTopic.Account, "The person by email, and the guardian who asked", "Account deleted",
        new("The account has been deleted",
            "The account you asked us to delete has been deleted, and its personal details with it. We keep only the records we must, such as payments and classes held."));

    // ---------------------------------------------------------------- safeguarding

    public static readonly NoticeTemplate ConcernReceived = Concern("safeguarding.concern_received", "Whoever raised it", "Concern received",
        "We received your concern ({reference})",
        "Thank you for telling us. Our safeguarding staff look into every concern, and we'll tell you when they have finished. If someone is in danger right now, call 999, or Childline Kenya on 116.");

    public static readonly NoticeTemplate ConcernNew = Concern("safeguarding.concern_raised", Safeguarding, "New concern",
        "New safeguarding concern {reference}", "Concern {reference} needs someone to take it on by {due}.");

    public static readonly NoticeTemplate ConcernUrgent = Concern("safeguarding.concern_raised.urgent", "Safeguarding staff, Admins and Super Admins", "Urgent concern",
        "Urgent: concern {reference}, someone may be in danger", "Concern {reference} says someone may be in danger now. Open it at once, and take it on.");

    public static readonly NoticeTemplate ConcernAssigned = Concern("safeguarding.concern_assigned", "Whoever it was given to", "Concern given to you",
        "Concern {reference} was given to you", "Concern {reference} is yours to look into.");

    public static readonly NoticeTemplate ConcernEscalated = Concern("safeguarding.concern_escalated", "Admins and Super Admins", "Concern escalated",
        "Concern {reference} was escalated", "Concern {reference} needs your attention. Its record says why.");

    public static readonly NoticeTemplate ConcernClosed = Concern("safeguarding.concern_closed", "Whoever raised it", "Concern closed",
        "We finished looking into your concern ({reference})",
        "Our safeguarding staff looked into what you told us, and closed concern {reference}. To protect everyone involved, we can't share the details. If anything else worries you, please tell us.");

    public static readonly NoticeTemplate RestrictionStarted = Concern("safeguarding.restriction_started", "The person", "Restriction started",
        "You can't {activity} for now", "Our staff have decided that you can't {activity} for now. Your account says why, and until when. If you think this is wrong, contact our help desk.");

    public static readonly NoticeTemplate RestrictionLifted = Concern("safeguarding.restriction_lifted", "The person", "Restriction lifted",
        "You can {activity} again", "Our staff lifted the restriction on your account, so you can {activity} again.");

    public static readonly NoticeTemplate TakenDown = Content("content.taken_down", Authors, "Taken down",
        "Taken down: {resource}", "Our staff took down {resource} ({reference}) while they look into it. Nobody can open it for now.");

    public static readonly NoticeTemplate TakedownRestored = Content("content.takedown_restored", Authors, "Restored",
        "Restored: {resource}", "Our staff finished looking into {resource} ({reference}) and put it back as it was.");

    public static readonly NoticeTemplate TakedownWithdrawn = Content("content.takedown_withdrawn", Authors, "Withdrawn for good",
        "Withdrawn: {resource}", "Our staff looked into {resource} ({reference}) and withdrew it for good.");

    // ---------------------------------------------------------------- catalogue

    /// <summary>Every template, in the order above. Declared after them: static fields initialise in order.</summary>
    public static readonly IReadOnlyList<NoticeTemplate> All = typeof(NoticeTemplates).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(NoticeTemplate)).Select(f => (NoticeTemplate)f.GetValue(null)!).ToList();

    private static readonly FrozenDictionary<string, NoticeTemplate> ByCode = All.ToFrozenDictionary(t => t.Code, StringComparer.Ordinal);

    public static NoticeTemplate? Find(string code) => ByCode.GetValueOrDefault(code);

    private static NoticeTemplate Class(string code, string to, string name, string title, string message) =>
        new(code, NotificationTopic.Classes, to, name, new(title, message));

    private static NoticeTemplate Payment(string code, string to, string name, string title, string message, string? email = null) =>
        new(code, NotificationTopic.Payments, to, name, new(title, message, email));

    private static NoticeTemplate Store(string code, string to, string name, string title, string message, string? email = null) =>
        new(code, NotificationTopic.Store, to, name, new(title, message, email));

    private static NoticeTemplate Family(string code, string to, string name, string title, string message) =>
        new(code, NotificationTopic.Family, to, name, new(title, message));

    private static NoticeTemplate Teaching(string code, string to, string name, string title, string message, string? email = null) =>
        new(code, NotificationTopic.Teaching, to, name, new(title, message, email));

    private static NoticeTemplate Concern(string code, string to, string name, string title, string message) =>
        new(code, NotificationTopic.Safeguarding, to, name, new(title, message));

    private static NoticeTemplate Content(string code, string to, string name, string title, string message) =>
        new(code, NotificationTopic.Content, to, name, new(title, message));

    private static NoticeTemplate Support(string code, string to, string name, string title, string message) =>
        new(code, NotificationTopic.Support, to, name, new(title, message));
}

/// <summary>A notice ready to send.</summary>
/// <param name="Email">The email's opening paragraph.</param>
public sealed record NoticeText(string Title, string Message, string Email);

/// <summary>The wording in force: staff's own where they changed it, otherwise the built-in wording.</summary>
public sealed class NoticeWordings(IReadOnlyDictionary<string, NoticeWords> changed)
{
    public static readonly NoticeWordings BuiltIn = new(new Dictionary<string, NoticeWords>());

    /// <summary>
    /// The notice with <paramref name="values"/> filled in. Every placeholder of the template must be given. Staff wording
    /// that uses one the template no longer has falls back to the built-in wording, so the notice still goes out.
    /// </summary>
    public NoticeText Of(NoticeTemplate template, params (string Name, string Value)[] values)
    {
        ArgumentNullException.ThrowIfNull(template);
        var given = values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        if (template.Placeholders.FirstOrDefault(p => !given.ContainsKey(p)) is { } missing)
        {
            throw new InvalidOperationException($"The notice {template.Code} needs a value for {{{missing}}}.");
        }

        var words = changed.TryGetValue(template.Code, out var own) && NoticeTemplate.NamesIn(own).All(template.Placeholders.Contains) ? own : template.BuiltIn;
        return Fill(words, given);
    }

    internal static NoticeText Fill(NoticeWords words, IReadOnlyDictionary<string, string> values)
    {
        var message = NoticeTemplate.Fill(words.Message, values);
        // The title is an email subject: one line, whatever was filled in.
        var title = string.Join(' ', NoticeTemplate.Fill(words.Title, values).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return new NoticeText(title, message, words.Email is null ? message : NoticeTemplate.Fill(words.Email, values));
    }
}
