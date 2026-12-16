using System.Reflection;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Behaviours;

namespace Phronesis.Application;

public static class DependencyInjection
{
    /// <summary>
    /// Registers every handler and validator in the given assemblies (defaults to this one)
    /// and wraps handlers in the standard pipeline.
    /// </summary>
    public static IServiceCollection AddApplication(this IServiceCollection services, params Assembly[] assemblies)
    {
        var scan = assemblies.Length > 0 ? assemblies : [typeof(DependencyInjection).Assembly];

        services.Scan(s => s.FromAssemblies(scan)
            .AddClasses(c => c.AssignableTo(typeof(ICommandHandler<,>)), publicOnly: false)
                .AsImplementedInterfaces().WithScopedLifetime()
            .AddClasses(c => c.AssignableTo(typeof(IQueryHandler<,>)), publicOnly: false)
                .AsImplementedInterfaces().WithScopedLifetime()
            .AddClasses(c => c.AssignableTo(typeof(IDomainEventHandler<>)), publicOnly: false)
                .AsImplementedInterfaces().WithScopedLifetime());

        services.AddValidatorsFromAssemblies(scan, ServiceLifetime.Scoped, includeInternalTypes: true);
        if (scan.Contains(typeof(DependencyInjection).Assembly))
        {
            services.AddScoped<Identity.SessionIssuer>();
            services.AddScoped<Compliance.AgreementStatus>();
            services.AddScoped<Compliance.DataRequestDesk>();
            services.AddScoped<People.GuardianConsent>();
            services.AddScoped<Academic.CurriculumEditing>();
            services.AddScoped<Academic.CurriculumImporter>();
            services.AddScoped<Content.ContentAccess>();
            services.AddScoped<Content.ResourceEditing>();
            services.AddScoped<Content.ReviewActions>();
            services.AddScoped<Content.FreeSamples>();
            services.AddScoped<Content.CurriculumPlacement>();
            services.AddScoped<Assessments.QuestionEditing>();
            services.AddScoped<Assessments.AssessmentEditing>();
            services.AddScoped<Assessments.AssessmentFreezer>();
            services.AddScoped<Assessments.AttemptMaterials>();
            services.AddScoped<Learning.ProgressAccess>();
            services.AddScoped<Learning.AssignmentViews>();
            services.AddScoped<Classes.ClassCatalogue>();
            services.AddScoped<Classes.ClassAccess>();
            services.AddScoped<Classes.ClassQa>();
            services.AddScoped<Support.TicketFiles>();
            services.AddScoped<Safeguarding.SafeguardingGate>();
            services.AddScoped<Safeguarding.ConcernDesk>();
            services.AddScoped<Safeguarding.TeacherBlocks>();
            services.AddScoped<Classes.MyAvailability>();
            services.AddScoped<Classes.BookingViews>();
            services.AddScoped<Classes.TeacherTime>();
            services.AddScoped<Classes.BookingAccess>();
            services.AddScoped<Classes.BookingRelease>();
            services.AddScoped<Classes.ClassRecords>();
            services.AddScoped<Classes.ClassEarnings>();
            services.AddScoped<Classes.EarningsViews>();
            services.AddScoped<Commerce.EntitlementLedger>();
            services.AddScoped<Commerce.OnboardingFees>();
            services.AddScoped<Commerce.PaymentSettlement>();
            services.AddScoped<Commerce.StoreCatalogue>();
            services.AddScoped<Commerce.StorePurchases>();
            services.AddScoped<Commerce.StoreSales>();
            services.AddScoped<Commerce.MarkingSchemeRelease>();
            services.AddScoped<Content.IEntitlements, Commerce.EntitlementChecks>();
            services.AddScoped<Content.ResourceAccessPolicy>();
            services.AddScoped<Content.FileLinks>();
            services.AddScoped<Content.LibraryCards>();
            services.AddScoped<Identity.PasswordPolicy>();
            services.AddScoped<Identity.MfaService>();
            services.AddScoped<Identity.ChallengeReader>();
        }

        // Scrutor applies decorators inside-out: the last one registered runs first.
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(AuditCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(TransactionCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(ValidationCommandDecorator<,>));
        services.TryDecorate(typeof(ICommandHandler<,>), typeof(LoggingCommandDecorator<,>));

        services.TryDecorate(typeof(IQueryHandler<,>), typeof(ValidationQueryDecorator<,>));
        services.TryDecorate(typeof(IQueryHandler<,>), typeof(LoggingQueryDecorator<,>));

        return services;
    }
}
