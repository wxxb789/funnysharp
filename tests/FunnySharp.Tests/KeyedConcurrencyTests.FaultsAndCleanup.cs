using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks.Sources;

namespace FunnySharp.Tests;

#pragma warning disable xUnit1051

public sealed partial class KeyedConcurrencyTests
{
    [Fact]
    public async Task ReadyKeysAreStartedFairlyAfterAnActiveHotKeyCompletes()
    {
        var a1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var b1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a2Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var b1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = AsyncValues(new Item("A", 1), new Item("A", 2), new Item("B", 1));

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static item => item.Key,
            1,
            2,
            async (item, _) =>
            {
                var name = item.Key + item.Sequence;
                switch (name)
                {
                    case "A1":
                        a1Started.TrySetResult();
                        await a1Gate.Task.ConfigureAwait(false);
                        break;
                    case "A2":
                        a2Started.TrySetResult();
                        await a2Gate.Task.ConfigureAwait(false);
                        break;
                    default:
                        b1Started.TrySetResult();
                        await b1Gate.Task.ConfigureAwait(false);
                        break;
                }

                return Result<int, string>.Success(item.Sequence);
            });

        await using var enumerator = pipeline.GetAsyncEnumerator();
        var firstPull = PullAsync(enumerator);

        await a1Started.Task.WaitAsync(GateTimeout);
        Assert.False(a2Started.Task.IsCompleted);
        Assert.False(b1Started.Task.IsCompleted);

        a1Gate.SetResult();
        Assert.True(await firstPull.WaitAsync(GateTimeout));
        Assert.Equal("A", enumerator.Current.Key);

        await b1Started.Task.WaitAsync(GateTimeout);
        Assert.False(a2Started.Task.IsCompleted);

        b1Gate.SetResult();
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("B", enumerator.Current.Key);

        await a2Started.Task.WaitAsync(GateTimeout);
        a2Gate.SetResult();
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("A", enumerator.Current.Key);
        Assert.False(await PullAsync(enumerator).WaitAsync(GateTimeout));
    }

    [Fact]
    public async Task IndependentCallbackFaultsAreAggregatedWithoutLosingTheSecond()
    {
        var first = new InvalidOperationException("first fault");
        var second = new ArgumentException("second fault");
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = AsyncValues(new Item("A", 1), new Item("B", 1));

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync<Item, string, int, string>(
            static item => item.Key,
            2,
            2,
            async (item, cancellationToken) =>
            {
                if (item.Key == "A")
                {
                    cancellationToken.Register(() => terminalRecorded.TrySetResult());
                    firstStarted.TrySetResult();
                    await firstGate.Task.ConfigureAwait(false);
                    throw first;
                }

                secondStarted.TrySetResult();
                await secondGate.Task.ConfigureAwait(false);
                throw second;
            });

        var enumerator = pipeline.GetAsyncEnumerator();
        var pull = PullAsync(enumerator);

        await firstStarted.Task.WaitAsync(GateTimeout);
        await secondStarted.Task.WaitAsync(GateTimeout);
        firstGate.SetResult();
        await terminalRecorded.Task.WaitAsync(GateTimeout);
        secondGate.SetResult();

        var actual = await Assert.ThrowsAsync<AggregateException>(() => pull.WaitAsync(GateTimeout));
        Assert.Contains(actual.InnerExceptions, exception => ReferenceEquals(exception, first));
        Assert.Contains(actual.InnerExceptions, exception => ReferenceEquals(exception, second));
        Assert.Equal(1, source.DisposeCount);

        var disposalFailure = await Assert.ThrowsAsync<ArgumentException>(
            () => enumerator.DisposeAsync().AsTask());
        Assert.Same(second, disposalFailure);
    }

    [Fact]
    public async Task DisposalDuringACallbackFaultObservesTheFault()
    {
        var expected = new InvalidOperationException("fault during disposal");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = AsyncValues(1);

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync<int, int, int, string>(
            static value => value,
            1,
            1,
            async (value, _) =>
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                throw expected;
            });

        var enumerator = pipeline.GetAsyncEnumerator();
        var pull = PullAsync(enumerator);

        await started.Task.WaitAsync(GateTimeout);
        var disposal = enumerator.DisposeAsync().AsTask();
        await Task.Yield();
        Assert.False(disposal.IsCompleted);

        gate.SetResult();
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => disposal.WaitAsync(GateTimeout));
        Assert.Same(expected, actual);
        Assert.Equal(1, source.DisposeCount);

        var pullFailure = await Record.ExceptionAsync(() => pull.WaitAsync(GateTimeout));
        Assert.NotNull(pullFailure);
        Assert.True(
            ReferenceEquals(pullFailure, expected) ||
            (pullFailure is AggregateException aggregate &&
             aggregate.InnerExceptions.Any(exception => ReferenceEquals(exception, expected))),
            "The in-flight pull must observe the callback fault.");
    }

    [Fact]
    public async Task BufferedSuccessIsYieldedBeforeTheTerminalCallbackFault()
    {
        var fault = new InvalidOperationException("terminal callback fault");
        var terminalRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = AsyncValues(new Item("A", 1), new Item("B", 1), new Item("C", 1));

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static item => item.Key,
            2,
            3,
            (item, cancellationToken) =>
            {
                if (item.Key == "C")
                {
                    cancellationToken.Register(() => terminalRecorded.TrySetResult());
                    throw fault;
                }

                return ValueTask.FromResult(Result<int, string>.Success(item.Sequence));
            });

        await using var enumerator = pipeline.GetAsyncEnumerator();

        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("A", enumerator.Current.Key);
        await terminalRecorded.Task.WaitAsync(GateTimeout);

        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("B", enumerator.Current.Key);
        Assert.True(enumerator.Current.Outcome.IsSuccess);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Same(fault, actual);
        Assert.Equal(1, source.DisposeCount);
    }

    [Fact]
    public async Task BufferedSuccessAfterTerminalCallbackFaultDoesNotStartAPendingCallback()
    {
        var fault = new InvalidOperationException("terminal callback fault");
        var cStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eStarts = 0;
        var source = AsyncValues(
            new Item("A", 1),
            new Item("B", 1),
            new Item("C", 1),
            new Item("D", 1),
            new Item("E", 1));

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            item =>
            {
                if (item.Key == "E")
                {
                    eRead.TrySetResult();
                }

                return item.Key;
            },
            3,
            5,
            async (item, cancellationToken) =>
            {
                switch (item.Key)
                {
                    case "C":
                        cStarted.TrySetResult();
                        await cGate.Task.ConfigureAwait(false);
                        cancellationToken.Register(() => terminalRecorded.TrySetResult());
                        throw fault;
                    case "D":
                        dStarted.TrySetResult();
                        break;
                    case "E":
                        // Ignores the token, so cancellation alone cannot prevent this start.
                        Interlocked.Increment(ref eStarts);
                        break;
                }

                return Result<int, string>.Success(item.Sequence);
            });

        await using var enumerator = pipeline.GetAsyncEnumerator();
        var firstPull = PullAsync(enumerator);

        // A, B, and C start. Reading A releases a slot, which starts D, leaving E
        // pending when C's callback faults.
        await cStarted.Task.WaitAsync(GateTimeout);
        Assert.True(await firstPull.WaitAsync(GateTimeout));
        Assert.Equal("A", enumerator.Current.Key);
        await dStarted.Task.WaitAsync(GateTimeout);
        await eRead.Task.WaitAsync(GateTimeout);

        cGate.SetResult();
        await terminalRecorded.Task.WaitAsync(GateTimeout);

        // B and D were buffered before the fault. Draining them releases concurrency
        // slots; E must not be started from those releases.
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("B", enumerator.Current.Key);
        Assert.True(enumerator.Current.Outcome.IsSuccess);
        Assert.Equal(0, Volatile.Read(ref eStarts));

        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("D", enumerator.Current.Key);
        Assert.True(enumerator.Current.Outcome.IsSuccess);
        Assert.Equal(0, Volatile.Read(ref eStarts));

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Same(fault, actual);
        Assert.Equal(0, Volatile.Read(ref eStarts));
        Assert.Equal(1, source.DisposeCount);
    }

    [Fact]
    public async Task BufferedSuccessAfterTerminalSourceFaultDoesNotStartAPendingTokenlessCallback()
    {
        var fault = new IOException("terminal source fault");
        var dStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eStarts = 0;
        var source = new ControlledAsyncEnumerable<Item>(
            [
                new Item("A", 1),
                new Item("B", 1),
                new Item("C", 1),
                new Item("D", 1),
                new Item("E", 1),
                new Item("F", 1),
            ],
            beforeYield: async (index, cancellationToken) =>
            {
                if (index < 5)
                {
                    return;
                }

                cancellationToken.Register(() => terminalRecorded.TrySetResult());
                faultArrived.TrySetResult();
                await faultGate.Task.ConfigureAwait(false);
                throw fault;
            });

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            item =>
            {
                if (item.Key == "E")
                {
                    eRead.TrySetResult();
                }

                return item.Key;
            },
            3,
            5,
            async item =>
            {
                switch (item.Key)
                {
                    case "D":
                        dStarted.TrySetResult();
                        break;
                    case "E":
                        // The tokenless overload gives this callback no token to observe.
                        Interlocked.Increment(ref eStarts);
                        break;
                }

                return Result<int, string>.Success(item.Sequence);
            });

        await using var enumerator = pipeline.GetAsyncEnumerator();
        var firstPull = PullAsync(enumerator);

        // A, B, and C start. Reading A releases a slot, which starts D, leaving E
        // pending when the source faults.
        Assert.True(await firstPull.WaitAsync(GateTimeout));
        Assert.Equal("A", enumerator.Current.Key);
        await dStarted.Task.WaitAsync(GateTimeout);
        await eRead.Task.WaitAsync(GateTimeout);
        await faultArrived.Task.WaitAsync(GateTimeout);

        faultGate.SetResult();
        await terminalRecorded.Task.WaitAsync(GateTimeout);

        // B, C, and D were buffered before the fault. Draining them releases
        // concurrency slots; E must not be started from those releases.
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("B", enumerator.Current.Key);
        Assert.True(enumerator.Current.Outcome.IsSuccess);
        Assert.Equal(0, Volatile.Read(ref eStarts));

        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("C", enumerator.Current.Key);
        Assert.True(enumerator.Current.Outcome.IsSuccess);
        Assert.Equal(0, Volatile.Read(ref eStarts));

        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("D", enumerator.Current.Key);
        Assert.True(enumerator.Current.Outcome.IsSuccess);
        Assert.Equal(0, Volatile.Read(ref eStarts));

        var actual = await Assert.ThrowsAsync<IOException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Same(fault, actual);
        Assert.Equal(0, Volatile.Read(ref eStarts));
        Assert.Equal(1, source.DisposeCount);
    }

    [Fact]
    public async Task SourceDisposeFaultIsRetainedAfterCleanCompletion()
    {
        var expected = new IOException("source dispose fault");
        var source = new ControlledAsyncEnumerable<int>([1], disposeFault: expected);

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static value => value,
            1,
            1,
            static value => ValueTask.FromResult(Result<int, string>.Success(value)));

        var enumerator = pipeline.GetAsyncEnumerator();
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));

        var actual = await Assert.ThrowsAsync<IOException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Same(expected, actual);
        Assert.Equal(1, source.DisposeCount);

        var disposalFailure = await Assert.ThrowsAsync<IOException>(
            () => enumerator.DisposeAsync().AsTask());
        Assert.Same(expected, disposalFailure);
    }

    [Fact]
    public async Task SourceAndSourceDisposeFaultsAreAggregatedAfterThePrimaryFailure()
    {
        var sourceFault = new IOException("source fault");
        var disposeFault = new InvalidOperationException("source dispose fault");
        var source = new ControlledAsyncEnumerable<int>(
            [1, 2],
            beforeYield: (index, _) => index == 1
                ? ValueTask.FromException(sourceFault)
                : ValueTask.CompletedTask,
            disposeFault: disposeFault);

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static value => value,
            1,
            1,
            static value => ValueTask.FromResult(Result<int, string>.Success(value)));

        var enumerator = pipeline.GetAsyncEnumerator();
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));

        var actual = await Assert.ThrowsAsync<AggregateException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Contains(actual.InnerExceptions, exception => ReferenceEquals(exception, sourceFault));
        Assert.Contains(actual.InnerExceptions, exception => ReferenceEquals(exception, disposeFault));
        Assert.Equal(1, source.DisposeCount);

        var disposalFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => enumerator.DisposeAsync().AsTask());
        Assert.Same(disposeFault, disposalFailure);
    }

    [Fact]
    public async Task CancellationCallbackFailureIsAggregatedWithTheCallbackFault()
    {
        var selectorFault = new ApplicationException("selector fault");
        var cancellationFault = new InvalidOperationException("cancellation callback fault");
        var source = AsyncValues(1);

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static value => value,
            1,
            1,
            (value, cancellationToken) =>
            {
                cancellationToken.Register(() => throw cancellationFault);
                return ValueTask.FromException<Result<int, string>>(selectorFault);
            });

        var enumerator = pipeline.GetAsyncEnumerator();
        var actual = await Assert.ThrowsAsync<AggregateException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Contains(actual.InnerExceptions, exception => ReferenceEquals(exception, selectorFault));
        Assert.Contains(
            actual.InnerExceptions,
            exception => ReferenceEquals(exception, cancellationFault));
        Assert.Equal(1, source.DisposeCount);

        var disposalFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => enumerator.DisposeAsync().AsTask());
        Assert.Same(cancellationFault, disposalFailure);
    }

    [Fact]
    public async Task ConcurrentDisposeCallsShareTheSameCleanup()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = AsyncValues(1);

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static value => value,
            1,
            1,
            async (value, _) =>
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                return Result<int, string>.Success(value);
            });

        var enumerator = pipeline.GetAsyncEnumerator();
        var pull = PullAsync(enumerator);

        await started.Task.WaitAsync(GateTimeout);
        var first = enumerator.DisposeAsync().AsTask();
        var second = enumerator.DisposeAsync().AsTask();
        await Task.Yield();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(GateTimeout);
        Assert.Equal(1, source.DisposeCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pull.WaitAsync(GateTimeout));
    }

    [Fact]
    public async Task HotKeyFillsThePendingBufferAndBlocksLaterKeys()
    {
        const int maxConcurrency = 2;
        const int maxBufferedItems = 2;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourthReadAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fifthReadAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new ControlledAsyncEnumerable<Item>(
            [
                new("A", 1),
                new("A", 2),
                new("A", 3),
                new("A", 4),
                new("B", 1),
            ],
            beforeYield: (index, _) =>
            {
                if (index == 3)
                {
                    fourthReadAttempted.TrySetResult();
                }

                if (index == 4)
                {
                    fifthReadAttempted.TrySetResult();
                }

                return ValueTask.CompletedTask;
            });

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static item => item.Key,
            maxConcurrency,
            maxBufferedItems,
            async (item, _) =>
            {
                if (item.Key == "A" && item.Sequence == 1)
                {
                    firstStarted.TrySetResult();
                    await firstGate.Task.ConfigureAwait(false);
                }
                else if (item.Key == "A" && item.Sequence == 2)
                {
                    secondStarted.TrySetResult();
                    await secondGate.Task.ConfigureAwait(false);
                }

                return Result<int, string>.Success(item.Sequence);
            });

        await using var enumerator = pipeline.GetAsyncEnumerator();
        var firstPull = PullAsync(enumerator);

        await firstStarted.Task.WaitAsync(GateTimeout);
        Assert.Equal(maxConcurrency + maxBufferedItems - 1, source.ItemsYielded);
        Assert.False(fourthReadAttempted.Task.IsCompleted);

        firstGate.SetResult();
        Assert.True(await firstPull.WaitAsync(GateTimeout));
        Assert.Equal("A", enumerator.Current.Key);
        await secondStarted.Task.WaitAsync(GateTimeout);
        await fourthReadAttempted.Task.WaitAsync(GateTimeout);
        Assert.Equal(maxConcurrency + maxBufferedItems, source.ItemsYielded);
        Assert.False(fifthReadAttempted.Task.IsCompleted);

        secondGate.SetResult();
        Assert.True(await PullAsync(enumerator).WaitAsync(GateTimeout));
        await fifthReadAttempted.Task.WaitAsync(GateTimeout);

        while (await PullAsync(enumerator).WaitAsync(GateTimeout))
        {
        }

        Assert.Equal(1, source.DisposeCount);
    }

    [Fact]
    public async Task MalformedValueTaskStartFailureSettlesCleanupWithoutHanging()
    {
        var source = AsyncValues(1);

        var pipeline = source.SelectParallelByKeyCompletionOrderValueAsync(
            static value => value,
            1,
            1,
            static _ => new ThrowingValueTaskSource<Result<int, string>>().CreateValueTask());

        await using var enumerator = pipeline.GetAsyncEnumerator();
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PullAsync(enumerator).WaitAsync(GateTimeout));
        Assert.Equal("malformed ValueTask", actual.Message);
        Assert.Equal(1, source.DisposeCount);
    }

    private static int LiveKeyStateCount<T>(IAsyncEnumerator<T> enumerator)
    {
        var field = enumerator.GetType().GetField(
            "keyStates",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var keyStates = field.GetValue(enumerator);
        Assert.NotNull(keyStates);
        var count = keyStates.GetType().GetProperty("Count");
        Assert.NotNull(count);
        return (int)count.GetValue(keyStates)!;
    }

    private static Task<bool> PullAsync<T>(IAsyncEnumerator<T> enumerator) =>
        enumerator.MoveNextAsync().AsTask();

    private static async Task<(TKey Key, TSource Source, Result<TResult, TError> Outcome)> NextAsync<TKey, TSource, TResult, TError>(
        IAsyncEnumerator<(TKey Key, TSource Source, Result<TResult, TError> Outcome)> enumerator)
    {
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout));
        return enumerator.Current;
    }

    private static ControlledAsyncEnumerable<T> AsyncValues<T>(params T[] values) => new(values);

    private readonly record struct Item(string Key, int Sequence);

    private sealed class ControlledAsyncEnumerable<T>(
        IReadOnlyList<T> values,
        Func<int, CancellationToken, ValueTask>? beforeYield = null,
        Action<int>? afterYield = null,
        Exception? disposeFault = null) : IAsyncEnumerable<T>
    {
        public int EnumeratorCount;
        public int ItemsYielded;
        public int DisposeCount;
        public CancellationToken ReceivedToken { get; private set; }

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            ReceivedToken = cancellationToken;
            Interlocked.Increment(ref EnumeratorCount);
            return new Enumerator(this, values, beforeYield, afterYield, disposeFault);
        }

        private sealed class Enumerator(
            ControlledAsyncEnumerable<T> owner,
            IReadOnlyList<T> values,
            Func<int, CancellationToken, ValueTask>? beforeYield,
            Action<int>? afterYield,
            Exception? disposeFault) : IAsyncEnumerator<T>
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

                if (beforeYield is not null)
                {
                    await beforeYield(next, owner.ReceivedToken).ConfigureAwait(false);
                }

                index = next;
                Interlocked.Increment(ref owner.ItemsYielded);
                afterYield?.Invoke(next);
                return true;
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner.DisposeCount);
                return disposeFault is null
                    ? ValueTask.CompletedTask
                    : ValueTask.FromException(disposeFault);
            }
        }
    }

    private sealed class ThrowingValueTaskSource<T> : IValueTaskSource<T>
    {
        public ValueTask<T> CreateValueTask() => new(this, 0);

        public T GetResult(short token) => throw new InvalidOperationException("malformed ValueTask");

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Pending;

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            throw new InvalidOperationException("malformed ValueTask");
    }

    private sealed class StartOrder
    {
        private readonly object gate = new();
        private readonly List<string> started = [];
        private readonly List<string> completed = [];
        private int active;

        public int Active
        {
            get
            {
                lock (gate)
                {
                    return active;
                }
            }
        }

        public int MaxActive { get; private set; }

        public string[] StartedNames
        {
            get
            {
                lock (gate)
                {
                    return [.. started];
                }
            }
        }

        public string[] CompletedNames
        {
            get
            {
                lock (gate)
                {
                    return [.. completed];
                }
            }
        }

        public void Begin(string name)
        {
            lock (gate)
            {
                active++;
                MaxActive = Math.Max(MaxActive, active);
                started.Add(name);
            }
        }

        public void End(string name)
        {
            lock (gate)
            {
                active--;
                completed.Add(name);
            }
        }
    }
}

#pragma warning restore xUnit1051
