using System.Collections.Frozen;
using Phronesis.Domain.Access;

namespace Phronesis.Application.Authorization;

/// <summary>A system role as defined in code. The seeder makes the database match these exactly.</summary>
public sealed record RoleDefinition(
    string Key,
    string Name,
    string Description,
    RoleKind Kind,
    int? MaxHolders,
    IReadOnlyList<string> Permissions)
{
    public bool RequiresMfa => Kind == RoleKind.Staff;
}

/// <summary>
/// The launch role model (decisions §9). Each role's permissions grow as modules ship; a role with no
/// permissions yet still exists so people can hold it, and self-service endpoints need no permission.
/// Changing a bundle here changes production access on the next seed, and the permission matrix
/// snapshot test makes the change visible in review.
/// </summary>
public static class Roles
{
    public static readonly RoleDefinition SuperAdmin = new(
        "super_admin",
        "Super Admin",
        "Platform owner. Manages administrators, security settings and module releases. At most two people.",
        RoleKind.Staff,
        MaxHolders: 2,
        // Everything staff can do; not the self-service permissions that belong to learners and guardians.
        Authorization.Permissions.All.Except(Authorization.Permissions.MemberSelfService).Order(StringComparer.Ordinal).ToList());

    public static readonly RoleDefinition Admin = new(
        "admin",
        "Admin",
        "Day-to-day operations: users, classes and configuration.",
        RoleKind.Staff,
        MaxHolders: null,
        [
            Authorization.Permissions.Admin.Settings,
            Authorization.Permissions.Announcements.Manage,
            Authorization.Permissions.Audit.Content,
            Authorization.Permissions.Audit.Payments,
            Authorization.Permissions.Audit.Teachers,
            Authorization.Permissions.Audit.View,
            Authorization.Permissions.Classes.Manage,
            Authorization.Permissions.Classes.Questions,
            Authorization.Permissions.Content.Takedown,
            Authorization.Permissions.Learners.AssignTeachers,
            Authorization.Permissions.Learners.ViewProgress,
            Authorization.Permissions.Notifications.Templates,
            Authorization.Permissions.Privacy.Requests,
            Authorization.Permissions.Reports.View,
            Authorization.Permissions.Roles.Assign,
            Authorization.Permissions.Roles.View,
            Authorization.Permissions.Safeguarding.Concerns,
            Authorization.Permissions.Safeguarding.Incidents,
            Authorization.Permissions.Safeguarding.Restrict,
            Authorization.Permissions.Security.ViewEvents,
            Authorization.Permissions.Staff.Manage,
            Authorization.Permissions.Support.Tickets,
            Authorization.Permissions.Teachers.Manage,
            Authorization.Permissions.Users.Suspend,
            Authorization.Permissions.Users.View,
        ]);

    public static readonly RoleDefinition FinanceAdmin = new(
        "finance_admin",
        "Finance Admin",
        "Payments queue, invoices, refunds, reconciliation and teacher earnings.",
        RoleKind.Staff,
        MaxHolders: null,
        [Authorization.Permissions.Audit.Payments, Authorization.Permissions.Earnings.Manage, Authorization.Permissions.Entitlements.Manage, Authorization.Permissions.Orders.View, Authorization.Permissions.Payments.Confirm, Authorization.Permissions.Plans.Manage, Authorization.Permissions.Subscriptions.Manage, Authorization.Permissions.Refunds.Record, Authorization.Permissions.FinanceReports.View, Authorization.Permissions.Reports.View]);

    public static readonly RoleDefinition AcademicReviewer = new(
        "academic_reviewer",
        "Academic Reviewer",
        "Reviews teacher applications and learning content.",
        RoleKind.Staff,
        MaxHolders: null,
        [Authorization.Permissions.Assessments.Grade, Authorization.Permissions.Audit.Content, Authorization.Permissions.Audit.Teachers, Authorization.Permissions.Content.Review, Authorization.Permissions.Learners.ViewProgress, Authorization.Permissions.Teachers.Review, Authorization.Permissions.Store.MarkingSchemes]);

    public static readonly RoleDefinition ContentManager = new(
        "content_manager",
        "Content Manager",
        "Curriculum taxonomy, content authoring and the publishing schedule.",
        RoleKind.Staff,
        MaxHolders: null,
        [Authorization.Permissions.Content.Manage, Authorization.Permissions.Curriculum.Manage, Authorization.Permissions.Store.Manage, Authorization.Permissions.Store.MarkingSchemes]);

    public static readonly RoleDefinition SupportAgent = new(
        "support_agent",
        "Support Agent",
        "Help-desk tickets and account assistance. No financial or academic decisions.",
        RoleKind.Staff,
        MaxHolders: null,
        [Authorization.Permissions.Support.Tickets, Authorization.Permissions.Users.View]);

    public static readonly RoleDefinition SafeguardingLead = new(
        "safeguarding_lead",
        "Safeguarding Lead",
        "Safeguarding concerns, restrictions and incident handling.",
        RoleKind.Staff,
        MaxHolders: null,
        [Authorization.Permissions.Safeguarding.Concerns, Authorization.Permissions.Safeguarding.Incidents, Authorization.Permissions.Safeguarding.Restrict, Authorization.Permissions.Content.Takedown, Authorization.Permissions.Classes.Questions, Authorization.Permissions.Teachers.Manage, Authorization.Permissions.Users.View]);

    public static readonly RoleDefinition Teacher = new(
        "teacher",
        "Teacher",
        "Teacher Arena. Teaching and publishing open only after verification and onboarding.",
        RoleKind.Member,
        MaxHolders: null,
        [Authorization.Permissions.Content.Contribute, Authorization.Permissions.Teacher.Application, Authorization.Permissions.Teaching.Learners, Authorization.Permissions.Teaching.Classes]);

    public static readonly RoleDefinition Learner = new(
        "learner",
        "Learner",
        "Learner portal.",
        RoleKind.Member,
        MaxHolders: null,
        [Authorization.Permissions.Learner.Guardians, Authorization.Permissions.Learner.Profile, Authorization.Permissions.Learning.Attempt, Authorization.Permissions.Learning.Workspace]);

    public static readonly RoleDefinition Guardian = new(
        "guardian",
        "Guardian",
        "Guardian portal for linked learners only.",
        RoleKind.Member,
        MaxHolders: null,
        [Authorization.Permissions.Guardian.Links, Authorization.Permissions.Guardian.Profile, Authorization.Permissions.Guardian.Progress]);

    /// <summary>
    /// A member of the public buying exam papers (O-17): a lightweight account so purchases can be downloaded again,
    /// watermarked and audited. Buying needs no permission (any signed-in account may buy), so the role grants none.
    /// </summary>
    public static readonly RoleDefinition Buyer = new(
        "buyer",
        "Buyer",
        "Exam papers buyer: a member of the public who buys from the store.",
        RoleKind.Member,
        MaxHolders: null,
        []);

    public static readonly IReadOnlyList<RoleDefinition> All =
        [SuperAdmin, Admin, FinanceAdmin, AcademicReviewer, ContentManager, SupportAgent, SafeguardingLead, Teacher, Learner, Guardian, Buyer];

    /// <summary>Only a Super Admin may give or take away these roles, or act on the accounts that hold them.</summary>
    public static readonly IReadOnlyList<RoleDefinition> Privileged = [SuperAdmin, Admin];

    private static readonly FrozenDictionary<string, RoleDefinition> ByKey = All.ToFrozenDictionary(r => r.Key, StringComparer.Ordinal);

    public static RoleDefinition? Find(string key) => ByKey.GetValueOrDefault(key);
}
