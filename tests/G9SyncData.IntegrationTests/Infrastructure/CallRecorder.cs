using G9SyncData.Client.Transport;
using G9SyncData.Protocol;

namespace G9SyncData.IntegrationTests.Infrastructure;

/// <summary>Passes every call through and counts it by operation.</summary>
internal sealed class CallRecorder(IG9SyncTransport inner) : IG9SyncTransport
{
    public Dictionary<string, int> Calls { get; } = [];

    public bool IsConnected => inner.IsConnected;

    public event Action<G9DtChangesAvailable>? ChangesAvailable
    {
        add => inner.ChangesAvailable += value;
        remove => inner.ChangesAvailable -= value;
    }

    public Task ConnectAsync(CancellationToken cancellationToken) => inner.ConnectAsync(cancellationToken);

    public Task<G9DtHelloResult> HelloAsync(G9DtHelloRequest request, CancellationToken cancellationToken)
    {
        Count("hello");
        return inner.HelloAsync(request, cancellationToken);
    }

    public Task<G9DtPushResult> PushAsync(G9DtPushRequest request, IAsyncEnumerable<G9DtSyncChunk> chunks, CancellationToken cancellationToken)
    {
        Count("push");
        return inner.PushAsync(request, chunks, cancellationToken);
    }

    public Task<G9DtPullPlan> PlanPullAsync(G9DtPullRequest request, CancellationToken cancellationToken)
    {
        Count("plan");
        return inner.PlanPullAsync(request, cancellationToken);
    }

    public IAsyncEnumerable<G9DtSyncChunk> PullAsync(string token, G9DtPullContinuation? continuation, CancellationToken cancellationToken)
    {
        Count("pull");
        return inner.PullAsync(token, continuation, cancellationToken);
    }

    public IAsyncEnumerable<G9DtSyncChunk> ReconcileAsync(G9DtReconcileRequest request, CancellationToken cancellationToken)
    {
        Count("reconcile");
        return inner.ReconcileAsync(request, cancellationToken);
    }

    public IAsyncEnumerable<G9DtSyncChunk> FetchRowsAsync(G9DtFetchRowsRequest request, CancellationToken cancellationToken)
    {
        Count("fetch");
        return inner.FetchRowsAsync(request, cancellationToken);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private void Count(string operation)
    {
        lock (Calls) Calls[operation] = Calls.GetValueOrDefault(operation) + 1;
    }
}
