using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Access;
using Phronesis.Application.Administration;
using Phronesis.Application.Features;
using Phronesis.Application.Identity;
using Phronesis.Infrastructure.Access;
using Phronesis.Infrastructure.Email;
using Phronesis.Infrastructure.Features;
using Phronesis.Infrastructure.Health;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Jobs;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Infrastructure.Storage;
using Phronesis.Infrastructure.Time;

namespace Phronesis.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IClock, SystemClock>();

        services.AddPersistence();
        services.AddJobs(configuration);
        services.AddEmail();

        services.AddOptions<StorageOptions>()
            .BindConfiguration(StorageOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IFileStorage, LocalDiskFileStorage>();

        services.AddMemoryCache();
        services.AddScoped<IFeatureFlagRepository, EfFeatureFlagRepository>();
        services.AddSingleton<IFeatureFlags, CachedFeatureFlags>();
        services.AddScoped<ISeeder, FeatureFlagSeeder>();
        services.AddScoped<Application.Administration.IPlatformConfigurationRepository, Administration.EfPlatformConfigurationRepository>();
        services.AddSingleton<Application.Administration.IPlatformConfiguration, Administration.CachedPlatformConfiguration>();

        services.AddScoped<Administration.EfRetentionStore>();
        services.AddScoped<Application.Administration.IRetentionStore>(sp => sp.GetRequiredService<Administration.EfRetentionStore>());
        services.AddSingleton<Administration.RetentionCleaner>();
        services.AddScoped<Application.Auditing.IAuditReader, Auditing.EfAuditReader>();

        services.AddScoped<IRoleReadRepository, EfRoleReadRepository>();
        services.AddScoped<ISeeder, AccessCatalogueSeeder>();
        services.AddSingleton<Application.Academic.ICurriculumCatalogue, Academic.CachedCurriculumCatalogue>();
        services.AddScoped<ISeeder, Academic.CurriculumSeeder>();
        services.AddScoped<Application.Academic.ICurriculumRepository, Academic.EfCurriculumRepository>();
        services.AddScoped<Application.Content.IResourceRepository, Content.EfResourceRepository>();
        services.AddScoped<Application.Content.IClassificationLookup, Content.EfClassificationLookup>();
        services.AddScoped<Application.Content.IResourceReader, Content.EfResourceReader>();
        services.AddScoped<Application.Assessments.IQuestionRepository, Assessments.EfQuestionRepository>();
        services.AddScoped<Application.Assessments.IQuestionReader, Assessments.EfQuestionReader>();
        services.AddScoped<Application.Assessments.IAssessmentRepository, Assessments.EfAssessmentRepository>();
        services.AddScoped<Application.Assessments.IAssessmentReader, Assessments.EfAssessmentReader>();
        services.AddScoped<Application.Assessments.IAttemptRepository, Assessments.EfAttemptRepository>();
        services.AddScoped<Application.Learning.ILearningRepository, Learning.EfLearningRepository>();
        services.AddScoped<Application.Learning.IWorkspaceReader, Learning.EfWorkspaceReader>();
        services.AddScoped<Application.Learning.IProgressReader, Learning.EfWorkspaceReader>();
        services.AddScoped<Application.Learning.ITeacherAssignmentRepository, Learning.EfTeacherAssignmentRepository>();
        services.AddScoped<Application.Learning.ILearnerDirectory, Learning.EfLearnerDirectory>();
        services.AddScoped<Application.Learning.IAssignedWorkRepository, Learning.EfAssignedWorkRepository>();
        services.AddScoped<Application.Learning.IAssignedWorkReader, Learning.EfAssignedWorkReader>();
        services.AddScoped<Application.Commerce.IPlanRepository, Commerce.EfPlanRepository>();
        services.AddScoped<Application.Commerce.IFeeRepository, Commerce.EfFeeRepository>();
        services.AddScoped<Application.Commerce.IRefundRepository, Commerce.EfRefundRepository>();
        services.AddScoped<Application.Commerce.IFinanceRecords, Commerce.EfFinanceRecords>();
        services.AddOptions<Commerce.CommerceOptions>().BindConfiguration(Commerce.CommerceOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<Application.Commerce.IPaybillSettings, Commerce.PaybillSettings>();
        services.AddSingleton<Application.Commerce.IPaymentProvider, Commerce.ManualPaybillProvider>();
        services.AddScoped<Application.Commerce.IStoreProductRepository, Commerce.EfStoreProductRepository>();
        services.AddScoped<Application.Commerce.IStoreCartRepository, Commerce.EfStoreCartRepository>();
        services.AddScoped<Application.Commerce.IBuyerDetailsRepository, Commerce.EfBuyerDetailsRepository>();
        services.AddScoped<Application.Commerce.IStoreDownloadRepository, Commerce.EfStoreDownloadRepository>();
        services.AddScoped<Application.Commerce.IStoreDownloadReader, Commerce.EfStoreDownloadReader>();
        services.AddScoped<Application.Commerce.IStoreReportData, Commerce.EfStoreReportData>();
        services.AddScoped<Application.Commerce.IMarkingSchemeRequestRepository, Commerce.EfMarkingSchemeRequestRepository>();
        services.AddScoped<Application.Commerce.IStorePapers, Commerce.EfStorePapers>();
        services.AddScoped<Application.Classes.IClassOfferingRepository, Classes.EfClassOfferingRepository>();
        services.AddScoped<Application.Classes.IClassMaterials, Classes.EfClassMaterials>();
        services.AddScoped<Application.Classes.IClassTeachers, Classes.EfClassTeachers>();
        services.AddScoped<Classes.EfTeacherAvailabilityRepository>();
        services.AddScoped<Application.Classes.ITeacherAvailabilityRepository>(sp => sp.GetRequiredService<Classes.EfTeacherAvailabilityRepository>());
        services.AddScoped<Application.Classes.ITeacherAvailabilityLock>(sp => sp.GetRequiredService<Classes.EfTeacherAvailabilityRepository>());
        services.AddScoped<Application.Classes.IClassSessionRepository, Classes.EfClassSessionRepository>();
        services.AddScoped<Application.Classes.IClassBookingRepository, Classes.EfClassBookingRepository>();
        services.AddScoped<Application.Classes.IClassJoinRepository, Classes.EfClassJoinRepository>();
        services.AddScoped<Application.Classes.IClassIncidentRepository, Classes.EfClassIncidentRepository>();
        services.AddScoped<Application.Classes.IClassQuestionRepository, Classes.EfClassQuestionRepository>();
        services.AddScoped<Application.Classes.IClassMembership, Classes.EfClassMembership>();
        services.AddScoped<Application.Classes.ISafeguardingContacts, Classes.EfSafeguardingContacts>();
        services.AddScoped<Application.Classes.IEarningsRepository, Classes.EfEarningsRepository>();
        services.AddScoped<Application.Notifications.INotificationRepository, Notifications.EfNotificationRepository>();
        services.AddScoped<Application.Notifications.INotifier, Notifications.Notifier>();
        services.AddScoped<Notifications.DigestSender>();
        services.AddScoped<Application.Notifications.IAnnouncementRepository, Notifications.EfAnnouncementRepository>();
        services.AddScoped<Application.Notifications.IAnnouncementAudience, Notifications.EfAnnouncementAudience>();
        services.AddScoped<Application.Notifications.IAnnouncementEmails, Notifications.RazorAnnouncementEmails>();
        services.AddScoped<Application.Support.ISupportTicketRepository, Support.EfSupportTicketRepository>();
        services.AddScoped<Reporting.SqlReportData>();
        services.AddScoped<Application.Reporting.IReportData>(sp => sp.GetRequiredService<Reporting.SqlReportData>());
        services.AddScoped<Application.Reporting.INationalData, Reporting.SqlNationalData>();
        services.AddScoped<Application.Reporting.IReportExportRepository, Reporting.EfReportExportRepository>();
        services.AddSingleton<Reporting.ReportExportWriter>();
        services.AddScoped<Application.Compliance.IDataRequestRepository, Compliance.EfDataRequestRepository>();
        services.AddScoped<Application.Compliance.IAccountEraser, Compliance.AccountEraser>();
        services.AddScoped<Compliance.PersonalDataCopy>();
        services.AddSingleton<Compliance.DataRequestRunner>();
        services.AddScoped<Application.Safeguarding.ISafeguardingRepository, Safeguarding.EfSafeguardingRepository>();
        services.AddScoped<Application.Safeguarding.IConcernTargets, Safeguarding.EfConcernTargets>();
        services.AddScoped<Application.Content.ITakedownReader, Safeguarding.EfTakedownReader>();
        services.AddScoped<Application.Support.ISupportDirectory, Support.EfSupportDirectory>();
        services.AddScoped<Application.Support.ISupportEmails, Support.RazorSupportEmails>();
        services.AddSingleton<Application.Notifications.ISmsSender, Notifications.DisabledSmsSender>();
        services.AddScoped<Application.Commerce.IOrderRepository, Commerce.EfOrderRepository>();
        services.AddScoped<Application.Commerce.IOrderReader, Commerce.EfOrderReader>();
        services.AddSingleton<Application.Commerce.IInvoicePdf, Commerce.PdfSharpInvoices>();
        services.AddScoped<Application.Commerce.IPaymentSubmissionRepository, Commerce.EfPaymentSubmissionRepository>();
        services.AddScoped<Application.Commerce.IFinanceContacts, Commerce.EfFinanceContacts>();
        services.AddScoped<Application.Commerce.ICommerceEmails, Commerce.RazorCommerceEmails>();
        services.AddScoped<Application.Commerce.ISubscriptionRepository, Commerce.EfSubscriptionRepository>();
        services.AddScoped<Application.Commerce.IPaymentsToCheck, Commerce.EfPaymentsToCheck>();
        services.AddScoped<Application.Content.ILibraryIndex, Content.LibraryIndex>();
        services.AddScoped<Application.Commerce.IEntitlementRepository, Commerce.EfEntitlementRepository>();
        services.AddSingleton<Application.Content.IPdfDocuments, Content.PdfSharpDocuments>();
        services.AddOptions<Content.BunnyStreamOptions>().BindConfiguration(Content.BunnyStreamOptions.Section);
        services.AddHttpClient<Application.Content.IVideoHost, Content.BunnyStreamVideoHost>(c => c.Timeout = TimeSpan.FromSeconds(20));
        services.AddScoped<Application.Academic.ICurriculumReader, Academic.EfCurriculumReader>();
        services.AddSingleton<Application.Academic.ICurriculumSpreadsheet, Academic.ClosedXmlCurriculumSpreadsheet>();

        services.AddScoped<IIdentityRepository, EfIdentityRepository>();
        services.AddScoped<IAccessGrantsReader, EfAccessGrantsReader>();
        services.AddScoped<ISessionRevoker, EfSessionRevoker>();
        services.AddSingleton<ISessionStatusCache, CachedSessionStatus>();
        services.AddSingleton<Application.Identity.IPasswordHasher, AspNetPasswordHasher>();
        services.AddScoped<SuperAdminBootstrap>();

        services.AddOptions<WebOptions>().BindConfiguration(WebOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IWebLinks, WebLinks>();
        services.AddScoped<IIdentityEmails, RazorIdentityEmails>();
        services.AddScoped<IVerificationTokenRepository, EfVerificationTokenRepository>();
        services.AddScoped<IRoleGranter, EfRoleGranter>();

        services.AddOptions<MfaOptions>().BindConfiguration(MfaOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<ISecretProtector, AesGcmSecretProtector>();
        services.AddScoped<IMfaRepository, EfMfaRepository>();

        services.AddOptions<BreachedPasswordOptions>().BindConfiguration(BreachedPasswordOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddHttpClient<IBreachedPasswords, PwnedPasswordsClient>(PwnedPasswordsClient.HttpClientName, client =>
        {
            // The API asks for a User-Agent naming the client; it identifies the software, not any person.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Phronesis-Homeschool-Platform/1.0");
        });
        services.AddScoped<Application.Compliance.ILegalDocumentRepository, EfLegalDocumentRepository>();

        services.AddScoped<Application.People.IPeopleRepository, People.EfPeopleRepository>();
        services.AddScoped<Application.People.ITeacherRepository, People.EfTeacherRepository>();
        services.AddScoped<Application.People.ITeacherReviewDirectory, People.EfTeacherReviewDirectory>();
        services.AddScoped<Application.People.ITeacherEmails, People.RazorTeacherEmails>();
        services.AddScoped<Application.Content.IContentEmails, Content.RazorContentEmails>();
        services.AddScoped<Application.Classes.IClassEmails, Classes.RazorClassEmails>();
        services.AddScoped<Application.People.IAdmissionNumbers, People.SequenceAdmissionNumbers>();
        services.AddScoped<Application.People.IGuardianLinkRepository, People.EfGuardianLinkRepository>();
        services.AddScoped<Application.People.IGuardianLinkDirectory, People.EfGuardianLinkDirectory>();
        services.AddScoped<Application.People.ILinkEmails, People.RazorLinkEmails>();
        services.AddSingleton<Application.People.IPeopleLinks, People.PeopleLinks>();

        services.AddScoped<Application.Staff.IStaffRepository, Staff.EfStaffRepository>();
        services.AddScoped<Application.Staff.IRoleAssignmentRepository, Staff.EfRoleAssignmentRepository>();
        services.AddScoped<Application.Staff.IStaffDirectory, Staff.EfStaffDirectory>();
        services.AddScoped<Application.Staff.IStaffEmails, Staff.RazorStaffEmails>();
        services.AddSingleton<Application.Staff.IStaffLinks>(sp => (WebLinks)sp.GetRequiredService<IWebLinks>());

        services.AddReadinessChecks();
        return services;
    }
}
