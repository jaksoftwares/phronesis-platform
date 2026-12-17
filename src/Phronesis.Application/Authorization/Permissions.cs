using System.Collections.Frozen;
using System.ComponentModel;
using System.Reflection;

namespace Phronesis.Application.Authorization;

/// <summary>A permission code with its human description, as shown in the Staff Console and the permission matrix.</summary>
public sealed record PermissionDefinition(string Code, string Module, string Description);

/// <summary>
/// Catalogue of permission codes (<c>module.action</c>). Endpoints require these through policies;
/// roles bundle them (<see cref="Roles"/>). A policy that names a code not listed here is refused at
/// runtime and fails the endpoint-policy test, so a typo can never silently allow or deny access.
/// The catalogue grows module by module: a code is added with the first endpoint that needs it.
/// </summary>
public static class Permissions
{
    public static class Admin
    {
        [Description("Open the background jobs dashboard.")]
        public const string Jobs = "admin.jobs";

        [Description("Release or withdraw platform modules.")]
        public const string FeatureFlags = "admin.feature_flags";

        [Description("Change system settings, within their limits, and the organisation profile printed on emails, invoices and receipts.")]
        public const string Settings = "admin.settings";

        [Description("Close the platform for maintenance and open it again, and keep using it while it is closed to everyone else.")]
        public const string Maintenance = "admin.maintenance";

        [Description("See how long old working records are kept, and turn the nightly clean-up that removes them on or off.")]
        public const string Retention = "admin.retention";
    }

    public static class Audit
    {
        [Description("Search the audit trail: everything staff and members did that is recorded, with what changed and the address it was done from.")]
        public const string View = "audit.view";

        [Description("See the history of a teacher: their application, documents, agreement and standing.")]
        public const string Teachers = "audit.teachers";

        [Description("See the history of a resource: edits, reviews, rights and publishing.")]
        public const string Content = "audit.content";

        [Description("See the history of a payment and its order, with refunds.")]
        public const string Payments = "audit.payments";
    }

    public static class Learner
    {
        [Description("Keep your own learner details up to date: date of birth, grade, subjects and county.")]
        public const string Profile = "learner.profile";

        [Description("Invite your parents or guardians, and choose what they see once you're 18.")]
        public const string Guardians = "learner.guardians";
    }

    public static class Learning
    {
        [Description("Take assessments you may open: start or resume an attempt, save answers, submit, and see your results.")]
        public const string Attempt = "learning.attempt";

        [Description("Use your learning workspace: dashboard, bookmarks, history and progress in your subjects. Only totals are kept: what you opened, finished and roughly how long you spent.")]
        public const string Workspace = "learning.workspace";
    }

    public static class Learners
    {
        [Description("Link a teacher to a learner for a subject, so the teacher can follow the learner's progress there (D-033); end such links.")]
        public const string AssignTeachers = "learners.assign_teachers";

        [Description("See any learner's progress: mastery by subject and topic, assessment results and their learning timeline.")]
        public const string ViewProgress = "learners.view_progress";
    }

    public static class Entitlements
    {
        [Description("See what a person holds (plans, credits, purchases), and grant or revoke access by hand with a reason. Never for yourself.")]
        public const string Manage = "entitlements.manage";
    }

    public static class Orders
    {
        [Description("See orders and their invoices: who bought what, for whom, and whether it is paid. Download invoices.")]
        public const string View = "orders.view";
    }

    public static class Payments
    {
        [Description("Check reported M-PESA payments against the Paybill statement and confirm or reject them. Told by email of every payment reported. Never for your own orders.")]
        public const string Confirm = "payments.confirm";
    }

    public static class Earnings
    {
        [Description("Set what teachers earn for classes and the platform fee; see every teacher's earnings; record payouts made outside the platform. Never your own.")]
        public const string Manage = "earnings.manage";
    }

    public static class Plans
    {
        [Description("Set up the plans people buy: price, length and what each grants; put them on sale and withdraw them.")]
        public const string Manage = "plans.manage";
    }

    public static class Refunds
    {
        [Description("Record a refund made on M-PESA against an order, optionally ending what it bought. Never for your own orders.")]
        public const string Record = "refunds.record";
    }

    public static class FinanceReports
    {
        [Description("Reconcile the M-PESA Paybill statement with Phronesis, and export orders, payments and refunds as CSV (names and emails included).")]
        public const string View = "finance.reports";
    }

    public static class Privacy
    {
        [Description("See requests to delete an account or get a copy of one's data, and approve or refuse deletions. Never one's own.")]
        public const string Requests = "privacy.requests";
    }

    public static class Reports
    {
        [Description("See the management dashboard and the reports on learners, teachers, content, assessments, classes and subscriptions, activity by county, teacher coverage and how quickly work is done, and download their rows (teachers by name, learners by admission number only). Amounts of money need finance reports as well.")]
        public const string View = "reports.view";
    }

    public static class Store
    {
        [Description("Set up the exam papers store: products and bundles over papers that may be sold, prices and sales, listing, unlisting, retiring and featuring; the store's orders and the downloads log with its abuse flags.")]
        public const string Manage = "store.manage";

        [Description("Review marking-scheme requests from buyers: approve, or decline with a reason (decisions §7).")]
        public const string MarkingSchemes = "store.marking_schemes";
    }

    public static class Subscriptions
    {
        [Description("See people's subscriptions; suspend, resume or cancel one with a reason (access follows at once). Never your own.")]
        public const string Manage = "subscriptions.manage";
    }

    public static class Teaching
    {
        [Description("See the learners you are assigned to, and their progress in the subjects you are assigned for.")]
        public const string Learners = "teaching.learners";

        [Description("Offer one-to-one classes in the grades and subjects you are approved to teach, keep them up to date, publish and archive them. Open once you are an active teacher.")]
        public const string Classes = "teaching.classes";
    }

    public static class Classes
    {
        [Description("Set up classes: create one-to-one and group classes, assign approved teachers, publish, unpublish and archive any class.")]
        public const string Manage = "classes.manage";

        [Description("See every class's questions and answers (O-08), answer them, and hide posts that shouldn't be there or show them again.")]
        public const string Questions = "classes.questions";
    }

    public static class Safeguarding
    {
        [Description("See concerns and incidents raised from classes, including reported teacher no-shows, with who joined; uphold or dismiss them (upholding a no-show returns the learners' credits).")]
        public const string Incidents = "safeguarding.incidents";

        [Description("See every safeguarding concern except those about yourself, take them on or give them to someone, judge how serious they are, keep their record, escalate, close and reopen them.")]
        public const string Concerns = "safeguarding.concerns";

        [Description("Stop someone from booking live classes, teaching, asking in classes or publishing, for a time or until lifted, and lift it again. The person is told why. Never yourself; only a Super Admin restricts an Admin.")]
        public const string Restrict = "safeguarding.restrict";
    }

    public static class Assessments
    {
        [Description("Grade written answers (D-032): see each answer with its question and grading guide, without the learner's name, and give marks and feedback.")]
        public const string Grade = "assessments.grade";
    }

    public static class Guardian
    {
        [Description("Keep your own parent or guardian details up to date: county and phone number.")]
        public const string Profile = "guardian.profile";

        [Description("Link learners to your account, with consent, and manage those links.")]
        public const string Links = "guardian.links";

        [Description("See the progress of learners you are linked to, when the link allows it.")]
        public const string Progress = "guardian.progress";
    }

    public static class Teacher
    {
        [Description("Fill in your application to teach, and follow it through review.")]
        public const string Application = "teacher.application";
    }

    public static class Teachers
    {
        [Description("Review applications to teach: open applicants' documents (every view is logged), request changes, interview and decide.")]
        public const string Review = "teachers.review";

        [Description("Suspend a teacher, reinstate them, or revoke their approval for good, always with a reason the teacher is told.")]
        public const string Manage = "teachers.manage";
    }

    public static class Curriculum
    {
        [Description("Edit the curriculum: levels, grades, subjects, strands, sub-strands and learning outcomes; import and export it. Every change is audited.")]
        public const string Manage = "curriculum.manage";
    }

    public static class Notifications
    {
        [Description("Change the wording of the notices and emails the platform sends, and go back to the built-in wording.")]
        public const string Templates = "notifications.templates";
    }

    public static class Announcements
    {
        [Description("Write announcements for learners, guardians, teachers or staff, narrowed by grade or class; publish them now or schedule them, withdraw them, and see how many have read each one.")]
        public const string Manage = "announcements.manage";
    }

    public static class Support
    {
        [Description("Work the help desk: see every support request, reply to requesters, write internal notes, assign, triage, escalate and resolve requests, and open their attachments (each opening is audited).")]
        public const string Tickets = "support.tickets";
    }

    public static class Content
    {
        [Description("Write learning resources and questions as a teacher: create drafts, describe and classify them. Open once your onboarding is complete (teacher agreement accepted, onboarding fee paid); Phronesis reviews everything before it is published.")]
        public const string Contribute = "content.contribute";

        [Description("Manage learning resources and the question bank: create them for Phronesis, see and edit every draft, set licences, publish or schedule approved resources and withdraw resources. Every change is audited.")]
        public const string Manage = "content.manage";

        [Description("Review learning resources sent for review: take one, work through the checklist, discuss it with the author, request changes, approve or reject. Nobody reviews their own resource.")]
        public const string Review = "content.review";

        [Description("Take a published resource down at once, for buyers too, then restore it or withdraw it for good. The authors are told why.")]
        public const string Takedown = "content.takedown";
    }

    public static class Legal
    {
        [Description("Publish a new version of a legal document, such as the terms of use, the privacy notice or the refund policy.")]
        public const string Publish = "legal.publish";
    }

    public static class Roles
    {
        [Description("See roles, the permissions each one grants and how many people hold it.")]
        public const string View = "roles.view";

        [Description("Give staff roles to staff members and take them away. Only Super Admins can give or remove the Super Admin and Admin roles.")]
        public const string Assign = "roles.assign";
    }

    public static class Users
    {
        [Description("Find people and see their account status, roles and sign-in details.")]
        public const string View = "users.view";

        [Description("Suspend an account, with a reason, and reactivate it.")]
        public const string Suspend = "users.suspend";
    }

    public static class Staff
    {
        [Description("Invite staff, keep departments and staff profiles up to date.")]
        public const string Manage = "staff.manage";
    }

    public static class Security
    {
        [Description("Reset someone's two-step verification so they set it up again (lost phone, no recovery codes).")]
        public const string ResetMfa = "security.reset_mfa";

        [Description("See sign-in activity and account security events, with the address and browser used.")]
        public const string ViewEvents = "security.view_events";
    }

    private static readonly Lazy<IReadOnlyList<PermissionDefinition>> Definitions = new(Discover);
    private static readonly Lazy<FrozenSet<string>> AllCodes = new(() => Definitions.Value.Select(d => d.Code).ToFrozenSet(StringComparer.Ordinal));

    /// <summary>A person's own learner, guardian or teacher details: only those roles hold them, not staff.</summary>
    public static IReadOnlyList<string> MemberSelfService { get; } =
        [Learner.Profile, Learner.Guardians, Guardian.Profile, Guardian.Links, Teacher.Application, Content.Contribute, Learning.Attempt, Learning.Workspace, Guardian.Progress, Teaching.Learners, Teaching.Classes];

    /// <summary>Every permission, ordered by code.</summary>
    public static IReadOnlyList<PermissionDefinition> Catalogue => Definitions.Value;

    public static IReadOnlySet<string> All => AllCodes.Value;

    public static bool IsKnown(string code) => AllCodes.Value.Contains(code);

    private static List<PermissionDefinition> Discover() =>
        typeof(Permissions).GetNestedTypes(BindingFlags.Public | BindingFlags.Static)
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f =>
            {
                var code = (string)f.GetRawConstantValue()!;
                var description = f.GetCustomAttribute<DescriptionAttribute>()?.Description
                    ?? throw new InvalidOperationException($"Permission '{code}' has no [Description].");
                return new PermissionDefinition(code, code[..code.IndexOf('.', StringComparison.Ordinal)], description);
            })
            .OrderBy(d => d.Code, StringComparer.Ordinal)
            .ToList();
}
