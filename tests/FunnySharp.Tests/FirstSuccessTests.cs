using System.Threading.Tasks.Sources;

namespace FunnySharp.Tests;

public sealed partial class FirstSuccessTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void FirstSuccessAsyncRejectsInvalidArgumentsEagerly()
    {
        IEnumerable<Effect<Result<int, string>>>? effects = null;
        var oneEffect = new[] { Effect.FromResult(Result<int, string>.Success(1)) };

        Assert.Throws<ArgumentNullException>(() =>
            effects!.FirstSuccessAsync(TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            oneEffect.FirstSuccessAsync(TimeSpan.FromMilliseconds(-2), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentNullException>(() =>
            oneEffect.FirstSuccessAsync(
                TimeSpan.FromSeconds(1),
                null!,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FirstSuccessAsyncStartsColdEffectsAndUsesInputOrderForAlreadyCompletedSuccesses()
    {
        var starts = new List<int>();
        var effects = new[]
        {
            SuccessfulEffect(0, 10, starts),
            SuccessfulEffect(1, 20, starts),
            SuccessfulEffect(2, 30, starts),
        };

        var result = await effects.FirstSuccessAsync(TestContext.Current.CancellationToken);

        Assert.Equal([0, 1, 2], starts);
        Assert.Equal(10, GetValue(result));
    }

    [Fact]
    public async Task FirstSuccessAsyncAccumulatesAllTypedFailuresInInputOrderAndConsumesEachValueTaskOnce()
    {
        var first = CompletedValueTask(Result<int, string>.Failure("first"));
        var second = CompletedValueTask(Result<int, string>.Failure("second"));
        var third = CompletedValueTask(Result<int, string>.Failure("third"));
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(_ => first.CreateValueTask()),
            Effect.FromValueTask<Result<int, string>>(_ => second.CreateValueTask()),
            Effect.FromValueTask<Result<int, string>>(_ => third.CreateValueTask()),
        };

        var result = await effects.FirstSuccessAsync(TestContext.Current.CancellationToken);

        Assert.True(result.TryGetErrors(out var errors));
        Assert.Equal(["first", "second", "third"], errors);
        Assert.Equal(1, first.GetResultCount);
        Assert.Equal(1, second.GetResultCount);
        Assert.Equal(1, third.GetResultCount);
    }

    [Fact]
    public async Task FirstSuccessAsyncReturnsALaterSuccessAfterAnEarlierTypedFailure()
    {
        var failure = new ControllableValueTaskSource<Result<int, string>>();
        var success = new ControllableValueTaskSource<Result<int, string>>();
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(_ => failure.CreateValueTask()),
            Effect.FromValueTask<Result<int, string>>(_ => success.CreateValueTask()),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        failure.SetResult(Result<int, string>.Failure("unavailable"));
        success.SetResult(Result<int, string>.Success(42));

        Assert.Equal(42, GetValue(await operation));
        Assert.Equal(1, failure.GetResultCount);
        Assert.Equal(1, success.GetResultCount);
    }

    [Fact]
    public async Task FirstSuccessAsyncAggregatesSimultaneousFaultsInInputOrder()
    {
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(_ => ValueTask.FromException<Result<int, string>>(first)),
            Effect.FromValueTask<Result<int, string>>(_ => ValueTask.FromException<Result<int, string>>(second)),
        };

        var actual = await Assert.ThrowsAsync<AggregateException>(() =>
            AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken));

        Assert.Equal([first, second], actual.InnerExceptions);
    }

    [Fact]
    public async Task FirstSuccessAsyncPreservesASingleFaultByIdentity()
    {
        var expected = new InvalidOperationException("single");
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(
                _ => ValueTask.FromException<Result<int, string>>(expected)),
        };

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken));

        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task FirstSuccessAsyncPreservesSourceCancellationWhenNoCandidateSucceeds()
    {
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        firstCancellation.Cancel();
        secondCancellation.Cancel();
        var effects = new[]
        {
            Effect.FromTask<Result<int, string>>(
                () => Task.FromCanceled<Result<int, string>>(firstCancellation.Token)),
            Effect.FromTask<Result<int, string>>(
                () => Task.FromCanceled<Result<int, string>>(secondCancellation.Token)),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        Assert.True(operation.IsCanceled);
        Assert.Equal(firstCancellation.Token, actual.CancellationToken);
    }

    [Fact]
    public async Task FirstSuccessAsyncCancelsAndDrainsLosersAndObservesTheirFaultsBeforeReturning()
    {
        using var callerCancellation = new CancellationTokenSource();
        var winner = new ControllableValueTaskSource<Result<int, string>>();
        var slowLoser = new ControllableValueTaskSource<Result<int, string>>();
        var faultedLoser = new ControllableValueTaskSource<Result<int, string>>();
        Task<Result<int, string>>? winnerCompletion = null;
        Task<Result<int, string>>? slowLoserCompletion = null;
        var faultedLoserCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowLoserCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken slowLoserToken = default;
        CancellationToken faultedLoserToken = default;
        var expectedFault = new InvalidOperationException("loser fault");
        var effects = new[]
        {
            Effect.FromTask<Result<int, string>>(_ => winnerCompletion = winner.CreateValueTask().AsTask()),
            Effect.FromTask<Result<int, string>>(token =>
            {
                slowLoserToken = token;
                token.Register(() => slowLoserCanceled.TrySetResult());
                return slowLoserCompletion = slowLoser.CreateValueTask().AsTask();
            }),
            Effect.FromValueTask<Result<int, string>>(token =>
            {
                faultedLoserToken = token;
                token.Register(() => faultedLoserCanceled.TrySetResult());
                return faultedLoser.CreateValueTask();
            }),
        };

        var operation = AwaitFirstSuccessAsync(effects, callerCancellation.Token);
        winner.SetResult(Result<int, string>.Success(42));

        await slowLoserCanceled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await faultedLoserCanceled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        // This is the test-owned source Task, not a claim about coordinator publication.
        Assert.NotNull(slowLoserCompletion);
        Assert.False(slowLoserCompletion.IsCompleted);
        Assert.NotEqual(callerCancellation.Token, slowLoserToken);
        Assert.NotEqual(callerCancellation.Token, faultedLoserToken);
        Assert.True(slowLoserToken.IsCancellationRequested);
        Assert.True(faultedLoserToken.IsCancellationRequested);

        slowLoser.SetResult(Result<int, string>.Failure("late"));
        _ = await slowLoserCompletion.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(winnerCompletion);
        _ = await winnerCompletion.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        // The sole remaining candidate must supply this exact fault, not an early success.
        var failure = Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        faultedLoser.SetException(expectedFault);
        var actual = await failure;

        Assert.Same(expectedFault, actual);
        Assert.Equal(1, winner.GetResultCount);
        Assert.Equal(1, faultedLoser.GetResultCount);
        Assert.Equal(1, slowLoser.GetResultCount);
    }

    [Fact]
    public async Task FirstSuccessAsyncRetainsCancellationCallbackFailuresAfterAWinner()
    {
        var winner = new ControllableValueTaskSource<Result<int, string>>();
        var loser = new ControllableValueTaskSource<Result<int, string>>();
        var expected = new InvalidOperationException("cancellation callback");
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(_ => winner.CreateValueTask()),
            Effect.FromValueTask<Result<int, string>>(token =>
            {
                token.Register(() =>
                {
                    loser.SetResult(Result<int, string>.Failure("late"));
                    throw expected;
                });
                return loser.CreateValueTask();
            }),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        winner.SetResult(Result<int, string>.Success(42));
        var actual = await Assert.ThrowsAsync<AggregateException>(() => operation);

        Assert.Contains(expected, actual.Flatten().InnerExceptions);
        Assert.Equal(1, winner.GetResultCount);
        Assert.Equal(1, loser.GetResultCount);
    }

    [Fact]
    public async Task FirstSuccessAsyncPreservesTheCallersCancellationToken()
    {
        using var callerCancellation = new CancellationTokenSource();
        var first = new ControllableValueTaskSource<Result<int, string>>();
        var second = new ControllableValueTaskSource<Result<int, string>>();
        var effectTokens = new List<CancellationToken>();
        var effects = new[]
        {
            CancellableEffect(first, effectTokens),
            CancellableEffect(second, effectTokens),
        };

        var operation = AwaitFirstSuccessAsync(effects, callerCancellation.Token);
        callerCancellation.Cancel();

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        Assert.True(operation.IsCanceled);
        Assert.Equal(callerCancellation.Token, cancellation.CancellationToken);
        Assert.Equal(2, effectTokens.Count);
        Assert.All(effectTokens, token =>
        {
            Assert.NotEqual(callerCancellation.Token, token);
            Assert.True(token.IsCancellationRequested);
        });
        Assert.Equal(1, first.GetResultCount);
        Assert.Equal(1, second.GetResultCount);
    }

    [Fact]
    public async Task TimeoutOverloadCancelsCooperatingEffectsDrainsThemAndThrowsTimeoutException()
    {
        var timeProvider = new ManualTimeProvider();
        var first = new ControllableValueTaskSource<Result<int, string>>();
        var second = new ControllableValueTaskSource<Result<int, string>>();
        var effectTokens = new List<CancellationToken>();
        var effects = new[]
        {
            CancellableEffect(first, effectTokens),
            CancellableEffect(second, effectTokens),
        };

        var operation = AwaitFirstSuccessAsync(
            effects,
            TimeSpan.FromSeconds(5),
            timeProvider,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, timeProvider.TimerCount);
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<TimeoutException>(() => operation);
        Assert.Equal(2, effectTokens.Count);
        Assert.All(effectTokens, token => Assert.True(token.IsCancellationRequested));
        Assert.Equal(1, first.GetResultCount);
        Assert.Equal(1, second.GetResultCount);
    }

    [Fact]
    public async Task TimeoutAndCancellationTokenOverloadRunsAnImmediateSuccessWithoutWaitingForWallClockTime()
    {
        var effects = new[]
        {
            Effect.FromResult(Result<int, string>.Success(7)),
        };

        var result = await effects.FirstSuccessAsync(
            TimeSpan.FromDays(1),
            TestContext.Current.CancellationToken);

        Assert.Equal(7, GetValue(result));
    }

    [Fact]
    public async Task TimeoutDoesNotReplaceAWinnerWhileCanceledWorkDrains()
    {
        foreach (var lateReply in new[]
        {
            Result<int, string>.Failure("late"),
            Result<int, string>.Success(99),
        })
        {
            var timeProvider = new ManualTimeProvider();
            var winner = new ControllableValueTaskSource<Result<int, string>>();
            var loser = new ControllableValueTaskSource<Result<int, string>>();
            var loserCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var effects = new[]
            {
                Effect.FromValueTask<Result<int, string>>(_ => winner.CreateValueTask()),
                Effect.FromValueTask<Result<int, string>>(token =>
                {
                    token.Register(() => loserCanceled.TrySetResult());
                    return loser.CreateValueTask();
                }),
            };
            var operation = AwaitFirstSuccessAsync(
                effects,
                TimeSpan.FromSeconds(5),
                timeProvider,
                TestContext.Current.CancellationToken);

            winner.SetResult(Result<int, string>.Success(42));
            await loserCanceled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(0, timeProvider.ScheduledTimerCount);

            timeProvider.Advance(TimeSpan.FromSeconds(5));
            // Late outcomes must neither replace the selected input nor revive its timeout.
            loser.SetResult(lateReply);

            Assert.Equal(42, GetValue(await operation));
            Assert.Equal(1, winner.GetResultCount);
            Assert.Equal(1, loser.GetResultCount);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCancellationOverridesTimeoutSelectedBeforeCleanupCompletes(bool hasWinner)
    {
        var timeProvider = new ManualTimeProvider();
        using var callerCancellation = new CancellationTokenSource();
        var pending = new ControllableValueTaskSource<Result<int, string>>();
        var pendingCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(token =>
            {
                token.Register(() => pendingCanceled.TrySetResult());
                return pending.CreateValueTask();
            }),
            Effect.FromValueTask<Result<int, string>>(_ =>
            {
                timeProvider.Advance(TimeSpan.FromSeconds(5));
                return ValueTask.FromResult(hasWinner
                    ? Result<int, string>.Success(42)
                    : Result<int, string>.Failure("completed"));
            }),
        };
        var operation = AwaitFirstSuccessAsync(
            effects,
            TimeSpan.FromSeconds(5),
            timeProvider,
            callerCancellation.Token);

        await pendingCanceled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        var cancellation = Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        callerCancellation.Cancel();
        pending.SetResult(Result<int, string>.Failure("late"));

        var actual = await cancellation;
        Assert.Equal(callerCancellation.Token, actual.CancellationToken);
        Assert.True(operation.IsCanceled);
        Assert.Equal(1, pending.GetResultCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCancellationRemainsPrimaryWhenTimeoutCleanupAlsoFails(bool hasWinner)
    {
        foreach (var faultDuringDrain in new[] { false, true })
        {
            var timeProvider = new ManualTimeProvider();
            using var callerCancellation = new CancellationTokenSource();
            var pending = new ControllableValueTaskSource<Result<int, string>>();
            var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupFailure = new InvalidOperationException("cleanup callback");
            var drainFailure = new ArgumentException("last candidate");
            var effects = new[]
            {
                Effect.FromValueTask<Result<int, string>>(token =>
                {
                    token.Register(() =>
                    {
                        cleanupStarted.TrySetResult();
                        throw cleanupFailure;
                    });
                    return pending.CreateValueTask();
                }),
                Effect.FromValueTask<Result<int, string>>(_ =>
                {
                    timeProvider.Advance(TimeSpan.FromSeconds(5));
                    return ValueTask.FromResult(hasWinner
                        ? Result<int, string>.Success(42)
                        : Result<int, string>.Failure("completed"));
                }),
            };
            var operation = AwaitFirstSuccessAsync(
                effects,
                TimeSpan.FromSeconds(5),
                timeProvider,
                callerCancellation.Token);

            await cleanupStarted.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            var failure = Assert.ThrowsAsync<AggregateException>(() => operation);

            callerCancellation.Cancel();
            if (faultDuringDrain)
            {
                pending.SetException(drainFailure);
            }
            else
            {
                pending.SetResult(Result<int, string>.Failure("late"));
            }

            var actual = await failure;
            var primary = Assert.IsAssignableFrom<OperationCanceledException>(actual.InnerExceptions[0]);
            Assert.Equal(callerCancellation.Token, primary.CancellationToken);
            Exception[] expected = faultDuringDrain
                ? [primary, drainFailure, cleanupFailure]
                : [primary, cleanupFailure];
            Assert.Equal(expected, actual.Flatten().InnerExceptions);
            Assert.Equal(1, pending.GetResultCount);
        }
    }

    [Fact]
    public async Task FirstSuccessAsyncRejectsAnEmptyInputExplicitly()
    {
        IEnumerable<Effect<Result<int, string>>> effects = [];

        await Assert.ThrowsAsync<ArgumentException>(() =>
            AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LegacyFirstSuccessOverloadsAdmitOnlyThirtyTwoOf1024SynchronousSuccesses(int overload)
    {
        var starts = new List<int>();
        var effects = Enumerable.Range(0, 1024)
            .Select(index => SuccessfulEffect(index, index, starts))
            .ToArray();

        var result = await (overload switch
        {
            0 => effects.FirstSuccessAsync(TestContext.Current.CancellationToken),
            1 => effects.FirstSuccessAsync(
                Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken),
            _ => effects.FirstSuccessAsync(
                Timeout.InfiniteTimeSpan, TimeProvider.System, TestContext.Current.CancellationToken),
        });

        Assert.Equal(0, GetValue(result));
        Assert.Equal(Enumerable.Range(0, 32), starts);
    }

    [Fact]
    public async Task LegacyFirstSuccessBoundsHeldCandidatesRefillsAfterFailureAndStopsAfterSelection()
    {
        var probe = new AdmissionProbe(1024);
        var operation = AwaitFirstSuccessAsync(probe.Effects, TestContext.Current.CancellationToken);
        try
        {
            await probe.WaitForStartAsync(31);
            probe.Results[0].SetResult(Result<int, string>.Failure("refill"));
            await probe.WaitForStartAsync(32);
            probe.Results[32].SetResult(Result<int, string>.Success(42));

            Assert.Equal(42, GetValue(await operation));
            Assert.Equal(33, probe.StartCount);
            Assert.Equal(32, probe.MaximumActive);
            Assert.Equal(0, probe.ActiveCount);
        }
        finally
        {
            probe.ReleaseAll();
            await DrainAfterAssertionAsync(operation);
        }
    }

    [Fact]
    public async Task FirstSuccessRetainsAFaultAlreadyAccountedForBeforeARefilledCandidateWins()
    {
        var expected = new InvalidOperationException("earlier fault");
        var probe = new AdmissionProbe(33);
        probe.Results[0].SetException(expected);
        var operation = AwaitFirstSuccessAsync(probe.Effects, TestContext.Current.CancellationToken);
        try
        {
            // Admission of index 32 witnesses accounting of the fault in the initial window.
            await probe.WaitForStartAsync(32);
            probe.Results[32].SetResult(Result<int, string>.Success(42));

            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);

            Assert.Same(expected, actual);
            Assert.Equal(33, probe.StartCount);
            Assert.Equal(0, probe.ActiveCount);
        }
        finally
        {
            probe.ReleaseAll();
            await DrainAfterAssertionAsync(operation);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstSuccessRetainsEveryExceptionRepresentedByASourceTask(bool hasWinner)
    {
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");
        var source = new TaskCompletionSource<Result<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetException([first, second]);
        var effects = new[]
        {
            Effect.FromTask<Result<int, string>>(() => source.Task),
            Effect.FromResult(hasWinner
                ? Result<int, string>.Success(42)
                : Result<int, string>.Failure("unavailable")),
        };

        var actual = await Assert.ThrowsAsync<AggregateException>(() =>
            AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken));

        Assert.Equal([first, second], actual.InnerExceptions);
    }

    [Fact]
    public async Task FirstSuccessAccountsForEachCandidateEvenWhen1024CandidatesShareOneTask()
    {
        var shared = Task.FromResult(Result<int, string>.Failure("shared"));
        var effects = Enumerable.Range(0, 1024)
            .Select(_ => Effect.FromTask<Result<int, string>>(() => shared))
            .ToArray();

        var result = await AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        Assert.True(result.TryGetErrors(out var errors));
        Assert.Equal(Enumerable.Repeat("shared", 1024), errors);
    }
}
