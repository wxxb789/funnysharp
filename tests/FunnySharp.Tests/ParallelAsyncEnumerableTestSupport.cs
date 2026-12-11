using System.Collections.Generic;

namespace FunnySharp.Tests;

internal static class ParallelAsyncEnumerableTestSupport
{
    internal static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    internal static async Task<bool> AcknowledgeDeliveryAsync(ValueTask<bool> moveNext, Action acknowledge)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaiter = moveNext.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            ready.SetResult();
        }
        else
        {
            awaiter.UnsafeOnCompleted(() => _ = ready.TrySetResult());
        }

        await ready.Task.WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
        // A public MoveNext completion is ready, not merely a selector callback entered.
        // Record readiness before GetResult can release the library's admission slot.
        // GetResult is still called exactly once; a false/fault result fails the caller.
        acknowledge();
        return awaiter.GetResult();
    }

    internal static async Task ConsumeOneAsync<T>(IAsyncEnumerable<T> source)
    {
        await foreach (var _ in source)
        {
            break;
        }
    }

    internal static async ValueTask<int> FinishAfterCancellationAsync(
        CancellationToken cancellationToken,
        TaskCompletionSource cancellationObserved,
        Task<int> finish)
    {
        using var registration = cancellationToken.Register(() => _ = cancellationObserved.TrySetResult());
        await cancellationObserved.Task;
        return await finish;
    }

    internal static async ValueTask<int> CompleteAfterCancellationAsync(
        CancellationToken cancellationToken,
        TaskCompletionSource cancellationObserved,
        int result)
    {
        using var registration = cancellationToken.Register(() => _ = cancellationObserved.TrySetResult());
        await cancellationObserved.Task;
        return result;
    }

    internal static async ValueTask<int> WaitForCancellationAsync(
        CancellationToken cancellationToken,
        TaskCompletionSource started)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    internal static async ValueTask<int> YieldAsync(int value)
    {
        await Task.Yield();
        return value;
    }

    internal static async ValueTask<int> ThrowAfterCancellationAsync(
        CancellationToken cancellationToken,
        OperationCanceledException exception)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw exception;
        }

        return 0;
    }

    internal static async IAsyncEnumerable<T> AsyncValues<T>(params T[] values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }
    }

    internal sealed class ProbeAsyncEnumerable<T>(
        IReadOnlyList<T> values,
        Exception? moveNextExceptionAfterValues = null,
        Exception? disposeException = null) : IAsyncEnumerable<T>
    {
        private readonly TaskCompletionSource exhausted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int EnumeratorCount { get; private set; }

        public int ItemsYielded { get; private set; }

        public int DisposeCount { get; private set; }

        public CancellationToken ReceivedToken { get; private set; }

        public Task WaitForExhaustionAsync() => exhausted.Task;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            EnumeratorCount++;
            ReceivedToken = cancellationToken;
            return new Enumerator(this, values, moveNextExceptionAfterValues, disposeException);
        }

        private sealed class Enumerator(
            ProbeAsyncEnumerable<T> owner,
            IReadOnlyList<T> values,
            Exception? moveNextExceptionAfterValues,
            Exception? disposeException) : IAsyncEnumerator<T>
        {
            private int index = -1;

            public T Current => values[index];

            public ValueTask<bool> MoveNextAsync()
            {
                var nextIndex = index + 1;
                if (nextIndex < values.Count)
                {
                    index = nextIndex;
                    owner.ItemsYielded++;
                    return ValueTask.FromResult(true);
                }

                owner.exhausted.TrySetResult();
                return moveNextExceptionAfterValues is null
                    ? ValueTask.FromResult(false)
                    : ValueTask.FromException<bool>(moveNextExceptionAfterValues);
            }

            public ValueTask DisposeAsync()
            {
                owner.DisposeCount++;
                return disposeException is null
                    ? ValueTask.CompletedTask
                    : ValueTask.FromException(disposeException);
            }
        }
    }

    internal sealed class FaultAfterCancellationAsyncEnumerable<T>(T value, Exception failure) : IAsyncEnumerable<T>
    {
        private readonly TaskCompletionSource pendingMoveNext = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount { get; private set; }

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Enumerator(this, value, failure, cancellationToken);

        public Task WaitForPendingMoveNextAsync() => pendingMoveNext.Task;

        private sealed class Enumerator(
            FaultAfterCancellationAsyncEnumerable<T> owner,
            T value,
            Exception failure,
            CancellationToken cancellationToken) : IAsyncEnumerator<T>
        {
            private bool yielded;

            public T Current => value;

            public ValueTask<bool> MoveNextAsync()
            {
                if (!yielded)
                {
                    yielded = true;
                    return ValueTask.FromResult(true);
                }

                owner.pendingMoveNext.TrySetResult();
                return WaitForCancellationAsync();
            }

            public ValueTask DisposeAsync()
            {
                owner.DisposeCount++;
                return ValueTask.CompletedTask;
            }

            private async ValueTask<bool> WaitForCancellationAsync()
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw failure;
                }

                return false;
            }
        }
    }

    internal sealed class CancellationIgnoringAsyncEnumerable<T>(IReadOnlyList<T> values) : IAsyncEnumerable<T>
    {
        private readonly TaskCompletionSource cancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource pendingMoveNext = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseMoveNext = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount { get; private set; }

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            cancellationToken.Register(() => cancellation.TrySetResult());
            return new Enumerator(this, values);
        }

        public Task WaitForCancellationAsync() => cancellation.Task;

        public Task WaitForPendingMoveNextAsync() => pendingMoveNext.Task;

        public void ReleasePendingMoveNext() => releaseMoveNext.TrySetResult();

        private sealed class Enumerator(
            CancellationIgnoringAsyncEnumerable<T> owner,
            IReadOnlyList<T> values) : IAsyncEnumerator<T>
        {
            private int index = -1;

            public T Current => values[index];

            public async ValueTask<bool> MoveNextAsync()
            {
                var next = index + 1;
                if (next >= values.Count)
                {
                    return false;
                }

                if (next > 0)
                {
                    owner.pendingMoveNext.TrySetResult();
                    await owner.releaseMoveNext.Task.ConfigureAwait(false);
                }

                index = next;
                return true;
            }

            public ValueTask DisposeAsync()
            {
                owner.DisposeCount++;
                return ValueTask.CompletedTask;
            }
        }
    }
}

internal static class ParallelAsyncEnumerableTestExtensions
{
    internal static IAsyncEnumerable<TResult> SelectParallel<TSource, TResult>(
        this IAsyncEnumerable<TSource> source,
        int maxConcurrency,
        Func<TSource, ValueTask<TResult>> selector,
        bool completionOrder) => completionOrder
        ? source.SelectParallelCompletionOrderValueAsync(maxConcurrency, selector)
        : source.SelectParallelValueAsync(maxConcurrency, selector);

    internal static IAsyncEnumerable<TResult> SelectParallel<TSource, TResult>(
        this IAsyncEnumerable<TSource> source,
        int maxConcurrency,
        Func<TSource, CancellationToken, ValueTask<TResult>> selector,
        bool completionOrder) => completionOrder
        ? source.SelectParallelCompletionOrderValueAsync(maxConcurrency, selector)
        : source.SelectParallelValueAsync(maxConcurrency, selector);
}
