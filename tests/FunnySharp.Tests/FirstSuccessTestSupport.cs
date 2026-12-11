using System.Threading.Tasks.Sources;

namespace FunnySharp.Tests;

internal static class FirstSuccessTestSupport
{
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    internal static async Task<Validation<int, string>> AwaitBoundedFirstSuccessAsync(
        IEnumerable<Effect<Result<int, string>>> effects,
        int maxConcurrency) =>
        await effects.FirstSuccessAsync(
            Timeout.InfiniteTimeSpan,
            TimeProvider.System,
            TestContext.Current.CancellationToken,
            maxConcurrency).AsTask().WaitAsync(TestTimeout);

    internal static Effect<Result<int, string>> SuccessfulEffect(
        int index,
        int value,
        ICollection<int> starts) =>
        Effect.FromValueTask<Result<int, string>>(_ =>
        {
            starts.Add(index);
            return ValueTask.FromResult(Result<int, string>.Success(value));
        });

    internal static Effect<Result<int, string>> CancellableEffect(
        ControllableValueTaskSource<Result<int, string>> source,
        ICollection<CancellationToken> tokens) =>
        Effect.FromValueTask<Result<int, string>>(token =>
        {
            tokens.Add(token);
            token.Register(() => source.SetException(new OperationCanceledException(token)));
            return source.CreateValueTask();
        });

    internal static ControllableValueTaskSource<T> CompletedValueTask<T>(T result)
    {
        var source = new ControllableValueTaskSource<T>();
        source.SetResult(result);
        return source;
    }

    internal static async Task<Validation<int, string>> AwaitFirstSuccessAsync(
        IEnumerable<Effect<Result<int, string>>> effects,
        CancellationToken cancellationToken) =>
        await effects.FirstSuccessAsync(cancellationToken).AsTask().WaitAsync(TestTimeout);

    internal static async Task<Validation<int, string>> AwaitFirstSuccessAsync(
        IEnumerable<Effect<Result<int, string>>> effects,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        await effects.FirstSuccessAsync(timeout, timeProvider, cancellationToken)
            .AsTask().WaitAsync(TestTimeout);

    // The assertion path checks the outcome. Teardown releases gates and observes that same task
    // without replacing an assertion failure with the operation's already-expected exception.
    internal static async Task DrainAfterAssertionAsync(Task operation) =>
        await operation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    internal static int GetValue(Validation<int, string> validation)
    {
        Assert.True(validation.TryGetValue(out var value));
        return value;
    }

    internal sealed class AdmissionProbe
    {
        private readonly TaskCompletionSource[] started;
        private int activeCount;
        private int startCount;

        public AdmissionProbe(int count)
        {
            Results = Enumerable.Range(0, count)
                .Select(_ => new TaskCompletionSource<Result<int, string>>(
                    TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            started = Enumerable.Range(0, count)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            Effects = Enumerable.Range(0, count)
                .Select(index => Effect.FromTask<Result<int, string>>(token => RunAsync(index, token)))
                .ToArray();
        }

        public TaskCompletionSource<Result<int, string>>[] Results { get; }

        public Effect<Result<int, string>>[] Effects { get; }

        public int ActiveCount => Volatile.Read(ref activeCount);

        public int StartCount => Volatile.Read(ref startCount);

        public int MaximumActive { get; private set; }

        public Task WaitForStartAsync(int index) => started[index].Task.WaitAsync(TestTimeout);

        public void ReleaseAll()
        {
            foreach (var result in Results)
            {
                result.TrySetResult(Result<int, string>.Failure("released"));
            }
        }

        private async Task<Result<int, string>> RunAsync(int index, CancellationToken token)
        {
            // Starts are serialized by the coordinator; completions may run on other threads.
            MaximumActive = Math.Max(MaximumActive, Interlocked.Increment(ref activeCount));
            Interlocked.Increment(ref startCount);
            using var registration = token.Register(() => Results[index].TrySetCanceled(token));
            started[index].TrySetResult();
            try
            {
                return await Results[index].Task.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref activeCount);
            }
        }
    }

    internal sealed class GatedAsyncDisposable : IAsyncDisposable
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount { get; private set; }

        public async ValueTask DisposeAsync()
        {
            DisposeCount++;
            Started.TrySetResult();
            await Completion.Task.ConfigureAwait(false);
        }
    }

    internal sealed class ControllableValueTaskSource<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> source;

        public ControllableValueTaskSource() => source.RunContinuationsAsynchronously = true;

        public int GetResultCount { get; private set; }

        public ValueTask<T> CreateValueTask() => new(this, source.Version);

        public void SetResult(T result) => source.SetResult(result);

        public void SetException(Exception exception) => source.SetException(exception);

        T IValueTaskSource<T>.GetResult(short token)
        {
            GetResultCount++;
            return source.GetResult(token);
        }

        ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token) => source.GetStatus(token);

        void IValueTaskSource<T>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            source.OnCompleted(continuation, state, token, flags);
    }

    internal sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset utcNow = DateTimeOffset.UnixEpoch;

        public int TimerCount => timers.Count;

        public int ScheduledTimerCount => timers.Count(timer => timer.IsScheduled);

        public override DateTimeOffset GetUtcNow() => utcNow;

        public override long GetTimestamp() => utcNow.Ticks;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(elapsed));
            }

            utcNow += elapsed;

            foreach (var timer in timers.ToArray())
            {
                timer.FireDueCallbacks();
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider timeProvider,
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) : ITimer
        {
            private DateTimeOffset dueAt = dueTime == Timeout.InfiniteTimeSpan
                ? DateTimeOffset.MaxValue
                : timeProvider.utcNow + dueTime;
            private TimeSpan currentPeriod = period;
            private bool isDisposed;

            public bool IsScheduled => !isDisposed && dueAt != DateTimeOffset.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (isDisposed)
                {
                    return false;
                }

                dueAt = dueTime == Timeout.InfiniteTimeSpan
                    ? DateTimeOffset.MaxValue
                    : timeProvider.utcNow + dueTime;
                currentPeriod = period;
                return true;
            }

            public void Dispose() => isDisposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            public void FireDueCallbacks()
            {
                if (isDisposed || dueAt == DateTimeOffset.MaxValue || timeProvider.utcNow < dueAt)
                {
                    return;
                }

                callback(state);
                if (currentPeriod == Timeout.InfiniteTimeSpan)
                {
                    isDisposed = true;
                    return;
                }

                dueAt += currentPeriod;
            }
        }
    }
}
