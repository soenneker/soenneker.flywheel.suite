using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Soenneker.Flywheel.Communication.Dtos;
using Soenneker.Flywheel.Communication.Requests;
using Soenneker.Flywheel.Communication.Responses;
using Soenneker.Flywheel.Core.Stores.Abstract;

namespace Soenneker.Flywheel.Core.Tests.Runtime;

public sealed partial class RuntimeTests
{
    private sealed class StubStore : IJobStore, IJobChangeFeed, IWorkerJobStore, IJobLeaseDiagnosticsStore
    {
        private readonly Channel<JobChange> _changes = Channel.CreateUnbounded<JobChange>();
        public Communication.Enums.LeaseStatus Status;
        public Task HandlerStarted = Task.CompletedTask;
        public bool StalledRenewal;
        public bool FailFirstRenewal;
        public TimeSpan HandlerTimeout = TimeSpan.FromMilliseconds(150);
        public int RenewalAttempts;
        public bool FailDiagnostics;
        public string? LeaseLossReason;
        public Task<bool> RecordLeaseLoss(JobLease lease, string reason, CancellationToken cancellationToken = default)
        {
            LeaseLossReason = reason;
            if (FailDiagnostics) throw new InvalidOperationException("diagnostic storage unavailable");
            return Task.FromResult(true);
        }
        public int Commits;
        public string? Error;
        public Communication.Enums.JobOutcome Outcome;
        public int Interruptions;
        public int Quarantines;
        public Task<JobLease?> ClaimForWorker(string owner, TimeSpan duration, string applicationVersion,
            IReadOnlySet<string> jobNames, CancellationToken cancellationToken = default) =>
            jobNames.Contains("test") ? Claim(owner, duration, cancellationToken) : Task.FromResult<JobLease?>(null);
        public Task<JobLease?> ClaimForWorker(string owner, TimeSpan duration, string applicationVersion,
            IReadOnlySet<string> jobNames, string pool, CancellationToken cancellationToken = default) =>
            pool == "default" ? ClaimForWorker(owner, duration, applicationVersion, jobNames, cancellationToken) : Task.FromResult<JobLease?>(null);
        public Task<bool> Interrupt(JobLease lease, string error, CancellationToken cancellationToken = default)
        { Interruptions++; Error = error; return Task.FromResult(true); }
        public Task<bool> Quarantine(JobLease lease, string error, CancellationToken cancellationToken = default)
        { Quarantines++; Error = error; return Task.FromResult(true); }
        public Task<JobLease?> Claim(string owner, TimeSpan duration, CancellationToken cancellationToken = default) =>
            Task.FromResult<JobLease?>(new JobLease(new JobRecord { Id = "one", Name = "test", Payload = "{}", Attempt = 1,
                Policy = new JobPolicy { Timeout = HandlerTimeout } }, "token", 1));
        public async Task<Communication.Enums.LeaseStatus> Renew(JobLease lease, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref RenewalAttempts) == 1 && FailFirstRenewal) throw new TimeoutException();
            await HandlerStarted.WaitAsync(cancellationToken);
            if (StalledRenewal) await Task.Delay(Timeout.Infinite, CancellationToken.None);
            return Status;
        }
        public Task<bool> Finish(JobLease lease, Communication.Enums.JobOutcome outcome, string? error, TimeSpan retryDelay, CancellationToken cancellationToken = default)
        { Commits++; Error = error; Outcome = outcome; return Task.FromResult(true); }
        public Task<string> Enqueue(EnqueueRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> Cancel(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Maintain(int batchSize, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<JobRecord?> Get(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRecord>> List(int offset = 0, int count = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<JobSearchResult> Search(string? query, int offset = 0, int count = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> AddRecurring(string id, EnqueueRequest request, TimeSpan interval, CancellationToken cancellationToken = default, bool coalesceOccurrences = false) => throw new NotSupportedException();
        public IAsyncEnumerable<JobChange> Watch(CancellationToken cancellationToken = default) => _changes.Reader.ReadAllAsync(cancellationToken);
        public void Notify() => _changes.Writer.TryWrite(new JobChange("Job", "one"));
    }
}
