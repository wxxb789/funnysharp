using System.Collections.Generic;
using static FunnySharp.Tests.ParallelAsyncEnumerableTestSupport;

namespace FunnySharp.Tests;

#pragma warning disable xUnit1051

public sealed class ParallelAsyncEnumerableDeliveryAndFaultsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectorFailureRetainsAnUnrelatedCanceledSibling(bool completionOrder)
    {
        using var unrelatedCancellation = new CancellationTokenSource();
        unrelatedCancellation.Cancel();
        var primaryException = new InvalidOperationException("primary");
        var siblingCancellation = new OperationCanceledException(unrelatedCancellation.Token);
        var primary = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = AsyncValues(0, 1).SelectParallel(2, (value, token) =>
        {
            if (value == 0)
            {
                return new ValueTask<int>(primary.Task);
            }

            siblingStarted.TrySetResult();
            return ThrowAfterCancellationAsync(token, siblingCancellation);
        }, completionOrder).ToListAsync().AsTask();

        await siblingStarted.Task.WaitAsync(GateTimeout);
        primary.SetException(primaryException);

        var actual = await Assert.ThrowsAsync<AggregateException>(() => operation.WaitAsync(GateTimeout));

        Assert.Collection(
            actual.InnerExceptions,
            failure => Assert.Same(primaryException, failure),
            failure => Assert.Same(siblingCancellation, failure));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservesSelectorAndSourceFaultsByIdentity(bool completionOrder)
    {
        var selectorException = new InvalidOperationException("selector");
        var selectorSource = new ProbeAsyncEnumerable<int>([1]);

        var selectorActual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await selectorSource.SelectParallel(
                1,
                _ => ValueTask.FromException<int>(selectorException),
                completionOrder).ToListAsync());

        var sourceException = new InvalidOperationException("source");
        var source = new ProbeAsyncEnumerable<int>([1], moveNextExceptionAfterValues: sourceException);
        var selectorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectorCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceOperation = source.SelectParallel(2, (_, token) =>
        {
            selectorStarted.TrySetResult();
            return CompleteAfterCancellationAsync(token, selectorCanceled, 1);
        }, completionOrder).ToListAsync().AsTask();

        await selectorStarted.Task;
        await selectorCanceled.Task;
        var sourceActual = await Assert.ThrowsAsync<InvalidOperationException>(() => sourceOperation);

        Assert.Same(selectorException, selectorActual);
        Assert.Same(sourceException, sourceActual);
        Assert.Equal(1, selectorSource.DisposeCount);
        Assert.Equal(1, source.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropagatesDisposeFaultByIdentity(bool completionOrder)
    {
        var expected = new InvalidOperationException("dispose");
        var source = new ProbeAsyncEnumerable<int>([1], disposeException: expected);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await source.SelectParallel(1, static value => ValueTask.FromResult(value), completionOrder).ToListAsync());

        Assert.Same(expected, actual);
        Assert.Equal(1, source.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsumesEachSelectorValueTaskOnce(bool completionOrder)
    {
        var selector = new CountingValueTaskSource<int>(7);

        var values = await AsyncValues(1)
            .SelectParallel(1, _ => selector.CreateValueTask(), completionOrder)
            .ToListAsync();

        Assert.Equal([7], values);
        Assert.Equal(1, selector.GetResultCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowsSelectorsToShareTheSameTask(bool completionOrder)
    {
        var shared = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectorsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectorCount = 0;
        var operation = AsyncValues(1, 2).SelectParallel(2, _ =>
        {
            if (Interlocked.Increment(ref selectorCount) == 2)
            {
                selectorsStarted.TrySetResult();
            }

            return new ValueTask<int>(shared.Task);
        }, completionOrder).ToArrayAsync(TestContext.Current.CancellationToken).AsTask();

        await selectorsStarted.Task.WaitAsync(GateTimeout);
        shared.SetResult(7);

        var values = await operation.WaitAsync(GateTimeout);
        Assert.Equal([7, 7], values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowsImmediateSequentialMoveNextCalls(bool completionOrder)
    {
        var expected = Enumerable.Range(0, 64).ToArray();

        for (var iteration = 0; iteration < 32; iteration++)
        {
            var actual = await AsyncValues(expected)
                .SelectParallel(4, YieldAsync, completionOrder)
                .ToArrayAsync(TestContext.Current.CancellationToken);

            // Source order must deliver exactly; completion order may deliver any permutation.
            if (completionOrder)
            {
                Assert.Equal(expected, actual.Order());
            }
            else
            {
                Assert.Equal(expected, actual);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YieldsNothingForAnEmptySource(bool completionOrder)
    {
        var source = new ProbeAsyncEnumerable<int>([]);

        var values = await source.SelectParallel(
                2,
                static value => ValueTask.FromResult(value),
                completionOrder)
            .ToListAsync();

        Assert.Empty(values);
        Assert.Equal(1, source.EnumeratorCount);
        Assert.Equal(1, source.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectParallelRoutesCompletionOrderTrueToCompletionOrderDelivery(bool tokenAware)
    {
        var source = new ProbeAsyncEnumerable<int>([1, 2]);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        ValueTask<int> Selector(int value) => value == 1
            ? new ValueTask<int>(first.Task)
            : ValueTask.FromResult(20);

        // The guard pins both factory overloads: the method-group selector binds the
        // non-token overload, the two-parameter lambda the token-aware one.
        var pipeline = tokenAware
            ? source.SelectParallel(
                3,
                (value, _) => Selector(value),
                completionOrder: true)
            : source.SelectParallel(
                3,
                Selector,
                completionOrder: true);

        await using var enumerator = pipeline.GetAsyncEnumerator();
        Task<bool>? firstPull = null;
        try
        {
            var sourceExhausted = source.WaitForExhaustionAsync().WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
            firstPull = enumerator.MoveNextAsync().AsTask();
            await sourceExhausted;

            // The completed second selector is published before the producer asks
            // for source exhaustion, so releasing the first cannot change this order.
            first.SetResult(10);
            Assert.True(await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(20, enumerator.Current);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout));
            Assert.Equal(10, enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout));
            Assert.Equal(1, source.DisposeCount);
        }
        finally
        {
            first.TrySetResult(10);
            if (firstPull is not null)
            {
                _ = await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectParallelRoutesCompletionOrderFalseToSourceOrderDelivery(bool tokenAware)
    {
        var source = new ProbeAsyncEnumerable<int>([1, 2]);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        ValueTask<int> Selector(int value) => value == 1
            ? new ValueTask<int>(first.Task)
            : ValueTask.FromResult(20);

        // The guard pins both factory overloads: the method-group selector binds the
        // non-token overload, the two-parameter lambda the token-aware one.
        var pipeline = tokenAware
            ? source.SelectParallel(
                3,
                (value, _) => Selector(value),
                completionOrder: false)
            : source.SelectParallel(
                3,
                Selector,
                completionOrder: false);

        await using var enumerator = pipeline.GetAsyncEnumerator();
        Task<bool>? firstPull = null;
        try
        {
            var sourceExhausted = source.WaitForExhaustionAsync().WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
            firstPull = enumerator.MoveNextAsync().AsTask();
            await sourceExhausted;

            // With completion-order routing, 20 is already published at exhaustion.
            // A wrong route therefore fails on Current, not on elapsed silence.
            first.SetResult(10);
            Assert.True(await firstPull.WaitAsync(GateTimeout));
            Assert.Equal(10, enumerator.Current);

            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout));
            Assert.Equal(20, enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout));
            Assert.Equal(1, source.DisposeCount);
        }
        finally
        {
            first.TrySetResult(10);
            if (firstPull is not null)
            {
                _ = await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task SelectParallelCompletionOrderValueAsyncDeliversResultsInCompletionOrder()
    {
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = AsyncValues(1, 2, 3).SelectParallelCompletionOrderValueAsync(3, value => value switch
        {
            1 => new ValueTask<int>(first.Task),
            2 => new ValueTask<int>(second.Task),
            _ => new ValueTask<int>(third.Task),
        });

        await using var enumerator = pipeline.GetAsyncEnumerator();

        third.SetResult(30);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(30, enumerator.Current);
        Assert.False(first.Task.IsCompleted);
        Assert.False(second.Task.IsCompleted);

        first.SetResult(10);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(10, enumerator.Current);

        second.SetResult(20);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(20, enumerator.Current);
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task SelectParallelCompletionOrderValueAsyncBoundsUndeliveredWorkAndKeepsStreaming()
    {
        var source = new ProbeAsyncEnumerable<int>([1, 2, 3]);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgedDeliveries = 0;
        var retainedAdmissionHighWater = 0;
        var thirdStartedBeforeFirstDelivery = false;

        var pipeline = source.SelectParallelCompletionOrderValueAsync(2, value =>
        {
            var deliveries = Volatile.Read(ref acknowledgedDeliveries);
            retainedAdmissionHighWater = Math.Max(retainedAdmissionHighWater, source.ItemsYielded - deliveries);
            switch (value)
            {
                case 1:
                    firstStarted.TrySetResult();
                    return new ValueTask<int>(first.Task);
                case 2:
                    secondStarted.TrySetResult();
                    return new ValueTask<int>(second.Task);
                case 3:
                    thirdStartedBeforeFirstDelivery = deliveries == 0;
                    thirdStarted.TrySetResult();
                    return new ValueTask<int>(third.Task);
                default:
                    throw new InvalidOperationException("Unexpected source item.");
            }
        });

        var enumerator = pipeline.GetAsyncEnumerator();
        Task<bool>? firstPull = null;
        var initialAdmissions = Task.WhenAll(firstStarted.Task, secondStarted.Task)
            .WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
        var thirdAdmission = thirdStarted.Task.WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
        try
        {
            // Already completed on admission: its observer publishes synchronously.
            second.SetResult(20);
            firstPull = AcknowledgeDeliveryAsync(
                enumerator.MoveNextAsync(),
                () => Interlocked.Increment(ref acknowledgedDeliveries));
            await initialAdmissions;

            Assert.True(await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(20, enumerator.Current);
            await thirdAdmission;
            Assert.False(thirdStartedBeforeFirstDelivery);
            Assert.Equal(2, retainedAdmissionHighWater);
            Assert.Equal(3, source.ItemsYielded);

            first.SetResult(10);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(10, enumerator.Current);

            third.SetResult(30);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(30, enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(1, source.DisposeCount);
        }
        finally
        {
            first.TrySetResult(10);
            second.TrySetResult(20);
            third.TrySetResult(30);
            try
            {
                if (firstPull is not null)
                {
                    _ = await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
                }
            }
            finally
            {
                await enumerator.DisposeAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task SelectParallelCompletionOrderValueAsyncDeliversResultsAfterSourceExhaustion()
    {
        var source = new ProbeAsyncEnumerable<int>([1, 2]);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The spare slot lets the producer reach actual exhaustion while both selectors are held.
        var pipeline = source.SelectParallelCompletionOrderValueAsync(3, value => value == 1
            ? new ValueTask<int>(first.Task)
            : new ValueTask<int>(second.Task));

        var enumerator = pipeline.GetAsyncEnumerator();
        Task<bool>? firstPull = null;
        var sourceExhausted = source.WaitForExhaustionAsync().WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
        try
        {
            firstPull = enumerator.MoveNextAsync().AsTask();
            await sourceExhausted;
            Assert.Equal(2, source.ItemsYielded);

            second.SetResult(20);
            Assert.True(await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(20, enumerator.Current);

            first.SetResult(10);
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(10, enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken));
            Assert.Equal(1, source.DisposeCount);
        }
        finally
        {
            first.TrySetResult(10);
            second.TrySetResult(20);
            try
            {
                if (firstPull is not null)
                {
                    _ = await firstPull.WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
                }
            }
            finally
            {
                await enumerator.DisposeAsync().AsTask().WaitAsync(GateTimeout, TestContext.Current.CancellationToken);
            }
        }
    }
}

#pragma warning restore xUnit1051
