using static FunnySharp.Tests.FirstSuccessTestSupport;

namespace FunnySharp.Tests;

public sealed class FirstSuccessBoundsAndCleanupTests
{
    [Fact]
    public async Task FirstSuccessDoesNotHideUnrelatedSourceCancellationBehindAWinner()
    {
        using var sourceCancellation = new CancellationTokenSource();
        sourceCancellation.Cancel();
        var effects = new[]
        {
            Effect.FromTask<Result<int, string>>(
                () => Task.FromCanceled<Result<int, string>>(sourceCancellation.Token)),
            Effect.FromResult(Result<int, string>.Success(42)),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        Assert.Equal(sourceCancellation.Token, actual.CancellationToken);
        Assert.True(operation.IsCanceled);
    }

    [Fact]
    public async Task FirstSuccessRetainsAFaultedCancellationExceptionEvenWhenItUsesTheOperationToken()
    {
        var winner = new ControllableValueTaskSource<Result<int, string>>();
        var loser = new TaskCompletionSource<Result<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        OperationCanceledException? expected = null;
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(_ => winner.CreateValueTask()),
            Effect.FromTask<Result<int, string>>(token =>
            {
                var fault = new OperationCanceledException(token);
                expected = fault;
                token.Register(() => loser.TrySetException(fault));
                return loser.Task;
            }),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        winner.SetResult(Result<int, string>.Success(42));
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        Assert.True(loser.Task.IsFaulted);
        Assert.Same(expected, actual);
        Assert.Equal(1, winner.GetResultCount);
    }

    [Fact]
    public async Task FirstSuccessAwaitsRealUsingAsyncDisposalAndPropagatesItsFailureAfterAWinner()
    {
        var winner = new ControllableValueTaskSource<Result<int, string>>();
        var resource = new GatedAsyncDisposable();
        var body = new TaskCompletionSource<Result<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new InvalidOperationException("dispose");
        var effects = new[]
        {
            Effect.FromValueTask<Result<int, string>>(_ => winner.CreateValueTask()),
            Effect.FromValue(resource).UsingAsync(_ =>
                Effect.FromTask<Result<int, string>>(token =>
                {
                    token.Register(() => body.TrySetCanceled(token));
                    return body.Task;
                })),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);
        try
        {
            winner.SetResult(Result<int, string>.Success(42));
            await resource.Started.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            // Only the test can release this gate; disposal entry is not coordinator quiescence.
            Assert.False(resource.Completion.Task.IsCompleted);
            Assert.True(body.Task.IsCanceled);
            var failure = Assert.ThrowsAsync<InvalidOperationException>(() => operation);
            resource.Completion.SetException(expected);

            var actual = await failure;

            Assert.True(resource.Completion.Task.IsFaulted);
            Assert.Same(expected, actual);
            Assert.Equal(1, resource.DisposeCount);
            Assert.Equal(1, winner.GetResultCount);
        }
        finally
        {
            resource.Completion.TrySetResult();
            await DrainAfterAssertionAsync(operation);
        }
    }

    [Fact]
    public async Task FirstSuccessRetainsEarlierDrainAndCancellationCallbackFaultsTogether()
    {
        var earlier = new InvalidOperationException("earlier");
        var firstDrain = new ArgumentException("first drain");
        var secondDrain = new NotSupportedException("second drain");
        var callback = new ApplicationException("callback");
        var winner = new ControllableValueTaskSource<Result<int, string>>();
        var loser = new TaskCompletionSource<Result<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new[]
        {
            Effect.FromTask<Result<int, string>>(
                () => Task.FromException<Result<int, string>>(earlier)),
            Effect.FromValueTask<Result<int, string>>(_ => winner.CreateValueTask()),
            Effect.FromTask<Result<int, string>>(token =>
            {
                token.Register(() =>
                {
                    loser.TrySetException([firstDrain, secondDrain]);
                    throw callback;
                });
                return loser.Task;
            }),
        };
        var operation = AwaitFirstSuccessAsync(effects, TestContext.Current.CancellationToken);

        winner.SetResult(Result<int, string>.Success(42));
        var actual = await Assert.ThrowsAsync<AggregateException>(() => operation);

        Assert.Equal(
            [earlier, firstDrain, secondDrain, callback],
            actual.Flatten().InnerExceptions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstSuccessKeepsCancellationOrTimeoutPrimaryWithoutDroppingCandidateFaults(
        bool cancelCaller)
    {
        using var callerCancellation = new CancellationTokenSource();
        var timeProvider = new ManualTimeProvider();
        var earlier = new InvalidOperationException("earlier");
        var duringDrain = new ArgumentException("during drain");
        var pending = new TaskCompletionSource<Result<int, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = new[]
        {
            Effect.FromTask<Result<int, string>>(
                () => Task.FromException<Result<int, string>>(earlier)),
            Effect.FromTask<Result<int, string>>(token =>
            {
                token.Register(() => canceled.TrySetResult());
                return pending.Task;
            }),
        };
        var operation = AwaitFirstSuccessAsync(
            effects, TimeSpan.FromSeconds(5), timeProvider, callerCancellation.Token);
        try
        {
            if (cancelCaller)
            {
                callerCancellation.Cancel();
            }
            else
            {
                timeProvider.Advance(TimeSpan.FromSeconds(5));
            }

            await canceled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            // This unreleased input is fixed test state, not a library Task-state oracle.
            Assert.False(pending.Task.IsCompleted);
            var failure = Assert.ThrowsAsync<AggregateException>(() => operation);
            pending.SetException(duringDrain);
            var actual = await failure;

            Assert.True(pending.Task.IsFaulted);
            Assert.Equal(3, actual.InnerExceptions.Count);
            if (cancelCaller)
            {
                var primary = Assert.IsAssignableFrom<OperationCanceledException>(actual.InnerExceptions[0]);
                Assert.Equal(callerCancellation.Token, primary.CancellationToken);
            }
            else
            {
                Assert.IsType<TimeoutException>(actual.InnerExceptions[0]);
            }

            Assert.Same(earlier, actual.InnerExceptions[1]);
            Assert.Same(duringDrain, actual.InnerExceptions[2]);
        }
        finally
        {
            pending.TrySetException(duringDrain);
            await DrainAfterAssertionAsync(operation);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstSuccessStopsAdmissionWhenTheCallerCancelsBeforeOrDuringStartup(bool beforeStartup)
    {
        using var callerCancellation = new CancellationTokenSource();
        var starts = 0;
        var effects = Enumerable.Range(0, 1024)
            .Select(_ => Effect.FromSync(() =>
            {
                starts++;
                callerCancellation.Cancel();
                return Result<int, string>.Failure("unavailable");
            }))
            .ToArray();
        if (beforeStartup)
        {
            callerCancellation.Cancel();
        }

        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AwaitFirstSuccessAsync(effects, callerCancellation.Token));

        Assert.Equal(callerCancellation.Token, actual.CancellationToken);
        Assert.Equal(beforeStartup ? 0 : 1, starts);
    }

    [Fact]
    public async Task FirstSuccessStopsAdmissionWhenTheTimeoutExpiresDuringStartup()
    {
        var timeProvider = new ManualTimeProvider();
        var starts = 0;
        var effects = Enumerable.Range(0, 1024)
            .Select(_ => Effect.FromSync(() =>
            {
                starts++;
                timeProvider.Advance(TimeSpan.FromSeconds(5));
                return Result<int, string>.Failure("unavailable");
            }))
            .ToArray();

        await Assert.ThrowsAsync<TimeoutException>(() => AwaitFirstSuccessAsync(
            effects, TimeSpan.FromSeconds(5), timeProvider, TestContext.Current.CancellationToken));

        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task FirstSuccessSnapshotsItsFiniteInputOnceBeforeStartingAnyCandidate()
    {
        var enumerations = 0;
        var yielded = 0;
        var starts = 0;
        var startedBeforeSnapshot = false;
        IEnumerable<Effect<Result<int, string>>> Input()
        {
            enumerations++;
            for (var index = 0; index < 1024; index++)
            {
                var error = index.ToString();
                yielded++;
                yield return Effect.FromSync(() =>
                {
                    startedBeforeSnapshot |= yielded != 1024;
                    starts++;
                    return Result<int, string>.Failure(error);
                });
            }
        }

        var result = await AwaitFirstSuccessAsync(Input(), TestContext.Current.CancellationToken);

        Assert.Equal(1, enumerations);
        Assert.Equal(1024, yielded);
        Assert.Equal(1024, starts);
        Assert.False(startedBeforeSnapshot);
        Assert.True(result.TryGetErrors(out var errors));
        Assert.Equal(Enumerable.Range(0, 1024).Select(index => index.ToString()), errors);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ExplicitFirstSuccessBoundIsValidatedBeforeEnumeratingTheInput(int maxConcurrency)
    {
        var enumerations = 0;
        IEnumerable<Effect<Result<int, string>>> Input()
        {
            enumerations++;
            yield return Effect.FromResult(Result<int, string>.Success(1));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => Input().FirstSuccessAsync(
            Timeout.InfiniteTimeSpan,
            TimeProvider.System,
            TestContext.Current.CancellationToken,
            maxConcurrency));
        Assert.Equal(0, enumerations);
    }

    [Fact]
    public async Task ExplicitBoundDoesNotRebindExistingDefaultLiteralOrMethodGroupCalls()
    {
        var effects = new[] { Effect.FromResult(Result<int, string>.Success(7)) };
        Func<IEnumerable<Effect<Result<int, string>>>, CancellationToken,
            ValueTask<Validation<int, string>>> existing = ConcurrentEffectExtensions.FirstSuccessAsync<int, string>;

        Assert.Throws<ArgumentNullException>(() => effects.FirstSuccessAsync(
            default, default!, TestContext.Current.CancellationToken));
        Assert.Equal(7, GetValue(await existing(effects, TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(32)]
    public async Task ExplicitFirstSuccessBoundLimits1024HeldCandidatesAndRefillsExactlyOneSlot(
        int maxConcurrency)
    {
        var probe = new AdmissionProbe(1024);
        var operation = AwaitBoundedFirstSuccessAsync(probe.Effects, maxConcurrency);
        try
        {
            await probe.WaitForStartAsync(maxConcurrency - 1);
            probe.Results[0].SetResult(Result<int, string>.Failure("refill"));
            await probe.WaitForStartAsync(maxConcurrency);
            probe.Results[maxConcurrency].SetResult(Result<int, string>.Success(42));

            Assert.Equal(42, GetValue(await operation));
            Assert.Equal(maxConcurrency + 1, probe.StartCount);
            Assert.Equal(maxConcurrency, probe.MaximumActive);
            Assert.Equal(0, probe.ActiveCount);
        }
        finally
        {
            probe.ReleaseAll();
            await DrainAfterAssertionAsync(operation);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task ExplicitFirstSuccessBoundStopsAdmissionAndDrainsOnTimeoutOrCallerCancellation(
        int maxConcurrency,
        bool cancelCaller)
    {
        using var callerCancellation = new CancellationTokenSource();
        var timeProvider = new ManualTimeProvider();
        var probe = new AdmissionProbe(1024);
        var operation = probe.Effects.FirstSuccessAsync(
            TimeSpan.FromSeconds(5), timeProvider, callerCancellation.Token, maxConcurrency)
            .AsTask().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        try
        {
            await probe.WaitForStartAsync(maxConcurrency - 1);
            if (cancelCaller)
            {
                callerCancellation.Cancel();
                var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
                Assert.Equal(callerCancellation.Token, actual.CancellationToken);
            }
            else
            {
                timeProvider.Advance(TimeSpan.FromSeconds(5));
                await Assert.ThrowsAsync<TimeoutException>(() => operation);
            }

            Assert.Equal(maxConcurrency, probe.StartCount);
            Assert.Equal(maxConcurrency, probe.MaximumActive);
            Assert.Equal(0, probe.ActiveCount);
            Assert.Equal(0, timeProvider.ScheduledTimerCount);
        }
        finally
        {
            probe.ReleaseAll();
            await DrainAfterAssertionAsync(operation);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    [InlineData(4096)]
    public async Task ExplicitFirstSuccessHandlesLargeSynchronousFailuresInOrderWithOneValueTaskConsumption(
        int maxConcurrency)
    {
        var sources = Enumerable.Range(0, 4096)
            .Select(index => CompletedValueTask(Result<int, string>.Failure(index.ToString())))
            .ToArray();
        var effects = sources
            .Select(source => Effect.FromValueTask<Result<int, string>>(_ => source.CreateValueTask()))
            .ToArray();

        var result = await AwaitBoundedFirstSuccessAsync(effects, maxConcurrency);

        Assert.True(result.TryGetErrors(out var errors));
        Assert.Equal(Enumerable.Range(0, 4096).Select(index => index.ToString()), errors);
        Assert.All(sources, source => Assert.Equal(1, source.GetResultCount));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(32)]
    [InlineData(1024)]
    public async Task ExplicitFirstSuccessAccountsForLargeStaggeredBatchesWithoutReorderingTypedFailures(
        int maxConcurrency)
    {
        var probe = new AdmissionProbe(1024);
        var operation = AwaitBoundedFirstSuccessAsync(probe.Effects, maxConcurrency);
        try
        {
            for (var start = 0; start < probe.Results.Length; start += maxConcurrency)
            {
                var end = Math.Min(start + maxConcurrency, probe.Results.Length);
                await probe.WaitForStartAsync(end - 1);
                for (var index = end - 1; index >= start; index--)
                {
                    probe.Results[index].SetResult(Result<int, string>.Failure(index.ToString()));
                }
            }

            var result = await operation;

            Assert.True(result.TryGetErrors(out var errors));
            Assert.Equal(Enumerable.Range(0, 1024).Select(index => index.ToString()), errors);
            Assert.Equal(1024, probe.StartCount);
            Assert.Equal(maxConcurrency, probe.MaximumActive);
            Assert.Equal(0, probe.ActiveCount);
        }
        finally
        {
            probe.ReleaseAll();
            await DrainAfterAssertionAsync(operation);
        }
    }
}
