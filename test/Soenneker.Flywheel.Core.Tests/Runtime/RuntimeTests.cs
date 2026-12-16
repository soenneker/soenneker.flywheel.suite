using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Soenneker.Flywheel.Communication.Enums;
using Soenneker.Flywheel.Core.Options;
using Soenneker.Flywheel.Core.Services;

namespace Soenneker.Flywheel.Core.Tests.Runtime;

public sealed partial class RuntimeTests
{
    [Test]
    public async ValueTask WorkerShutdownIsNotReportedAsJobTimeout(CancellationToken cancellationToken)
    {
        var store = new StubStore { Status = Communication.Enums.LeaseStatus.Renewed };
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var executor = new JobExecutor(store, services.GetRequiredService<IServiceScopeFactory>(), [new WaitingInvoker()],
            new FlywheelOptions(), NullLogger<JobExecutor>.Instance);
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await executor.RunOnce(stopping.Token);
        if (store.Error != "Execution interrupted by worker shutdown")
            throw new Exception("Worker shutdown was misreported as a job timeout");
        if (store.Interruptions != 1 || store.Commits != 0)
            throw new Exception("Shutdown consumed a normal failure attempt");
    }

    [Test]
    public async ValueTask DependencyCancellationIsNotReportedAsJobTimeout(CancellationToken cancellationToken)
    {
        var store = new StubStore { Status = Communication.Enums.LeaseStatus.Renewed };
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var executor = new JobExecutor(store, services.GetRequiredService<IServiceScopeFactory>(), [new CancelledDependencyInvoker()],
            new FlywheelOptions(), NullLogger<JobExecutor>.Instance);
        await executor.RunOnce(cancellationToken);
        if (store.Error != "A handler or dependency cancelled an operation before the job timeout")
            throw new Exception("A dependency cancellation was misreported as an execution timeout");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async ValueTask LeaseLossCancelsHandlerAndPreventsCommit(bool stalledRenewal, CancellationToken cancellationToken)
    {
        var invoker = new WaitingInvoker();
        var store = new StubStore
        {
            Status = LeaseStatus.Lost, StalledRenewal = stalledRenewal, HandlerStarted = invoker.Started, HandlerTimeout = TimeSpan.FromSeconds(5)
        };
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var executor = new JobExecutor(store, services.GetRequiredService<IServiceScopeFactory>(), [invoker],
            new FlywheelOptions { LeaseDuration = TimeSpan.FromMilliseconds(600) }, NullLogger<JobExecutor>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await executor.RunOnce(deadline.Token);
        if (!invoker.Cancelled || store.Commits != 0) throw new Exception("Lease loss did not prevent commit");
        string expectedReason = stalledRenewal ? "did not complete within" : "Storage rejected renewal";
        if (store.LeaseLossReason?.Contains(expectedReason, StringComparison.Ordinal) != true)
            throw new Exception("The renewal failure reason was not recorded.");
    }

    [Test]
    public async ValueTask TransientRenewalFailureCanRecoverWithinTheConfirmedLease(CancellationToken ct)
    {
        var store = new StubStore { Status = LeaseStatus.CancellationRequested, FailFirstRenewal = true, HandlerTimeout = TimeSpan.FromSeconds(5) };
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var executor = new JobExecutor(store, services.GetRequiredService<IServiceScopeFactory>(), [new WaitingInvoker()],
            new FlywheelOptions { LeaseDuration = TimeSpan.FromSeconds(1) }, NullLogger<JobExecutor>.Instance);
        await executor.RunOnce(ct);
        if (store.RenewalAttempts < 2 || store.LeaseLossReason is not null || store.Commits != 1 || store.Outcome != JobOutcome.Cancelled)
            throw new Exception("A temporary renewal error prevented the subsequent durable cancellation and fenced commit.");
    }

    [Test]
    public async ValueTask DiagnosticFailureDoesNotPreventLeaseLossCancellation(CancellationToken cancellationToken)
    {
        var invoker = new WaitingInvoker();
        var store = new StubStore
        {
            Status = LeaseStatus.Lost, FailDiagnostics = true, HandlerStarted = invoker.Started, HandlerTimeout = TimeSpan.FromSeconds(5)
        };
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var executor = new JobExecutor(store, services.GetRequiredService<IServiceScopeFactory>(), [invoker],
            new FlywheelOptions { LeaseDuration = TimeSpan.FromMilliseconds(600) }, NullLogger<JobExecutor>.Instance);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await executor.RunOnce(deadline.Token);
        if (!invoker.Cancelled) throw new Exception("The handler did not observe cancellation.");
        if (store.Commits != 0) throw new Exception("The worker committed after lease loss.");
        if (store.LeaseLossReason?.Contains("Storage rejected renewal", StringComparison.Ordinal) != true)
            throw new Exception($"Expected a rejected renewal diagnostic, got {store.LeaseLossReason ?? "none"}.");
    }

    [Test]
    public async ValueTask TimeoutAndDurableCancellationAreDistinct(CancellationToken cancellationToken)
    {
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        foreach (LeaseStatus status in new[] { Communication.Enums.LeaseStatus.Renewed, Communication.Enums.LeaseStatus.CancellationRequested })
        {
            var store = new StubStore { Status = status };
            var executor = new JobExecutor(store, services.GetRequiredService<IServiceScopeFactory>(), [new WaitingInvoker()],
                new FlywheelOptions { LeaseDuration = TimeSpan.FromMilliseconds(90) }, NullLogger<JobExecutor>.Instance);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await executor.RunOnce(deadline.Token);
            JobOutcome expected = status == Communication.Enums.LeaseStatus.Renewed ? Communication.Enums.JobOutcome.Failed : Communication.Enums.JobOutcome.Cancelled;
            string expectedError = status == Communication.Enums.LeaseStatus.Renewed
                ? "Execution exceeded its configured timeout" : "Cancellation requested";
            if (store.Error?.StartsWith(expectedError, StringComparison.Ordinal) != true) throw new Exception("Cancellation reason was misreported");
            if (store.Commits != 1 || store.Outcome != expected) throw new Exception("Incorrect cancellation outcome");
        }
    }
}
