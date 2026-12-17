using Phronesis.Application.Authorization;

namespace Phronesis.Api.Tests.Authorization;

/// <summary>Who may call an endpoint.</summary>
public enum Audience
{
    /// <summary>Anyone, signed in or not (health, public catalogue, contract).</summary>
    Public,

    /// <summary>Any signed-in person, about their own data only.</summary>
    SignedIn,

    /// <summary>Only holders of the listed roles.</summary>
    Roles,

    /// <summary>
    /// Authenticated by the session cookie, not the bearer token (refresh, sign-out): every caller without
    /// a cookie gets <see cref="EndpointExpectation.WithoutCookie"/>, whatever role they hold.
    /// </summary>
    SessionCookie,
}

/// <summary>
/// One row of the matrix: an endpoint, a concrete request to make against it, and who must get through.
/// <see cref="Route"/> is the route template exactly as mapped (used to prove every endpoint has a row);
/// <see cref="Path"/> is a callable URL for it.
/// </summary>
public sealed record EndpointExpectation(
    string Method,
    string Route,
    string Path,
    Audience Audience,
    IReadOnlyList<RoleDefinition> AllowedRoles,
    object? Body = null,
    System.Net.HttpStatusCode? WithoutCookie = null)
{
    public string Key => $"{Method} {Route}";

    public override string ToString() => Key;
}

/// <summary>
/// The expected access for every endpoint the API maps. Adding an endpoint without a row here fails
/// <see cref="AuthorizationMatrixTests.Every_mapped_endpoint_has_exactly_one_row"/>; the other tests then call it
/// as an anonymous visitor, as a signed-in person with no role, and as a holder of each role, and check
/// that exactly the expected callers get through (anything but 401/403) and everyone else is refused.
/// Rows state the intended roles explicitly rather than deriving them from the endpoint's permission,
/// so a permission granted to the wrong role is caught.
/// </summary>
public static class AuthorizationMatrix
{
    // Declared before Rows: static fields initialise in order.
    private static readonly RoleDefinition[] UsersView = [Roles.SuperAdmin, Roles.Admin, Roles.SupportAgent, Roles.SafeguardingLead];

    private static readonly RoleDefinition[] StaffManage = [Roles.SuperAdmin, Roles.Admin];

    private static readonly RoleDefinition[] Reviewers = [Roles.SuperAdmin, Roles.AcademicReviewer];

    private static readonly RoleDefinition[] CurriculumManage = [Roles.SuperAdmin, Roles.ContentManager];
    private static readonly RoleDefinition[] ContentManage = [Roles.SuperAdmin, Roles.ContentManager];
    private static readonly RoleDefinition[] ContentReview = [Roles.SuperAdmin, Roles.AcademicReviewer];
    private static readonly RoleDefinition[] Graders = [Roles.SuperAdmin, Roles.AcademicReviewer];
    private static readonly RoleDefinition[] ProgressViewers = [Roles.SuperAdmin, Roles.Admin, Roles.AcademicReviewer];
    private static readonly RoleDefinition[] TeacherAssigners = [Roles.SuperAdmin, Roles.Admin];
    private static readonly RoleDefinition[] PlanManagers = [Roles.SuperAdmin, Roles.FinanceAdmin];
    private static readonly RoleDefinition[] StoreManagers = [Roles.SuperAdmin, Roles.ContentManager];
    private static readonly RoleDefinition[] SchemeReviewers = [Roles.SuperAdmin, Roles.AcademicReviewer, Roles.ContentManager];
    private static readonly RoleDefinition[] OrderViewers = [Roles.SuperAdmin, Roles.FinanceAdmin];
    private static readonly RoleDefinition[] PaymentCheckers = [Roles.SuperAdmin, Roles.FinanceAdmin];

    private static readonly RoleDefinition[] ClassManagers = [Roles.SuperAdmin, Roles.Admin];
    private static readonly RoleDefinition[] HelpDesk = [Roles.SuperAdmin, Roles.Admin, Roles.SupportAgent];
    private static readonly RoleDefinition[] IncidentHandlers = [Roles.SuperAdmin, Roles.Admin, Roles.SafeguardingLead];
    private static readonly RoleDefinition[] EarningsManagers = [Roles.SuperAdmin, Roles.FinanceAdmin];

    private static readonly RoleDefinition[] ReportReaders = [Roles.SuperAdmin, Roles.Admin, Roles.FinanceAdmin];

    private static readonly RoleDefinition[] TeachersManage = [Roles.SuperAdmin, Roles.Admin, Roles.SafeguardingLead];

    public static readonly IReadOnlyList<EndpointExpectation> Rows =
    [
        // Platform
        Public(AnyMethod, "/health/live"),
        Public(AnyMethod, "/health/ready"),

        // API reference (mapped only where Api:ExposeDocs is on; never in Production)
        Public("GET", "/openapi/{documentName}.json", "/openapi/v1.json"),
        Public("GET", "/scalar/{documentName?}", "/scalar/v1"),
        Public("GET", "/scalar/scalar.js"),
        Public("GET", "/scalar/scalar.aspnetcore.js"),
        Public("GET", "/scalar/favicon.svg"),

        Public("GET", "/api/v1/features"),
        Staff(AnyMethod, "/admin/jobs/{**path}", "/admin/jobs", [Roles.SuperAdmin]),

        // Admin: feature flags
        Staff("GET", "/api/v1/admin/feature-flags/", "/api/v1/admin/feature-flags", [Roles.SuperAdmin]),
        Staff("PUT", "/api/v1/admin/feature-flags/{key}", "/api/v1/admin/feature-flags/support", [Roles.SuperAdmin], body: new { enabled = true }),

        // Admin: settings, organisation, maintenance and wording (P10.1). Bodies are invalid, so nothing changes.
        Public("GET", "/api/v1/organisation"),
        Public("GET", "/api/v1/maintenance"),
        Staff("GET", "/api/v1/reports/dashboard", "/api/v1/reports/dashboard", ReportReaders),
        Staff("GET", "/api/v1/reports/learners", "/api/v1/reports/learners?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/learners/csv", "/api/v1/reports/learners/csv?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/teachers", "/api/v1/reports/teachers?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/teachers/csv", "/api/v1/reports/teachers/csv?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/content", "/api/v1/reports/content?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/content/csv", "/api/v1/reports/content/csv?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/assessments", "/api/v1/reports/assessments?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/assessments/csv", "/api/v1/reports/assessments/csv?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/classes", "/api/v1/reports/classes?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/classes/csv", "/api/v1/reports/classes/csv?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/subscriptions", "/api/v1/reports/subscriptions?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/subscriptions/csv", "/api/v1/reports/subscriptions/csv?from=2026-12-01&to=2026-12-02", ReportReaders),
        Staff("GET", "/api/v1/reports/payments", "/api/v1/reports/payments?from=2026-12-01&to=2026-12-02", PaymentCheckers),
        Staff("GET", "/api/v1/reports/payments/csv", "/api/v1/reports/payments/csv?from=2026-12-01&to=2026-12-02", PaymentCheckers),
        Staff("GET", "/api/v1/reports/counties", "/api/v1/reports/counties", ReportReaders),
        Staff("GET", "/api/v1/reports/counties/csv", "/api/v1/reports/counties/csv", ReportReaders),
        Staff("GET", "/api/v1/reports/coverage", "/api/v1/reports/coverage", ReportReaders),
        Staff("GET", "/api/v1/reports/coverage/csv", "/api/v1/reports/coverage/csv", ReportReaders),
        Staff("GET", "/api/v1/reports/service-levels", "/api/v1/reports/service-levels", ReportReaders),
        Staff("GET", "/api/v1/reports/exports/", "/api/v1/reports/exports", ReportReaders),
        Staff("POST", "/api/v1/reports/exports/", "/api/v1/reports/exports", ReportReaders, body: new { kind = "Classes", from = "2026-12-02", to = "2026-12-01" }),
        Staff("GET", "/api/v1/reports/exports/{id:guid}/file", "/api/v1/reports/exports/00000000-0000-0000-0000-000000000001/file", ReportReaders),
        Staff("GET", "/api/v1/admin/settings/", "/api/v1/admin/settings", StaffManage),
        Staff("PUT", "/api/v1/admin/settings/{key}", "/api/v1/admin/settings/payments.invoice_days", StaffManage, body: new { value = 0 }),
        Staff("DELETE", "/api/v1/admin/settings/{key}", "/api/v1/admin/settings/unknown", StaffManage),
        Staff("GET", "/api/v1/admin/organisation/", "/api/v1/admin/organisation", StaffManage),
        Staff("PUT", "/api/v1/admin/organisation/", "/api/v1/admin/organisation", StaffManage, body: new { name = "" }),
        Staff("GET", "/api/v1/admin/maintenance/", "/api/v1/admin/maintenance", [Roles.SuperAdmin]),
        Staff("PUT", "/api/v1/admin/maintenance/", "/api/v1/admin/maintenance", [Roles.SuperAdmin], body: new { active = true, message = "" }),
        Staff("GET", "/api/v1/admin/notification-templates/", "/api/v1/admin/notification-templates", StaffManage),
        Staff("PUT", "/api/v1/admin/notification-templates/{code}", "/api/v1/admin/notification-templates/support.reply", StaffManage, body: new { title = "", message = "" }),
        Staff("DELETE", "/api/v1/admin/notification-templates/{code}", "/api/v1/admin/notification-templates/unknown", StaffManage),
        Staff("POST", "/api/v1/admin/notification-templates/{code}/preview", "/api/v1/admin/notification-templates/support.reply/preview", StaffManage, body: new { title = "", message = "" }),

        // Authentication
        // An empty form (400): reaching validation proves the endpoint is open. Wrong passwords answer 401 by design.
        Public("POST", "/api/v1/auth/sign-in", body: new { email = "", password = "" }),
        Cookie("POST", "/api/v1/auth/refresh", System.Net.HttpStatusCode.Unauthorized),
        Cookie("POST", "/api/v1/auth/sign-out", System.Net.HttpStatusCode.NoContent),
        SignedIn("GET", "/api/v1/auth/me"),

        // Registration and email verification (empty forms: reaching validation proves the endpoint is open)
        Public("POST", "/api/v1/auth/register", body: new { }),
        Public("POST", "/api/v1/auth/verify-email", body: new { token = "" }),
        Public("POST", "/api/v1/auth/verify-email/resend", body: new { email = "" }),

        // Two-step verification (empty forms reach validation; the account endpoints act on the caller only)
        Public("POST", "/api/v1/auth/mfa/verify", body: new { challengeToken = "", code = "" }),
        Public("POST", "/api/v1/auth/mfa/setup", body: new { challengeToken = "" }),
        Public("POST", "/api/v1/auth/mfa/setup/confirm", body: new { challengeToken = "", code = "" }),
        SignedIn("GET", "/api/v1/me/mfa/", "/api/v1/me/mfa"),
        SignedIn("POST", "/api/v1/me/mfa/setup", body: new { currentPassword = "" }),
        SignedIn("POST", "/api/v1/me/mfa/setup/confirm", body: new { code = "" }),
        SignedIn("POST", "/api/v1/me/mfa/recovery-codes", body: new { code = "" }),
        SignedIn("POST", "/api/v1/me/mfa/disable", body: new { code = "" }),

        // Passwords
        Public("POST", "/api/v1/auth/password/forgot", body: new { email = "" }),
        Public("POST", "/api/v1/auth/password/reset", body: new { token = "", password = "" }),
        SignedIn("POST", "/api/v1/me/password", body: new { currentPassword = "", newPassword = "" }),

        // Account: profile, email address, devices (each acts on the caller only)
        SignedIn("PATCH", "/api/v1/me/profile", body: new { displayName = "" }),
        SignedIn("POST", "/api/v1/me/email", body: new { newEmail = "", currentPassword = "" }),
        SignedIn("GET", "/api/v1/me/sessions"),
        SignedIn("GET", "/api/v1/me/data-requests/", "/api/v1/me/data-requests"),
        SignedIn("POST", "/api/v1/me/data-requests/copy"),
        SignedIn("POST", "/api/v1/me/data-requests/deletion", body: new { learnerId = Nobody, reason = "" }),
        SignedIn("DELETE", "/api/v1/me/data-requests/{id:guid}", $"/api/v1/me/data-requests/{Nobody}"),
        SignedIn("GET", "/api/v1/me/data-requests/{id:guid}/file", $"/api/v1/me/data-requests/{Nobody}/file"),
        SignedIn("DELETE", "/api/v1/me/sessions/{id:guid}", "/api/v1/me/sessions/00000000-0000-0000-0000-000000000001"),
        SignedIn("POST", "/api/v1/me/sessions/end-others"),
        Public("POST", "/api/v1/auth/email/confirm", body: new { token = "" }),
        Public("POST", "/api/v1/auth/email/undo", body: new { token = "" }),

        // Legal documents and agreements
        Public("GET", "/api/v1/legal"),
        Public("GET", "/api/v1/legal/{kind}", "/api/v1/legal/terms"),
        Public("GET", "/api/v1/legal/{kind}/versions/{version:int}", "/api/v1/legal/terms/versions/1"),
        SignedIn("GET", "/api/v1/me/agreements"),
        SignedIn("POST", "/api/v1/me/agreements", body: new { agreements = Array.Empty<object>() }),
        Staff("GET", "/api/v1/admin/legal-documents/", "/api/v1/admin/legal-documents", [Roles.SuperAdmin]),
        Staff("POST", "/api/v1/admin/legal-documents/", "/api/v1/admin/legal-documents", [Roles.SuperAdmin], body: new { kind = "Terms", title = "", body = "" }),

        // Staff Console: users (unknown IDs answer 404 and empty forms 400 once past the permission check)
        Staff("GET", "/api/v1/admin/users/", "/api/v1/admin/users", UsersView),
        Staff("GET", "/api/v1/admin/users/{id:guid}", $"/api/v1/admin/users/{Nobody}", UsersView),
        Staff("POST", "/api/v1/admin/users/{id:guid}/suspend", $"/api/v1/admin/users/{Nobody}/suspend", [Roles.SuperAdmin, Roles.Admin], body: new { reason = "" }),
        Staff("POST", "/api/v1/admin/users/{id:guid}/reactivate", $"/api/v1/admin/users/{Nobody}/reactivate", [Roles.SuperAdmin, Roles.Admin]),
        Staff("POST", "/api/v1/admin/users/{id:guid}/roles", $"/api/v1/admin/users/{Nobody}/roles", [Roles.SuperAdmin, Roles.Admin], body: new { role = "" }),
        Staff("DELETE", "/api/v1/admin/users/{id:guid}/roles/{role}", $"/api/v1/admin/users/{Nobody}/roles/support_agent", [Roles.SuperAdmin, Roles.Admin]),
        Staff("POST", "/api/v1/admin/users/{id:guid}/two-step/reset", $"/api/v1/admin/users/{Nobody}/two-step/reset", [Roles.SuperAdmin]),

        // Staff Console: the audit trail, the history of one record, and the clean-up of old records
        Staff("GET", "/api/v1/admin/audit-logs/", "/api/v1/admin/audit-logs", StaffManage),
        Staff("GET", "/api/v1/admin/audit-logs/filters", "/api/v1/admin/audit-logs/filters", StaffManage),
        Staff("GET", "/api/v1/admin/audit-logs/{id:guid}", $"/api/v1/admin/audit-logs/{Nobody}", StaffManage),
        Staff("GET", "/api/v1/admin/teachers/{userId:guid}/audit", $"/api/v1/admin/teachers/{Nobody}/audit", [Roles.SuperAdmin, Roles.Admin, Roles.AcademicReviewer]),
        Staff("GET", "/api/v1/admin/resources/{id:guid}/audit", $"/api/v1/admin/resources/{Nobody}/audit", [Roles.SuperAdmin, Roles.Admin, Roles.AcademicReviewer]),
        Staff("GET", "/api/v1/admin/payments/{id:guid}/audit", $"/api/v1/admin/payments/{Nobody}/audit", [Roles.SuperAdmin, Roles.Admin, Roles.FinanceAdmin]),
        Staff("GET", "/api/v1/admin/retention/", "/api/v1/admin/retention", [Roles.SuperAdmin]),
        Staff("PUT", "/api/v1/admin/retention/", "/api/v1/admin/retention", [Roles.SuperAdmin], body: new { enabled = false }),

        // Staff Console: requests for a copy of one's data or for deletion
        Staff("GET", "/api/v1/admin/data-requests/", "/api/v1/admin/data-requests", StaffManage),
        Staff("GET", "/api/v1/admin/data-requests/{id:guid}", $"/api/v1/admin/data-requests/{Nobody}", StaffManage),
        Staff("POST", "/api/v1/admin/data-requests/{id:guid}/approve", $"/api/v1/admin/data-requests/{Nobody}/approve", StaffManage, body: new { guardianAgreement = (string?)null }),
        Staff("POST", "/api/v1/admin/data-requests/{id:guid}/refuse", $"/api/v1/admin/data-requests/{Nobody}/refuse", StaffManage, body: new { reason = "" }),

        // Staff Console: security events
        Staff("GET", "/api/v1/admin/security-events/", "/api/v1/admin/security-events", StaffManage),
        Staff("GET", "/api/v1/admin/security-events/types", "/api/v1/admin/security-events/types", StaffManage),

        // Staff Console: staff, departments and invitations
        Staff("GET", "/api/v1/admin/departments", "/api/v1/admin/departments", StaffManage),
        Staff("POST", "/api/v1/admin/departments", "/api/v1/admin/departments", StaffManage, body: new { name = "" }),
        Staff("PATCH", "/api/v1/admin/departments/{id:guid}", $"/api/v1/admin/departments/{Nobody}", StaffManage, body: new { name = "" }),
        Staff("GET", "/api/v1/admin/staff", "/api/v1/admin/staff", StaffManage),
        Staff("PATCH", "/api/v1/admin/staff/{userId:guid}", $"/api/v1/admin/staff/{Nobody}", StaffManage, body: new { departmentId = (Guid?)null, jobTitle = (string?)null }),
        Staff("GET", "/api/v1/admin/staff/invitations", "/api/v1/admin/staff/invitations", StaffManage),
        Staff("POST", "/api/v1/admin/staff/invitations", "/api/v1/admin/staff/invitations", StaffManage, body: new { email = "", displayName = "", roles = Array.Empty<string>() }),
        Staff("POST", "/api/v1/admin/staff/invitations/{id:guid}/resend", $"/api/v1/admin/staff/invitations/{Nobody}/resend", StaffManage),
        Staff("POST", "/api/v1/admin/staff/invitations/{id:guid}/revoke", $"/api/v1/admin/staff/invitations/{Nobody}/revoke", StaffManage),
        Public("POST", "/api/v1/auth/invitation/", "/api/v1/auth/invitation", body: new { token = "" }),
        Public("POST", "/api/v1/auth/invitation/accept", body: new { token = "", password = "" }),

        // People: reference lists (public) and the caller's own learner or guardian details
        Public("GET", "/api/v1/reference"),
        Staff("GET", "/api/v1/me/learner-profile/", "/api/v1/me/learner-profile", [Roles.Learner]),
        Staff("PUT", "/api/v1/me/learner-profile/", "/api/v1/me/learner-profile", [Roles.Learner], body: new { }),
        Staff("GET", "/api/v1/me/guardian-profile/", "/api/v1/me/guardian-profile", [Roles.Guardian]),
        Staff("PUT", "/api/v1/me/guardian-profile/", "/api/v1/me/guardian-profile", [Roles.Guardian], body: new { }),

        // People: learner-guardian links
        Staff("GET", "/api/v1/me/linked-learners/", "/api/v1/me/linked-learners", [Roles.Guardian]),
        Staff("POST", "/api/v1/me/linked-learners/invitations", "/api/v1/me/linked-learners/invitations", [Roles.Guardian], body: new { email = "" }),
        Staff("PATCH", "/api/v1/me/linked-learners/{id:guid}", $"/api/v1/me/linked-learners/{Nobody}", [Roles.Guardian], body: new { relationship = "Mother", isPrimaryPayer = false }),
        Staff("DELETE", "/api/v1/me/linked-learners/{id:guid}", $"/api/v1/me/linked-learners/{Nobody}", [Roles.Guardian]),
        Staff("GET", "/api/v1/me/guardians/", "/api/v1/me/guardians", [Roles.Learner]),
        Staff("POST", "/api/v1/me/guardians/invitations", "/api/v1/me/guardians/invitations", [Roles.Learner], body: new { email = "" }),
        Staff("PUT", "/api/v1/me/guardians/{id:guid}/visibility", $"/api/v1/me/guardians/{Nobody}/visibility", [Roles.Learner], body: new { progress = true, attendance = true, payments = true }),
        Staff("DELETE", "/api/v1/me/guardians/{id:guid}", $"/api/v1/me/guardians/{Nobody}", [Roles.Learner]),
        SignedIn("POST", "/api/v1/links/preview", body: new { token = "" }),
        SignedIn("POST", "/api/v1/links/accept", body: new { token = "" }),

        // People: applications to teach
        Staff("GET", "/api/v1/me/teacher-application/", "/api/v1/me/teacher-application", [Roles.Teacher]),
        Staff("PUT", "/api/v1/me/teacher-application/details", "/api/v1/me/teacher-application/details", [Roles.Teacher], body: new { }),
        Staff("PUT", "/api/v1/me/teacher-application/competences", "/api/v1/me/teacher-application/competences", [Roles.Teacher], body: new { competences = Array.Empty<object>() }),
        Staff("POST", "/api/v1/me/teacher-application/documents", "/api/v1/me/teacher-application/documents", [Roles.Teacher], body: FormUpload.Instance),
        Staff("DELETE", "/api/v1/me/teacher-application/documents/{id:guid}", $"/api/v1/me/teacher-application/documents/{Nobody}", [Roles.Teacher]),
        Staff("POST", "/api/v1/me/teacher-application/submit", "/api/v1/me/teacher-application/submit", [Roles.Teacher], body: new { declaration = false }),
        Staff("POST", "/api/v1/me/teacher-application/agreement", "/api/v1/me/teacher-application/agreement", [Roles.Teacher], body: new { version = 1 }),
        Staff("GET", "/api/v1/admin/teachers/{userId:guid}", $"/api/v1/admin/teachers/{Nobody}", TeachersManage),
        Staff("POST", "/api/v1/admin/teachers/{userId:guid}/standing", $"/api/v1/admin/teachers/{Nobody}/standing", TeachersManage, body: new { action = "Suspend", reason = "x" }),
        Staff("GET", "/api/v1/admin/teacher-applications/", "/api/v1/admin/teacher-applications", Reviewers),
        Staff("GET", "/api/v1/admin/teacher-applications/{applicationId:guid}", $"/api/v1/admin/teacher-applications/{Nobody}", Reviewers),
        Staff("POST", "/api/v1/admin/teacher-applications/{applicationId:guid}/assign", $"/api/v1/admin/teacher-applications/{Nobody}/assign", Reviewers),
        Staff("PUT", "/api/v1/admin/teacher-applications/{applicationId:guid}/documents/{documentId:guid}/review", $"/api/v1/admin/teacher-applications/{Nobody}/documents/{Nobody}/review", Reviewers, body: new { accepted = true }),
        Staff("PUT", "/api/v1/admin/teacher-applications/{applicationId:guid}/checklist", $"/api/v1/admin/teacher-applications/{Nobody}/checklist", Reviewers, body: new { checks = Array.Empty<string>() }),
        Staff("POST", "/api/v1/admin/teacher-applications/{applicationId:guid}/notes", $"/api/v1/admin/teacher-applications/{Nobody}/notes", Reviewers, body: new { text = "x" }),
        Staff("PUT", "/api/v1/admin/teacher-applications/{applicationId:guid}/interview", $"/api/v1/admin/teacher-applications/{Nobody}/interview", Reviewers, body: new { at = "2030-01-01T09:00:00Z", meetLink = "" }),
        Staff("POST", "/api/v1/admin/teacher-applications/{applicationId:guid}/decision", $"/api/v1/admin/teacher-applications/{Nobody}/decision", Reviewers, body: new { decision = "Approve", note = "x" }),
        Staff("GET", "/api/v1/admin/teacher-applications/{applicationId:guid}/documents/{documentId:guid}/file", $"/api/v1/admin/teacher-applications/{Nobody}/documents/{Nobody}/file", Reviewers),

        // Academic: curriculum
        Public("GET", "/api/v1/curriculum/grades/{grade:int}/subjects/{code}", $"/api/v1/curriculum/grades/7/subjects/english"),
        Public("GET", "/api/v1/library/resources/{id:guid}", $"/api/v1/library/resources/{Nobody}"),
        Public("GET", "/api/v1/library/search", "/api/v1/library/search"),
        Public("GET", "/api/v1/plans", "/api/v1/plans"),
        Public("GET", "/api/v1/store/products", "/api/v1/store/products"),
        Public("GET", "/api/v1/store/facets", "/api/v1/store/facets"),
        Public("GET", "/api/v1/store/sitemap", "/api/v1/store/sitemap"),
        Public("GET", "/api/v1/files/purchases/{token}", "/api/v1/files/purchases/not-a-token"),
        Public("GET", "/api/v1/store/products/{slug}", "/api/v1/store/products/no-such-product"),
        Public("GET", "/api/v1/store/products/{slug}/papers/{paperId:guid}/preview-link", $"/api/v1/store/products/no-such-product/papers/{Nobody}/preview-link"),
        Public("GET", "/api/v1/library/lists/{list}", "/api/v1/library/lists/Recent"),
        Public("GET", "/api/v1/library/resources/{id:guid}/file-link", $"/api/v1/library/resources/{Nobody}/file-link"),
        Public("GET", "/api/v1/files/resources/{token}", "/api/v1/files/resources/not-a-link"),
        Staff("GET", "/api/v1/admin/curriculum/", "/api/v1/admin/curriculum", CurriculumManage),
        Staff("POST", "/api/v1/admin/curriculum/levels", "/api/v1/admin/curriculum/levels", CurriculumManage, body: new { code = "", name = "" }),
        Staff("POST", "/api/v1/admin/curriculum/grades", "/api/v1/admin/curriculum/grades", CurriculumManage, body: new { number = 0, name = "", levelCode = "" }),
        Staff("POST", "/api/v1/admin/curriculum/subjects", "/api/v1/admin/curriculum/subjects", CurriculumManage, body: new { code = "", name = "" }),
        Staff("PATCH", "/api/v1/admin/curriculum/{kind}/{key}", "/api/v1/admin/curriculum/subjects/no_such_subject", CurriculumManage, body: new { }),
        Staff("PUT", "/api/v1/admin/curriculum/grades/{grade:int}/subjects/{code}", "/api/v1/admin/curriculum/grades/99/subjects/no_such", CurriculumManage, body: new { offered = true }),
        Staff("GET", "/api/v1/admin/curriculum/grades/{grade:int}/subjects/{code}", "/api/v1/admin/curriculum/grades/7/subjects/english", CurriculumManage),
        Staff("POST", "/api/v1/admin/curriculum/grades/{grade:int}/subjects/{code}/strands", "/api/v1/admin/curriculum/grades/99/subjects/no_such/strands", CurriculumManage, body: new { number = "1.0", name = "x" }),
        Staff("PATCH", "/api/v1/admin/curriculum/strands/{id:guid}", $"/api/v1/admin/curriculum/strands/{Nobody}", CurriculumManage, body: new { }),
        Staff("POST", "/api/v1/admin/curriculum/strands/{id:guid}/sub-strands", $"/api/v1/admin/curriculum/strands/{Nobody}/sub-strands", CurriculumManage, body: new { number = "1.1", name = "x" }),
        Staff("PATCH", "/api/v1/admin/curriculum/sub-strands/{id:guid}", $"/api/v1/admin/curriculum/sub-strands/{Nobody}", CurriculumManage, body: new { setLessons = false }),
        Staff("POST", "/api/v1/admin/curriculum/sub-strands/{id:guid}/outcomes", $"/api/v1/admin/curriculum/sub-strands/{Nobody}/outcomes", CurriculumManage, body: new { text = "x" }),
        Staff("PATCH", "/api/v1/admin/curriculum/outcomes/{id:guid}", $"/api/v1/admin/curriculum/outcomes/{Nobody}", CurriculumManage, body: new { }),
        Staff("GET", "/api/v1/admin/curriculum/spreadsheet/template", "/api/v1/admin/curriculum/spreadsheet/template", CurriculumManage),
        Staff("GET", "/api/v1/admin/curriculum/spreadsheet/export", "/api/v1/admin/curriculum/spreadsheet/export", CurriculumManage),
        Staff("POST", "/api/v1/admin/curriculum/import/preview", "/api/v1/admin/curriculum/import/preview", CurriculumManage, body: FormUpload.Instance),
        Staff("POST", "/api/v1/admin/curriculum/import/apply", "/api/v1/admin/curriculum/import/apply", CurriculumManage, body: FormUpload.Instance),
        Staff("GET", "/api/v1/admin/curriculum/versions", "/api/v1/admin/curriculum/versions", CurriculumManage),
        Staff("PUT", "/api/v1/admin/curriculum/order", "/api/v1/admin/curriculum/order", CurriculumManage, body: new { kind = "Strand", parentId = Nobody, ids = Array.Empty<Guid>() }),

        Staff("GET", "/api/v1/me/resources/", "/api/v1/me/resources", [Roles.Teacher]),
        Staff("POST", "/api/v1/me/resources/", "/api/v1/me/resources", [Roles.Teacher], body: new { type = "Notes", title = "" }),
        Staff("GET", "/api/v1/me/resources/{id:guid}", $"/api/v1/me/resources/{Nobody}", [Roles.Teacher]),
        Staff("PUT", "/api/v1/me/resources/{id:guid}", $"/api/v1/me/resources/{Nobody}", [Roles.Teacher], body: new { type = "Notes", title = "" }),
        Staff("PUT", "/api/v1/me/resources/{id:guid}/classification", $"/api/v1/me/resources/{Nobody}/classification", [Roles.Teacher], body: new { }),
        Staff("POST", "/api/v1/me/resources/{id:guid}/archive", $"/api/v1/me/resources/{Nobody}/archive", [Roles.Teacher]),
        Staff("GET", "/api/v1/admin/resources/", "/api/v1/admin/resources", ContentManage),
        Staff("POST", "/api/v1/admin/resources/", "/api/v1/admin/resources", ContentManage, body: new { type = "Notes", title = "" }),
        Staff("GET", "/api/v1/admin/resources/{id:guid}", $"/api/v1/admin/resources/{Nobody}", ContentManage),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}", $"/api/v1/admin/resources/{Nobody}", ContentManage, body: new { type = "Notes", title = "" }),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}/classification", $"/api/v1/admin/resources/{Nobody}/classification", ContentManage, body: new { }),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/archive", $"/api/v1/admin/resources/{Nobody}/archive", ContentManage),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}/licence", $"/api/v1/admin/resources/{Nobody}/licence", ContentManage, body: new { type = "PhronesisOriginal", rightsHolder = "" }),
        Staff("POST", "/api/v1/me/resources/{id:guid}/submit", $"/api/v1/me/resources/{Nobody}/submit", [Roles.Teacher], body: new { }),
        Staff("POST", "/api/v1/me/resources/{id:guid}/versions", $"/api/v1/me/resources/{Nobody}/versions", [Roles.Teacher]),
        Staff("POST", "/api/v1/me/resources/{id:guid}/comments", $"/api/v1/me/resources/{Nobody}/comments", [Roles.Teacher], body: new { body = "" }),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/submit", $"/api/v1/admin/resources/{Nobody}/submit", ContentManage, body: new { }),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/versions", $"/api/v1/admin/resources/{Nobody}/versions", ContentManage),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/comments", $"/api/v1/admin/resources/{Nobody}/comments", ContentManage, body: new { body = "" }),
        Staff("POST", "/api/v1/admin/class-questions/{questionId:guid}/moderation", $"/api/v1/admin/class-questions/{Nobody}/moderation", [Roles.SuperAdmin, Roles.Admin, Roles.SafeguardingLead], body: new { action = "Hide", reason = "x" }),
        Staff("POST", "/api/v1/admin/class-questions/{questionId:guid}/answers/{answerId:guid}/moderation", $"/api/v1/admin/class-questions/{Nobody}/answers/{Nobody}/moderation", [Roles.SuperAdmin, Roles.Admin, Roles.SafeguardingLead], body: new { action = "Hide", reason = "x" }),
        Staff("POST", "/api/v1/me/resources/{id:guid}/co-authors", $"/api/v1/me/resources/{Nobody}/co-authors", [Roles.Teacher], body: new { email = "a@b.co" }),
        Staff("DELETE", "/api/v1/me/resources/{id:guid}/co-authors/{userId:guid}", $"/api/v1/me/resources/{Nobody}/co-authors/{Nobody}", [Roles.Teacher]),
        Staff("GET", "/api/v1/me/resources/{id:guid}/contributions", $"/api/v1/me/resources/{Nobody}/contributions", [Roles.Teacher]),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/co-authors", $"/api/v1/admin/resources/{Nobody}/co-authors", ContentManage, body: new { email = "a@b.co" }),
        Staff("DELETE", "/api/v1/admin/resources/{id:guid}/co-authors/{userId:guid}", $"/api/v1/admin/resources/{Nobody}/co-authors/{Nobody}", ContentManage),
        Staff("GET", "/api/v1/admin/resources/{id:guid}/contributions", $"/api/v1/admin/resources/{Nobody}/contributions", ContentManage),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/publish", $"/api/v1/admin/resources/{Nobody}/publish", ContentManage, body: new { }),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/unschedule", $"/api/v1/admin/resources/{Nobody}/unschedule", ContentManage),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}/access", $"/api/v1/admin/resources/{Nobody}/access", ContentManage, body: new { access = "Premium" }),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}/featured", $"/api/v1/admin/resources/{Nobody}/featured", ContentManage, body: new { featured = true }),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}/marking-scheme", $"/api/v1/admin/resources/{Nobody}/marking-scheme", ContentManage, body: new { }),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/rights-evidence", $"/api/v1/admin/resources/{Nobody}/rights-evidence", ContentManage, body: FormUpload.Instance),
        Staff("GET", "/api/v1/admin/resources/{id:guid}/rights-evidence", $"/api/v1/admin/resources/{Nobody}/rights-evidence", ContentManage),
        Staff("PUT", "/api/v1/me/resources/{id:guid}/exam", $"/api/v1/me/resources/{Nobody}/exam", [Roles.Teacher], body: new { kind = "PastPaper", year = 2024, durationMinutes = 120, totalMarks = 100 }),
        Staff("PUT", "/api/v1/admin/resources/{id:guid}/exam", $"/api/v1/admin/resources/{Nobody}/exam", ContentManage, body: new { kind = "PastPaper", year = 2024, durationMinutes = 120, totalMarks = 100 }),
        Staff("POST", "/api/v1/me/resources/{id:guid}/file", $"/api/v1/me/resources/{Nobody}/file", [Roles.Teacher], body: FormUpload.Instance),
        Staff("GET", "/api/v1/me/resources/{id:guid}/file-link", $"/api/v1/me/resources/{Nobody}/file-link", [Roles.Teacher]),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/file", $"/api/v1/admin/resources/{Nobody}/file", ContentManage, body: FormUpload.Instance),
        Staff("GET", "/api/v1/admin/resources/{id:guid}/file-link", $"/api/v1/admin/resources/{Nobody}/file-link", ContentManage),
        Staff("GET", "/api/v1/admin/content-review/{id:guid}/file-link", $"/api/v1/admin/content-review/{Nobody}/file-link", ContentReview),
        Staff("GET", "/api/v1/me/learning/progress", "/api/v1/me/learning/progress", [Roles.Learner]),
        Staff("GET", "/api/v1/guardian/learners/{learnerId:guid}/progress", $"/api/v1/guardian/learners/{Nobody}/progress", [Roles.Guardian]),
        Staff("GET", "/api/v1/teacher/learners/", "/api/v1/teacher/learners", [Roles.Teacher]),
        Staff("GET", "/api/v1/teacher/work/", "/api/v1/teacher/work", [Roles.Teacher]),
        Staff("GET", "/api/v1/teacher/work/resources", "/api/v1/teacher/work/resources?grade=7&subject=mathematics", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/work/", "/api/v1/teacher/work", [Roles.Teacher], body: new { resourceId = Nobody, subjectCode = "mathematics", learnerIds = new[] { Nobody } }),
        Staff("DELETE", "/api/v1/teacher/work/{id:guid}", $"/api/v1/teacher/work/{Nobody}", [Roles.Teacher]),
        Staff("GET", "/api/v1/me/learning/assigned-work", "/api/v1/me/learning/assigned-work", [Roles.Learner]),
        Staff("GET", "/api/v1/teacher/learners/{learnerId:guid}/progress", $"/api/v1/teacher/learners/{Nobody}/progress", [Roles.Teacher]),
        Staff("GET", "/api/v1/admin/learners/{learnerId:guid}/progress", $"/api/v1/admin/learners/{Nobody}/progress", ProgressViewers),
        Staff("GET", "/api/v1/admin/plans/", "/api/v1/admin/plans", PlanManagers),
        Staff("POST", "/api/v1/admin/plans/", "/api/v1/admin/plans", PlanManagers, body: new { code = "x", audience = "Learner", name = "", price = 0, duration = "", entitlements = Array.Empty<object>(), sortOrder = 0 }),
        Staff("GET", "/api/v1/admin/plans/{id:guid}", $"/api/v1/admin/plans/{Nobody}", PlanManagers),
        Staff("PUT", "/api/v1/admin/plans/{id:guid}", $"/api/v1/admin/plans/{Nobody}", PlanManagers, body: new { name = "", price = 0, duration = "", entitlements = Array.Empty<object>(), sortOrder = 0 }),
        Staff("POST", "/api/v1/admin/plans/{id:guid}/offer", $"/api/v1/admin/plans/{Nobody}/offer", PlanManagers),
        Staff("POST", "/api/v1/admin/plans/{id:guid}/withdraw", $"/api/v1/admin/plans/{Nobody}/withdraw", PlanManagers),
        Staff("GET", "/api/v1/admin/store/marking-scheme-requests/", "/api/v1/admin/store/marking-scheme-requests", SchemeReviewers),
        Staff("POST", "/api/v1/admin/store/marking-scheme-requests/{id:guid}/approve", $"/api/v1/admin/store/marking-scheme-requests/{Nobody}/approve", SchemeReviewers),
        Staff("POST", "/api/v1/admin/store/marking-scheme-requests/{id:guid}/decline", $"/api/v1/admin/store/marking-scheme-requests/{Nobody}/decline", SchemeReviewers, body: new { reason = "x" }),
        Staff("GET", "/api/v1/admin/store/products", "/api/v1/admin/store/products", StoreManagers),
        Staff("POST", "/api/v1/admin/store/products", "/api/v1/admin/store/products", StoreManagers, body: new { title = "", kind = "Paper", paperIds = Array.Empty<Guid>(), price = 0 }),
        Staff("GET", "/api/v1/admin/store/products/{id:guid}", $"/api/v1/admin/store/products/{Nobody}", StoreManagers),
        Staff("PUT", "/api/v1/admin/store/products/{id:guid}", $"/api/v1/admin/store/products/{Nobody}", StoreManagers, body: new { title = "", kind = "Paper", paperIds = Array.Empty<Guid>(), price = 0 }),
        Staff("POST", "/api/v1/admin/store/products/{id:guid}/list", $"/api/v1/admin/store/products/{Nobody}/list", StoreManagers),
        Staff("POST", "/api/v1/admin/store/products/{id:guid}/unlist", $"/api/v1/admin/store/products/{Nobody}/unlist", StoreManagers),
        Staff("POST", "/api/v1/admin/store/products/{id:guid}/retire", $"/api/v1/admin/store/products/{Nobody}/retire", StoreManagers),
        Staff("POST", "/api/v1/admin/store/products/{id:guid}/feature", $"/api/v1/admin/store/products/{Nobody}/feature", StoreManagers),
        Staff("POST", "/api/v1/admin/store/products/{id:guid}/unfeature", $"/api/v1/admin/store/products/{Nobody}/unfeature", StoreManagers),
        Staff("GET", "/api/v1/admin/store/papers", "/api/v1/admin/store/papers", StoreManagers),
        Staff("GET", "/api/v1/admin/store/sales", "/api/v1/admin/store/sales", StoreManagers),
        Staff("GET", "/api/v1/admin/store/downloads", "/api/v1/admin/store/downloads", StoreManagers),
        Staff("GET", "/api/v1/admin/store/report", "/api/v1/admin/store/report?from=2026-01-01&to=2026-01-31", StoreManagers),
        Staff("GET", "/api/v1/admin/store/report/sales.csv", "/api/v1/admin/store/report/sales.csv?from=2026-01-01&to=2026-01-31", StoreManagers),
        Staff("GET", "/api/v1/admin/classes/", "/api/v1/admin/classes", ClassManagers),
        Staff("POST", "/api/v1/admin/classes/", "/api/v1/admin/classes", ClassManagers, body: new { kind = "Group", title = "", grade = 0, subjectCode = "", capacity = 0, durationMinutes = 0 }),
        Staff("GET", "/api/v1/admin/classes/materials", "/api/v1/admin/classes/materials", ClassManagers),
        Staff("GET", "/api/v1/admin/classes/teachers", "/api/v1/admin/classes/teachers?grade=7&subject=mathematics", ClassManagers),
        Staff("GET", "/api/v1/admin/classes/{id:guid}", $"/api/v1/admin/classes/{Nobody}", ClassManagers),
        Staff("PUT", "/api/v1/admin/classes/{id:guid}", $"/api/v1/admin/classes/{Nobody}", ClassManagers, body: new { kind = "Group", title = "", grade = 0, subjectCode = "", capacity = 0, durationMinutes = 0 }),
        Staff("POST", "/api/v1/admin/classes/{id:guid}/publish", $"/api/v1/admin/classes/{Nobody}/publish", ClassManagers),
        Staff("POST", "/api/v1/admin/classes/{id:guid}/unpublish", $"/api/v1/admin/classes/{Nobody}/unpublish", ClassManagers),
        Staff("POST", "/api/v1/admin/classes/{id:guid}/archive", $"/api/v1/admin/classes/{Nobody}/archive", ClassManagers),
        Staff("GET", "/api/v1/teacher/classes/", "/api/v1/teacher/classes", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/classes/", "/api/v1/teacher/classes", [Roles.Teacher], body: new { title = "", grade = 0, subjectCode = "", durationMinutes = 0 }),
        Staff("GET", "/api/v1/teacher/classes/materials", "/api/v1/teacher/classes/materials", [Roles.Teacher]),
        Staff("GET", "/api/v1/teacher/classes/{id:guid}", $"/api/v1/teacher/classes/{Nobody}", [Roles.Teacher]),
        Staff("PUT", "/api/v1/teacher/classes/{id:guid}", $"/api/v1/teacher/classes/{Nobody}", [Roles.Teacher], body: new { title = "", grade = 0, subjectCode = "", durationMinutes = 0 }),
        Staff("POST", "/api/v1/teacher/classes/{id:guid}/publish", $"/api/v1/teacher/classes/{Nobody}/publish", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/classes/{id:guid}/unpublish", $"/api/v1/teacher/classes/{Nobody}/unpublish", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/classes/{id:guid}/archive", $"/api/v1/teacher/classes/{Nobody}/archive", [Roles.Teacher]),
        SignedIn("GET", "/api/v1/classes/", "/api/v1/classes"),
        SignedIn("GET", "/api/v1/classes/{id:guid}", $"/api/v1/classes/{Nobody}"),
        Staff("GET", "/api/v1/teacher/availability/", "/api/v1/teacher/availability", [Roles.Teacher]),
        Staff("PUT", "/api/v1/teacher/availability/weekly", "/api/v1/teacher/availability/weekly", [Roles.Teacher], body: new { minNoticeHours = 12, horizonDays = 28 }),
        Staff("PUT", "/api/v1/teacher/availability/dates/{date}", "/api/v1/teacher/availability/dates/2026-12-31", [Roles.Teacher], body: new { }),
        Staff("DELETE", "/api/v1/teacher/availability/dates/{date}", "/api/v1/teacher/availability/dates/2026-12-31", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/availability/blocks", "/api/v1/teacher/availability/blocks", [Roles.Teacher], body: new { startsAt = "2026-12-31T08:00:00+03:00", endsAt = "2026-12-31T09:00:00+03:00" }),
        Staff("DELETE", "/api/v1/teacher/availability/blocks/{id:guid}", $"/api/v1/teacher/availability/blocks/{Nobody}", [Roles.Teacher]),
        Staff("GET", "/api/v1/admin/classes/teachers/{teacherUserId:guid}/availability", $"/api/v1/admin/classes/teachers/{Nobody}/availability", ClassManagers),
        SignedIn("GET", "/api/v1/classes/{id:guid}/times", $"/api/v1/classes/{Nobody}/times"),
        Staff("GET", "/api/v1/admin/classes/{id:guid}/sessions/", $"/api/v1/admin/classes/{Nobody}/sessions", ClassManagers),
        Staff("POST", "/api/v1/admin/classes/{id:guid}/sessions/", $"/api/v1/admin/classes/{Nobody}/sessions", ClassManagers, body: new { startsAt = "2027-01-04T16:00:00+03:00" }),
        SignedIn("GET", "/api/v1/classes/{id:guid}/sessions", $"/api/v1/classes/{Nobody}/sessions"),
        SignedIn("POST", "/api/v1/classes/{id:guid}/bookings", $"/api/v1/classes/{Nobody}/bookings", body: new { }),
        SignedIn("GET", "/api/v1/classes/{id:guid}/questions/", $"/api/v1/classes/{Nobody}/questions/"),
        SignedIn("POST", "/api/v1/classes/{id:guid}/questions/", $"/api/v1/classes/{Nobody}/questions/", body: new { body = "x" }),
        SignedIn("POST", "/api/v1/classes/{id:guid}/questions/{questionId:guid}/answers", $"/api/v1/classes/{Nobody}/questions/{Nobody}/answers", body: new { body = "x" }),
        SignedIn("GET", "/api/v1/me/class-bookings"),
        SignedIn("GET", "/api/v1/me/notifications/", "/api/v1/me/notifications"),
        SignedIn("GET", "/api/v1/me/notifications/unread-count"),
        SignedIn("POST", "/api/v1/me/notifications/{id:guid}/read", $"/api/v1/me/notifications/{Nobody}/read"),
        SignedIn("POST", "/api/v1/me/notifications/read-all"),
        SignedIn("GET", "/api/v1/me/notification-preferences/", "/api/v1/me/notification-preferences"),
        SignedIn("PUT", "/api/v1/me/notification-preferences/", "/api/v1/me/notification-preferences", body: new { topics = Array.Empty<object>() }),
        SignedIn("GET", "/api/v1/me/announcements/", "/api/v1/me/announcements"),
        SignedIn("POST", "/api/v1/me/support-tickets/", "/api/v1/me/support-tickets", body: FormUpload.Instance),
        SignedIn("GET", "/api/v1/me/support-tickets/", "/api/v1/me/support-tickets"),
        SignedIn("GET", "/api/v1/me/support-tickets/{id:guid}", $"/api/v1/me/support-tickets/{Nobody}"),
        SignedIn("POST", "/api/v1/me/support-tickets/{id:guid}/messages", $"/api/v1/me/support-tickets/{Nobody}/messages", body: FormUpload.Instance),
        SignedIn("POST", "/api/v1/me/support-tickets/{id:guid}/close", $"/api/v1/me/support-tickets/{Nobody}/close"),
        SignedIn("POST", "/api/v1/me/support-tickets/{id:guid}/rating", $"/api/v1/me/support-tickets/{Nobody}/rating", body: new { rating = 5 }),
        SignedIn("GET", "/api/v1/me/support-tickets/{id:guid}/attachments/{attachmentId:guid}", $"/api/v1/me/support-tickets/{Nobody}/attachments/{Nobody}"),
        Staff("GET", "/api/v1/admin/support-tickets/", "/api/v1/admin/support-tickets", HelpDesk),
        Staff("GET", "/api/v1/admin/support-tickets/agents", "/api/v1/admin/support-tickets/agents", HelpDesk),
        Staff("GET", "/api/v1/admin/support-tickets/{id:guid}", $"/api/v1/admin/support-tickets/{Nobody}", HelpDesk),
        Staff("POST", "/api/v1/admin/support-tickets/{id:guid}/messages", $"/api/v1/admin/support-tickets/{Nobody}/messages", HelpDesk, body: FormUpload.Instance),
        Staff("POST", "/api/v1/admin/support-tickets/{id:guid}/assign", $"/api/v1/admin/support-tickets/{Nobody}/assign", HelpDesk, body: new { }),
        Staff("PUT", "/api/v1/admin/support-tickets/{id:guid}/triage", $"/api/v1/admin/support-tickets/{Nobody}/triage", HelpDesk, body: new { category = "Other", priority = "Low" }),
        Staff("POST", "/api/v1/admin/support-tickets/{id:guid}/escalate", $"/api/v1/admin/support-tickets/{Nobody}/escalate", HelpDesk, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/support-tickets/{id:guid}/resolve", $"/api/v1/admin/support-tickets/{Nobody}/resolve", HelpDesk),
        Staff("POST", "/api/v1/admin/support-tickets/{id:guid}/reopen", $"/api/v1/admin/support-tickets/{Nobody}/reopen", HelpDesk),
        Staff("GET", "/api/v1/admin/support-tickets/{id:guid}/attachments/{attachmentId:guid}", $"/api/v1/admin/support-tickets/{Nobody}/attachments/{Nobody}", HelpDesk),
        SignedIn("POST", "/api/v1/me/announcements/{id:guid}/read", $"/api/v1/me/announcements/{Nobody}/read"),
        Staff("GET", "/api/v1/admin/announcements/", "/api/v1/admin/announcements", ClassManagers),
        Staff("POST", "/api/v1/admin/announcements/", "/api/v1/admin/announcements", ClassManagers, body: new { title = "", body = "" }),
        Staff("POST", "/api/v1/admin/announcements/audience", "/api/v1/admin/announcements/audience", ClassManagers, body: new { }),
        Staff("GET", "/api/v1/admin/announcements/{id:guid}", $"/api/v1/admin/announcements/{Nobody}", ClassManagers),
        Staff("PUT", "/api/v1/admin/announcements/{id:guid}", $"/api/v1/admin/announcements/{Nobody}", ClassManagers, body: new { title = "", body = "" }),
        Staff("POST", "/api/v1/admin/announcements/{id:guid}/publish", $"/api/v1/admin/announcements/{Nobody}/publish", ClassManagers, body: new { }),
        Staff("POST", "/api/v1/admin/announcements/{id:guid}/withdraw", $"/api/v1/admin/announcements/{Nobody}/withdraw", ClassManagers),
        Staff("GET", "/api/v1/teacher/bookings/", "/api/v1/teacher/bookings", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/bookings/{id:guid}/confirm", $"/api/v1/teacher/bookings/{Nobody}/confirm", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/bookings/{id:guid}/decline", $"/api/v1/teacher/bookings/{Nobody}/decline", [Roles.Teacher], body: new { reason = "x" }),
        Staff("GET", "/api/v1/admin/classes/{id:guid}/sessions/{sessionId:guid}/bookings", $"/api/v1/admin/classes/{Nobody}/sessions/{Nobody}/bookings", ClassManagers),
        Staff("POST", "/api/v1/admin/classes/{id:guid}/sessions/{sessionId:guid}/move", $"/api/v1/admin/classes/{Nobody}/sessions/{Nobody}/move", ClassManagers, body: new { startsAt = "2027-01-04T16:00:00+03:00" }),
        Staff("POST", "/api/v1/admin/classes/{id:guid}/sessions/{sessionId:guid}/cancel", $"/api/v1/admin/classes/{Nobody}/sessions/{Nobody}/cancel", ClassManagers, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/class-bookings/{id:guid}/cancel", $"/api/v1/admin/class-bookings/{Nobody}/cancel", ClassManagers, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/class-bookings/{id:guid}/reschedule", $"/api/v1/admin/class-bookings/{Nobody}/reschedule", ClassManagers, body: new { }),
        Staff("GET", "/api/v1/teacher/sessions/", "/api/v1/teacher/sessions", [Roles.Teacher]),
        Staff("PUT", "/api/v1/teacher/sessions/{id:guid}/meet-link", $"/api/v1/teacher/sessions/{Nobody}/meet-link", [Roles.Teacher], body: new { meetLink = "https://meet.google.com/abc-defg-hij" }),
        Staff("PUT", "/api/v1/admin/classes/{id:guid}/sessions/{sessionId:guid}/meet-link", $"/api/v1/admin/classes/{Nobody}/sessions/{Nobody}/meet-link", ClassManagers, body: new { meetLink = "https://meet.google.com/abc-defg-hij" }),
        Staff("GET", "/api/v1/teacher/sessions/{id:guid}/", $"/api/v1/teacher/sessions/{Nobody}", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/sessions/{id:guid}/join", $"/api/v1/teacher/sessions/{Nobody}/join", [Roles.Teacher]),
        Staff("POST", "/api/v1/teacher/sessions/{id:guid}/attendance", $"/api/v1/teacher/sessions/{Nobody}/attendance", [Roles.Teacher], body: new { marks = new[] { new { bookingId = Nobody, attendance = "Present" } } }),
        Staff("PUT", "/api/v1/teacher/sessions/{id:guid}/notes", $"/api/v1/teacher/sessions/{Nobody}/notes", [Roles.Teacher], body: new { notes = "x" }),
        Staff("POST", "/api/v1/teacher/sessions/{id:guid}/concerns", $"/api/v1/teacher/sessions/{Nobody}/concerns", [Roles.Teacher], body: new { description = "x" }),
        SignedIn("POST", "/api/v1/me/concerns", "/api/v1/me/concerns", body: new { subject = "Person", subjectId = Nobody, description = "x", inDanger = false }),
        SignedIn("GET", "/api/v1/me/concerns", "/api/v1/me/concerns"),
        SignedIn("GET", "/api/v1/me/restrictions", "/api/v1/me/restrictions"),
        SignedIn("GET", "/api/v1/me/blocked-teachers", "/api/v1/me/blocked-teachers"),
        SignedIn("POST", "/api/v1/me/blocked-teachers", "/api/v1/me/blocked-teachers", body: new { teacherUserId = Nobody }),
        SignedIn("DELETE", "/api/v1/me/blocked-teachers/{id:guid}", $"/api/v1/me/blocked-teachers/{Nobody}"),
        Staff("GET", "/api/v1/admin/concerns/", "/api/v1/admin/concerns", IncidentHandlers),
        Staff("GET", "/api/v1/admin/concerns/handlers", "/api/v1/admin/concerns/handlers", IncidentHandlers),
        Staff("GET", "/api/v1/admin/concerns/{id:guid}", $"/api/v1/admin/concerns/{Nobody}", IncidentHandlers),
        Staff("POST", "/api/v1/admin/concerns/{id:guid}/assign", $"/api/v1/admin/concerns/{Nobody}/assign", IncidentHandlers, body: new { assigneeUserId = Nobody }),
        Staff("PUT", "/api/v1/admin/concerns/{id:guid}/severity", $"/api/v1/admin/concerns/{Nobody}/severity", IncidentHandlers, body: new { severity = "High" }),
        Staff("POST", "/api/v1/admin/concerns/{id:guid}/notes", $"/api/v1/admin/concerns/{Nobody}/notes", IncidentHandlers, body: new { text = "x" }),
        Staff("POST", "/api/v1/admin/concerns/{id:guid}/escalate", $"/api/v1/admin/concerns/{Nobody}/escalate", IncidentHandlers, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/concerns/{id:guid}/close", $"/api/v1/admin/concerns/{Nobody}/close", IncidentHandlers, body: new { outcome = "ActionTaken", finding = "x" }),
        Staff("POST", "/api/v1/admin/concerns/{id:guid}/reopen", $"/api/v1/admin/concerns/{Nobody}/reopen", IncidentHandlers, body: new { reason = "x" }),
        Staff("GET", "/api/v1/admin/restrictions", "/api/v1/admin/restrictions", IncidentHandlers),
        Staff("POST", "/api/v1/admin/users/{id:guid}/restrictions", $"/api/v1/admin/users/{Nobody}/restrictions", IncidentHandlers, body: new { kind = "Booking", reason = "x" }),
        Staff("POST", "/api/v1/admin/restrictions/{id:guid}/lift", $"/api/v1/admin/restrictions/{Nobody}/lift", IncidentHandlers),
        Staff("GET", "/api/v1/admin/takedowns/", "/api/v1/admin/takedowns", IncidentHandlers),
        Staff("POST", "/api/v1/admin/takedowns/{resourceId:guid}", $"/api/v1/admin/takedowns/{Nobody}", IncidentHandlers, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/takedowns/{resourceId:guid}/restore", $"/api/v1/admin/takedowns/{Nobody}/restore", IncidentHandlers),
        Staff("POST", "/api/v1/admin/takedowns/{resourceId:guid}/withdraw", $"/api/v1/admin/takedowns/{Nobody}/withdraw", IncidentHandlers),
        Staff("GET", "/api/v1/admin/class-incidents/", "/api/v1/admin/class-incidents", IncidentHandlers),
        Staff("GET", "/api/v1/admin/class-incidents/{id:guid}", $"/api/v1/admin/class-incidents/{Nobody}", IncidentHandlers),
        Staff("POST", "/api/v1/admin/class-incidents/{id:guid}/resolve", $"/api/v1/admin/class-incidents/{Nobody}/resolve", IncidentHandlers, body: new { upheld = false, note = "x" }),
        Staff("GET", "/api/v1/teacher/earnings", "/api/v1/teacher/earnings", [Roles.Teacher]),
        Staff("GET", "/api/v1/admin/earnings/rates", "/api/v1/admin/earnings/rates", EarningsManagers),
        Staff("PUT", "/api/v1/admin/earnings/rates", "/api/v1/admin/earnings/rates", EarningsManagers, body: new { oneToOnePerHour = -1, groupPerHour = 0, groupPerLearnerHour = 0, platformFeePercent = 0 }),
        Staff("GET", "/api/v1/admin/earnings/teachers", "/api/v1/admin/earnings/teachers", EarningsManagers),
        Staff("GET", "/api/v1/admin/earnings/teachers/{teacherUserId:guid}", $"/api/v1/admin/earnings/teachers/{Nobody}", EarningsManagers),
        Staff("POST", "/api/v1/admin/earnings/teachers/{teacherUserId:guid}/payouts", $"/api/v1/admin/earnings/teachers/{Nobody}/payouts", EarningsManagers, body: new { through = "2026-12-01", reference = "", paidOn = "2026-12-01" }),
        SignedIn("POST", "/api/v1/me/class-bookings/{id:guid}/cancel", $"/api/v1/me/class-bookings/{Nobody}/cancel", body: new { }),
        SignedIn("POST", "/api/v1/me/class-bookings/{id:guid}/reschedule", $"/api/v1/me/class-bookings/{Nobody}/reschedule", body: new { }),
        SignedIn("POST", "/api/v1/me/class-bookings/{id:guid}/join", $"/api/v1/me/class-bookings/{Nobody}/join"),
        SignedIn("POST", "/api/v1/me/class-bookings/{id:guid}/feedback", $"/api/v1/me/class-bookings/{Nobody}/feedback", body: new { rating = 5 }),
        SignedIn("POST", "/api/v1/me/class-bookings/{id:guid}/report-no-show", $"/api/v1/me/class-bookings/{Nobody}/report-no-show", body: new { description = "x" }),
        SignedIn("POST", "/api/v1/me/class-bookings/{id:guid}/concerns", $"/api/v1/me/class-bookings/{Nobody}/concerns", body: new { description = "x" }),
        Staff("POST", "/api/v1/teacher/bookings/{id:guid}/cancel", $"/api/v1/teacher/bookings/{Nobody}/cancel", [Roles.Teacher], body: new { reason = "x" }),
        Staff("POST", "/api/v1/teacher/bookings/{id:guid}/reschedule", $"/api/v1/teacher/bookings/{Nobody}/reschedule", [Roles.Teacher], body: new { }),
        SignedIn("GET", "/api/v1/me/entitlements"),
        SignedIn("POST", "/api/v1/me/orders/", "/api/v1/me/orders", body: new { planId = Guid.Empty }),
        SignedIn("GET", "/api/v1/me/orders/", "/api/v1/me/orders"),
        SignedIn("GET", "/api/v1/me/orders/{id:guid}", $"/api/v1/me/orders/{Nobody}"),
        SignedIn("POST", "/api/v1/me/orders/{id:guid}/cancel", $"/api/v1/me/orders/{Nobody}/cancel"),
        SignedIn("GET", "/api/v1/me/orders/{id:guid}/invoice", $"/api/v1/me/orders/{Nobody}/invoice"),
        SignedIn("POST", "/api/v1/me/orders/{id:guid}/payments", $"/api/v1/me/orders/{Nobody}/payments", body: new { code = "" }),
        SignedIn("GET", "/api/v1/me/orders/{id:guid}/payments", $"/api/v1/me/orders/{Nobody}/payments"),
        Staff("GET", "/api/v1/admin/orders/{id:guid}/payments", $"/api/v1/admin/orders/{Nobody}/payments", OrderViewers),
        Staff("GET", "/api/v1/admin/payments/{id:guid}/proof", $"/api/v1/admin/payments/{Nobody}/proof", OrderViewers),
        SignedIn("GET", "/api/v1/me/orders/{id:guid}/receipt", $"/api/v1/me/orders/{Nobody}/receipt"),
        SignedIn("GET", "/api/v1/me/cart/", "/api/v1/me/cart"),
        SignedIn("POST", "/api/v1/me/cart/items", body: new { productIds = new[] { Guid.Empty } }),
        SignedIn("DELETE", "/api/v1/me/cart/items/{productId:guid}", $"/api/v1/me/cart/items/{Nobody}"),
        SignedIn("POST", "/api/v1/me/cart/checkout", body: new { }),
        SignedIn("GET", "/api/v1/me/buyer-details/", "/api/v1/me/buyer-details"),
        SignedIn("GET", "/api/v1/me/purchases/", "/api/v1/me/purchases"),
        SignedIn("GET", "/api/v1/me/marking-scheme-requests/", "/api/v1/me/marking-scheme-requests"),
        SignedIn("POST", "/api/v1/me/marking-scheme-requests/", "/api/v1/me/marking-scheme-requests", body: new { paperId = Guid.Empty }),
        SignedIn("POST", "/api/v1/me/marking-scheme-requests/{id:guid}/cancel", $"/api/v1/me/marking-scheme-requests/{Nobody}/cancel"),
        SignedIn("GET", "/api/v1/me/purchases/{paperId:guid}/link", $"/api/v1/me/purchases/{Nobody}/link"),
        SignedIn("PUT", "/api/v1/me/buyer-details/", "/api/v1/me/buyer-details", body: new { phoneNumber = "", countyCode = 0 }),
        Staff("GET", "/api/v1/admin/orders/{id:guid}/receipt", $"/api/v1/admin/orders/{Nobody}/receipt", OrderViewers),
        Staff("GET", "/api/v1/admin/payments/", "/api/v1/admin/payments", PaymentCheckers),
        Staff("POST", "/api/v1/admin/payments/{id:guid}/confirm", $"/api/v1/admin/payments/{Nobody}/confirm", PaymentCheckers, body: new { }),
        Staff("POST", "/api/v1/admin/payments/{id:guid}/reject", $"/api/v1/admin/payments/{Nobody}/reject", PaymentCheckers, body: new { reason = "x" }),
        Staff("GET", "/api/v1/admin/orders/", "/api/v1/admin/orders", OrderViewers),
        Staff("GET", "/api/v1/admin/orders/{id:guid}", $"/api/v1/admin/orders/{Nobody}", OrderViewers),
        Staff("GET", "/api/v1/admin/orders/{id:guid}/invoice", $"/api/v1/admin/orders/{Nobody}/invoice", OrderViewers),
        Staff("GET", "/api/v1/admin/users/{userId:guid}/entitlements", $"/api/v1/admin/users/{Nobody}/entitlements", PlanManagers),
        Staff("POST", "/api/v1/admin/users/{userId:guid}/entitlements", $"/api/v1/admin/users/{Nobody}/entitlements", PlanManagers, body: new { key = "content.premium", reason = "x" }),
        Staff("POST", "/api/v1/admin/entitlements/{id:guid}/revoke", $"/api/v1/admin/entitlements/{Nobody}/revoke", PlanManagers, body: new { reason = "x" }),
        SignedIn("GET", "/api/v1/me/subscriptions"),
        SignedIn("POST", "/api/v1/me/orders/onboarding-fee"),
        Staff("GET", "/api/v1/admin/orders/{id:guid}/refunds", $"/api/v1/admin/orders/{Nobody}/refunds", OrderViewers),
        Staff("POST", "/api/v1/admin/orders/{id:guid}/refunds", $"/api/v1/admin/orders/{Nobody}/refunds", PaymentCheckers, body: new { amount = 1, reason = "x", code = "x", refundedAt = DateTimeOffset.UnixEpoch, endAccess = false }),
        Staff("POST", "/api/v1/admin/reconciliation", "/api/v1/admin/reconciliation", PaymentCheckers),
        Staff("GET", "/api/v1/admin/finance-exports/{kind}", "/api/v1/admin/finance-exports/Orders?from=2026-12-01&to=2026-12-02", PaymentCheckers),
        Staff("GET", "/api/v1/admin/fees/", "/api/v1/admin/fees", PlanManagers),
        Staff("PUT", "/api/v1/admin/fees/{kind}", "/api/v1/admin/fees/TeacherOnboarding", PlanManagers, body: new { price = 0 }),
        Staff("GET", "/api/v1/admin/users/{userId:guid}/subscriptions", $"/api/v1/admin/users/{Nobody}/subscriptions", PlanManagers),
        Staff("POST", "/api/v1/admin/subscriptions/{id:guid}/suspend", $"/api/v1/admin/subscriptions/{Nobody}/suspend", PlanManagers, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/subscriptions/{id:guid}/resume", $"/api/v1/admin/subscriptions/{Nobody}/resume", PlanManagers, body: new { reason = "x" }),
        Staff("POST", "/api/v1/admin/subscriptions/{id:guid}/cancel", $"/api/v1/admin/subscriptions/{Nobody}/cancel", PlanManagers, body: new { reason = "x" }),
        Staff("GET", "/api/v1/admin/learners/", "/api/v1/admin/learners", ProgressViewers),
        Staff("GET", "/api/v1/admin/learners/{learnerId:guid}", $"/api/v1/admin/learners/{Nobody}", ProgressViewers),
        Staff("GET", "/api/v1/admin/teacher-assignments/", "/api/v1/admin/teacher-assignments", TeacherAssigners),
        Staff("GET", "/api/v1/admin/teacher-assignments/qualified-teachers", $"/api/v1/admin/teacher-assignments/qualified-teachers?learner={Nobody}&subject=mathematics", TeacherAssigners),
        Staff("POST", "/api/v1/admin/teacher-assignments/", "/api/v1/admin/teacher-assignments", TeacherAssigners, body: new { teacherUserId = Nobody, learnerId = Nobody, subjectCode = "" }),
        Staff("DELETE", "/api/v1/admin/teacher-assignments/{id:guid}", $"/api/v1/admin/teacher-assignments/{Nobody}", TeacherAssigners),
        Staff("GET", "/api/v1/me/learning/", "/api/v1/me/learning", [Roles.Learner]),
        Staff("GET", "/api/v1/me/learning/history", "/api/v1/me/learning/history", [Roles.Learner]),
        Staff("GET", "/api/v1/me/learning/bookmarks", "/api/v1/me/learning/bookmarks", [Roles.Learner]),
        Staff("PUT", "/api/v1/me/learning/bookmarks/{resourceId:guid}", $"/api/v1/me/learning/bookmarks/{Nobody}", [Roles.Learner]),
        Staff("DELETE", "/api/v1/me/learning/bookmarks/{resourceId:guid}", $"/api/v1/me/learning/bookmarks/{Nobody}", [Roles.Learner]),
        Staff("POST", "/api/v1/me/learning/resources/{resourceId:guid}/activity", $"/api/v1/me/learning/resources/{Nobody}/activity", [Roles.Learner], body: new { kind = "Opened" }),
        Staff("GET", "/api/v1/me/learning/subjects/{code}/progress", "/api/v1/me/learning/subjects/mathematics/progress", [Roles.Learner]),
        Staff("POST", "/api/v1/library/resources/{id:guid}/attempts/", $"/api/v1/library/resources/{Nobody}/attempts", [Roles.Learner]),
        Staff("GET", "/api/v1/library/resources/{id:guid}/attempts/", $"/api/v1/library/resources/{Nobody}/attempts", [Roles.Learner]),
        Staff("GET", "/api/v1/me/attempts/{id:guid}", $"/api/v1/me/attempts/{Nobody}", [Roles.Learner]),
        Staff("PUT", "/api/v1/me/attempts/{id:guid}/answers/{questionId:guid}", $"/api/v1/me/attempts/{Nobody}/answers/{Nobody}", [Roles.Learner], body: new { }),
        Staff("POST", "/api/v1/me/attempts/{id:guid}/submit", $"/api/v1/me/attempts/{Nobody}/submit", [Roles.Learner]),
        Staff("GET", "/api/v1/admin/grading/", "/api/v1/admin/grading", Graders),
        Staff("GET", "/api/v1/admin/grading/{attemptId:guid}/{questionId:guid}", $"/api/v1/admin/grading/{Nobody}/{Nobody}", Graders),
        Staff("PUT", "/api/v1/admin/grading/{attemptId:guid}/{questionId:guid}", $"/api/v1/admin/grading/{Nobody}/{Nobody}", Graders, body: new { score = 0 }),
        Staff("POST", "/api/v1/me/assessments/", "/api/v1/me/assessments", [Roles.Teacher], body: new { kind = "TopicalExercise", title = "" }),
        Staff("GET", "/api/v1/me/assessments/{id:guid}", $"/api/v1/me/assessments/{Nobody}", [Roles.Teacher]),
        Staff("PUT", "/api/v1/me/assessments/{id:guid}/settings", $"/api/v1/me/assessments/{Nobody}/settings", [Roles.Teacher], body: new { answerRelease = "AfterSubmit" }),
        Staff("PUT", "/api/v1/me/assessments/{id:guid}/questions", $"/api/v1/me/assessments/{Nobody}/questions", [Roles.Teacher], body: new { questions = Array.Empty<Guid>() }),
        Staff("POST", "/api/v1/admin/assessments/", "/api/v1/admin/assessments", ContentManage, body: new { kind = "TopicalExercise", title = "" }),
        Staff("GET", "/api/v1/admin/assessments/{id:guid}", $"/api/v1/admin/assessments/{Nobody}", ContentManage),
        Staff("PUT", "/api/v1/admin/assessments/{id:guid}/settings", $"/api/v1/admin/assessments/{Nobody}/settings", ContentManage, body: new { answerRelease = "AfterSubmit" }),
        Staff("PUT", "/api/v1/admin/assessments/{id:guid}/questions", $"/api/v1/admin/assessments/{Nobody}/questions", ContentManage, body: new { questions = Array.Empty<Guid>() }),
        Staff("GET", "/api/v1/me/resources/{id:guid}/assessment", $"/api/v1/me/resources/{Nobody}/assessment", [Roles.Teacher]),
        Staff("GET", "/api/v1/admin/resources/{id:guid}/assessment", $"/api/v1/admin/resources/{Nobody}/assessment", ContentManage),
        Staff("GET", "/api/v1/admin/content-review/{id:guid}/assessment", $"/api/v1/admin/content-review/{Nobody}/assessment", ContentReview),
        Staff("GET", "/api/v1/me/questions/", "/api/v1/me/questions", [Roles.Teacher]),
        Staff("POST", "/api/v1/me/questions/", "/api/v1/me/questions", [Roles.Teacher], body: new { type = "TrueFalse", stem = "", marks = 1, difficulty = "Easy" }),
        Staff("GET", "/api/v1/me/questions/{id:guid}", $"/api/v1/me/questions/{Nobody}", [Roles.Teacher]),
        Staff("PUT", "/api/v1/me/questions/{id:guid}", $"/api/v1/me/questions/{Nobody}", [Roles.Teacher], body: new { type = "TrueFalse", stem = "", marks = 1, difficulty = "Easy" }),
        Staff("PUT", "/api/v1/me/questions/{id:guid}/classification", $"/api/v1/me/questions/{Nobody}/classification", [Roles.Teacher], body: new { }),
        Staff("POST", "/api/v1/me/questions/{id:guid}/archive", $"/api/v1/me/questions/{Nobody}/archive", [Roles.Teacher]),
        Staff("GET", "/api/v1/admin/questions/", "/api/v1/admin/questions", ContentManage),
        Staff("POST", "/api/v1/admin/questions/", "/api/v1/admin/questions", ContentManage, body: new { type = "TrueFalse", stem = "", marks = 1, difficulty = "Easy" }),
        Staff("GET", "/api/v1/admin/questions/{id:guid}", $"/api/v1/admin/questions/{Nobody}", ContentManage),
        Staff("PUT", "/api/v1/admin/questions/{id:guid}", $"/api/v1/admin/questions/{Nobody}", ContentManage, body: new { type = "TrueFalse", stem = "", marks = 1, difficulty = "Easy" }),
        Staff("PUT", "/api/v1/admin/questions/{id:guid}/classification", $"/api/v1/admin/questions/{Nobody}/classification", ContentManage, body: new { }),
        Staff("POST", "/api/v1/admin/questions/{id:guid}/archive", $"/api/v1/admin/questions/{Nobody}/archive", ContentManage),
        Staff("POST", "/api/v1/me/resources/{id:guid}/video-upload", $"/api/v1/me/resources/{Nobody}/video-upload", [Roles.Teacher], body: new { kind = "Main" }),
        Staff("POST", "/api/v1/me/resources/{id:guid}/videos/refresh", $"/api/v1/me/resources/{Nobody}/videos/refresh", [Roles.Teacher]),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/video-upload", $"/api/v1/admin/resources/{Nobody}/video-upload", ContentManage, body: new { kind = "Main" }),
        Staff("POST", "/api/v1/admin/resources/{id:guid}/videos/refresh", $"/api/v1/admin/resources/{Nobody}/videos/refresh", ContentManage),
        Staff("GET", "/api/v1/admin/content-review/", "/api/v1/admin/content-review", ContentReview),
        Staff("GET", "/api/v1/admin/content-review/{id:guid}", $"/api/v1/admin/content-review/{Nobody}", ContentReview),
        Staff("POST", "/api/v1/admin/content-review/{id:guid}/start", $"/api/v1/admin/content-review/{Nobody}/start", ContentReview),
        Staff("PUT", "/api/v1/admin/content-review/{id:guid}/checks", $"/api/v1/admin/content-review/{Nobody}/checks", ContentReview, body: new { checks = Array.Empty<string>() }),
        Staff("POST", "/api/v1/admin/content-review/{id:guid}/comments", $"/api/v1/admin/content-review/{Nobody}/comments", ContentReview, body: new { body = "" }),
        Staff("POST", "/api/v1/admin/content-review/{id:guid}/request-changes", $"/api/v1/admin/content-review/{Nobody}/request-changes", ContentReview, body: new { message = "" }),
        Staff("POST", "/api/v1/admin/content-review/{id:guid}/approve", $"/api/v1/admin/content-review/{Nobody}/approve", ContentReview, body: new { }),
        Staff("POST", "/api/v1/admin/content-review/{id:guid}/reject", $"/api/v1/admin/content-review/{Nobody}/reject", ContentReview, body: new { reason = "" }),

        // Access: roles and permissions
        Staff("GET", "/api/v1/admin/roles", "/api/v1/admin/roles", [Roles.SuperAdmin, Roles.Admin]),
        Staff("GET", "/api/v1/admin/permissions", "/api/v1/admin/permissions", [Roles.SuperAdmin, Roles.Admin]),
    ];

    private const string Nobody = "00000000-0000-0000-0000-000000000001";

    /// <summary>Row body for upload endpoints: the call is sent as a multipart form, not JSON.</summary>
    public sealed class FormUpload
    {
        public static readonly FormUpload Instance = new();

        private FormUpload()
        {
        }
    }

    /// <summary>For endpoints mapped without an HTTP method (e.g. the jobs dashboard); called with GET.</summary>
    public const string AnyMethod = "*";

    private static EndpointExpectation Public(string method, string route, string? path = null, object? body = null) =>
        new(method, route, path ?? route, Audience.Public, [], body);

    private static EndpointExpectation SignedIn(string method, string route, string? path = null, object? body = null) =>
        new(method, route, path ?? route, Audience.SignedIn, [], body);

    private static EndpointExpectation Cookie(string method, string route, System.Net.HttpStatusCode withoutCookie) =>
        new(method, route, route, Audience.SessionCookie, [], WithoutCookie: withoutCookie);

    private static EndpointExpectation Staff(string method, string route, string path, RoleDefinition[] roles, object? body = null) =>
        new(method, route, path, Audience.Roles, roles, body);
}
