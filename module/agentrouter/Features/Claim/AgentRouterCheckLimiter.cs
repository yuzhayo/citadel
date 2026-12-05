namespace Module.Agentrouter.Features.Claim;

/// <summary>Limits concurrent login/balance requests without choosing their route.</summary>
internal sealed class AgentRouterCheckLimiter
{
    private readonly SemaphoreSlim _checkSlots = new(4, 4);

    public async Task<IDisposable> EnterCheckAsync(CancellationToken cancellationToken)
    {
        await _checkSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new CheckSlot(_checkSlots);
    }

    private sealed class CheckSlot(SemaphoreSlim slots) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) slots.Release();
        }
    }
}
