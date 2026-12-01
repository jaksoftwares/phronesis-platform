using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Tests.Behaviours;

[Audited("samples.rename")]
public sealed record RenameSample(string Name) : ICommand<string>;

public sealed class RenameSampleValidator : AbstractValidator<RenameSample>
{
    public RenameSampleValidator() => RuleFor(c => c.Name).NotEmpty().MaximumLength(10);
}

public sealed class RenameSampleHandler(CallLog log) : ICommandHandler<RenameSample, string>
{
    public Task<Result<string>> Handle(RenameSample command, CancellationToken cancellationToken)
    {
        log.Add("handler");
        Result<string> result = command.Name == "taken"
            ? Error.Conflict("samples.name_taken", "Name taken.")
            : command.Name.ToUpperInvariant();
        return Task.FromResult(result);
    }
}

public sealed record GetSample(int Id) : IQuery<int>;

public sealed class GetSampleValidator : AbstractValidator<GetSample>
{
    public GetSampleValidator() => RuleFor(q => q.Id).GreaterThan(0);
}

public sealed class GetSampleHandler(CallLog log) : IQueryHandler<GetSample, int>
{
    public Task<Result<int>> Handle(GetSample query, CancellationToken cancellationToken)
    {
        log.Add("query");
        return Task.FromResult(Result.Success(query.Id));
    }
}

public sealed class CallLog : List<string>;

internal sealed class FakeUnitOfWork(CallLog log) : IUnitOfWork
{
    public async Task<Result<T>> ExecuteInTransaction<T>(Func<CancellationToken, Task<Result<T>>> work, CancellationToken cancellationToken)
    {
        log.Add("begin");
        var result = await work(cancellationToken);
        log.Add(result.IsSuccess ? "commit" : "rollback");
        return result;
    }

    public Task FlushAsync(CancellationToken cancellationToken)
    {
        log.Add("flush");
        return Task.CompletedTask;
    }
}

internal sealed class FakeAuditTrail(CallLog log) : IAuditTrail
{
    public bool HasEntries { get; private set; }

    public void Record(string action, string? targetType = null, string? targetId = null, object? before = null, object? after = null)
    {
        log.Add($"audit:{action}");
        HasEntries = true;
    }
}

public sealed class PipelineTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    public PipelineTests()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddScoped<CallLog>()
            .AddScoped<IUnitOfWork, FakeUnitOfWork>()
            .AddScoped<IAuditTrail, FakeAuditTrail>()
            .AddApplication(typeof(PipelineTests).Assembly);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _scope = _provider.CreateScope();
    }

    private CallLog Log => _scope.ServiceProvider.GetRequiredService<CallLog>();

    private ICommandHandler<RenameSample, string> Commands =>
        _scope.ServiceProvider.GetRequiredService<ICommandHandler<RenameSample, string>>();

    [Fact]
    public async Task Successful_command_runs_in_a_transaction_and_is_audited()
    {
        var result = await Commands.Handle(new RenameSample("maths"), TestContext.Current.CancellationToken);

        result.Value.ShouldBe("MATHS");
        Log.ShouldBe(["begin", "handler", "audit:samples.rename", "commit"]);
    }

    [Fact]
    public async Task Invalid_command_is_rejected_before_any_transaction()
    {
        var result = await Commands.Handle(new RenameSample(""), TestContext.Current.CancellationToken);

        var error = result.Error.ShouldBeOfType<ValidationError>();
        error.Errors.Keys.ShouldBe(["name"]);
        Log.ShouldBeEmpty();
    }

    [Fact]
    public async Task Failed_command_rolls_back_and_is_not_audited()
    {
        var result = await Commands.Handle(new RenameSample("taken"), TestContext.Current.CancellationToken);

        result.Error!.Code.ShouldBe("samples.name_taken");
        Log.ShouldBe(["begin", "handler", "rollback"]);
    }

    [Fact]
    public async Task Queries_are_validated_but_never_open_a_transaction()
    {
        var queries = _scope.ServiceProvider.GetRequiredService<IQueryHandler<GetSample, int>>();

        (await queries.Handle(new GetSample(0), TestContext.Current.CancellationToken)).IsFailure.ShouldBeTrue();
        (await queries.Handle(new GetSample(7), TestContext.Current.CancellationToken)).Value.ShouldBe(7);
        Log.ShouldBe(["query"]);
    }

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }
}
