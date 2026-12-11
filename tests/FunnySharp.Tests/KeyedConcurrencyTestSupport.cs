using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks.Sources;

namespace FunnySharp.Tests;

internal static class KeyedConcurrencyTestSupport
{
    internal static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    internal static int LiveKeyStateCount<T>(IAsyncEnumerator<T> enumerator)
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

    internal static Task<bool> PullAsync<T>(IAsyncEnumerator<T> enumerator) =>
        enumerator.MoveNextAsync().AsTask();

    internal static async Task<(TKey Key, TSource Source, Result<TResult, TError> Outcome)> NextAsync<TKey, TSource, TResult, TError>(
        IAsyncEnumerator<(TKey Key, TSource Source, Result<TResult, TError> Outcome)> enumerator)
    {
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(GateTimeout));
        return enumerator.Current;
    }

    internal static ControlledAsyncEnumerable<T> AsyncValues<T>(params T[] values) => new(values);

    internal readonly record struct Item(string Key, int Sequence);

    internal sealed class ControlledAsyncEnumerable<T>(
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

    internal sealed class ThrowingValueTaskSource<T> : IValueTaskSource<T>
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

    internal sealed class StartOrder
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
