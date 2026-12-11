using FirebirdStudio.Application.Connections;

namespace FirebirdStudio.Infrastructure.Connections;

internal sealed class SqlEditorTransactionLease(ISqlEditorTransaction transaction, CancellationToken lifetime) : ISqlEditorTransaction
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsOpen => !_finished.Task.IsCompleted && !lifetime.IsCancellationRequested;
    public Task Completion => _finished.Task;

    public Task<SqlExecutionResult> ExecuteAsync(string sql, IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken cancellationToken) =>
        ExecuteUnderGateAsync(token => transaction.ExecuteAsync(sql, parameters, token), cancellationToken);

    public Task<SqlExecutionResult> ReadPagesAsync(string sql, IReadOnlyDictionary<string, object?>? parameters,
        int pageSize, Func<SqlExecutionResult, CancellationToken, Task<bool>> continueAfterPage,
        CancellationToken cancellationToken) =>
        ExecuteUnderGateAsync(token => transaction.ReadPagesAsync(sql, parameters, pageSize, continueAfterPage, token), cancellationToken);

    public Task<bool> StageTableRecordDeletionAsync(string tableName, TableRecord original,
        CancellationToken cancellationToken) =>
        ExecuteUnderGateAsync(token => transaction.StageTableRecordDeletionAsync(tableName, original, token), cancellationToken);

    private async Task<TResult> ExecuteUnderGateAsync<TResult>(Func<CancellationToken, Task<TResult>> execute,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!IsOpen)
                throw new InvalidOperationException("The editor transaction is closed.");
            return await execute(linked.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task FinishAsync(bool commit)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (commit)
                lifetime.ThrowIfCancellationRequested();
            if (_finished.Task.IsCompleted)
                return;
            await transaction.FinishAsync(commit).ConfigureAwait(false);
            _finished.TrySetResult();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await FinishAsync(commit: false).ConfigureAwait(false); }
        finally { _finished.TrySetResult(); }
    }

    public async Task ShutdownAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _finished.TrySetResult();
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
