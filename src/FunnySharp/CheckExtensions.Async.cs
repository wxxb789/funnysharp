namespace FunnySharp;

public static partial class CheckExtensions
{
    /// <summary>
    /// Runs a fallible check against a successful result and preserves the exact successful value.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result to check.</param>
    /// <param name="check">The asynchronous no-value business check to run for a successful result.</param>
    /// <returns>
    /// A task that produces the original result when the check succeeds, the check's typed failure
    /// when it fails, and the observed awaitable's fault or cancellation state otherwise.
    /// </returns>
    /// <remarks>
    /// The delegate is guarded synchronously. An already-failed result returns an
    /// already-completed failed task without invoking the check or inspecting a cancellation token.
    /// A successful result invokes the check once and observes the returned task once. The check
    /// result is interpreted after completion; a successful check retains the original result and
    /// a failed check produces its typed error.
    /// <para>
    /// Synchronous exceptions from the delegate, a null returned task, and an uninitialized unit
    /// result are represented by the returned task. A synchronously thrown
    /// <see cref="OperationCanceledException"/> produces cancellation carrying that same exception
    /// instance. Faults and cancellation retain their normal asynchronous status and are not
    /// converted to typed carrier failures. A faulted task that contains an
    /// <see cref="OperationCanceledException"/> remains faulted; a canceled task produces
    /// cancellation with its token.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static Task<Result<TValue, TError>> CheckAsync<TValue, TError>(
        this Result<TValue, TError> result,
        Func<TValue, Task<UnitResult<TError>>> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        if (!result.TryGetValue(out var value))
        {
            return Task.FromResult(result);
        }

        return CheckTask(result, Invoke(check, value!));
    }

    /// <summary>
    /// Runs a cancellation-aware fallible check against a successful result and preserves the
    /// exact successful value.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result to check.</param>
    /// <param name="check">The asynchronous no-value business check to run for a successful result.</param>
    /// <param name="cancellationToken">The token forwarded unchanged to <paramref name="check"/>.</param>
    /// <returns>
    /// A task with the same success, failure, fault, and cancellation contract as the tokenless
    /// overload; the token changes only what is forwarded to <paramref name="check"/>.
    /// </returns>
    /// <remarks>
    /// The token is forwarded unchanged and is not inspected independently. An already-failed
    /// result returns an already-completed failed task without invoking the check or inspecting
    /// the token. See <see cref="CheckAsync{TValue, TError}(Result{TValue, TError}, Func{TValue, Task{UnitResult{TError}}})"/>
    /// for the callback, fault, cancellation, and null-task behavior.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static Task<Result<TValue, TError>> CheckAsync<TValue, TError>(
        this Result<TValue, TError> result,
        Func<TValue, CancellationToken, Task<UnitResult<TError>>> check,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);

        if (!result.TryGetValue(out var value))
        {
            return Task.FromResult(result);
        }

        return CheckTask(result, Invoke(check, value!, cancellationToken));
    }

    /// <summary>
    /// Runs a value-task-returning fallible check against a successful result and preserves the
    /// exact successful value.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result to check.</param>
    /// <param name="check">The no-value business check to run for a successful result.</param>
    /// <returns>
    /// A value task that produces the original result when the check succeeds, the check's typed
    /// failure when it fails, and the observed awaitable's fault or cancellation state otherwise.
    /// </returns>
    /// <remarks>
    /// The delegate is guarded synchronously. An already-failed result returns an
    /// already-completed failed value task without invoking the check. A successful result invokes
    /// the check once and observes the returned value task once. A synchronously completed check
    /// result is interpreted without creating a task.
    /// <para>
    /// A callback fault or cancellation surfaces through the returned value task; a synchronously
    /// thrown <see cref="OperationCanceledException"/> produces cancellation with that exception.
    /// An uninitialized unit result faults the returned value task with
    /// <see cref="InvalidOperationException"/>. Faults and cancellation are never converted to
    /// typed carrier failures.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static ValueTask<Result<TValue, TError>> CheckValueAsync<TValue, TError>(
        this Result<TValue, TError> result,
        Func<TValue, ValueTask<UnitResult<TError>>> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        if (!result.TryGetValue(out var value))
        {
            return ValueTask.FromResult(result);
        }

        var task = Invoke(check, value!);

        return CompleteValueTask(result, task);
    }

    /// <summary>
    /// Runs a cancellation-aware value-task-returning fallible check against a successful result
    /// and preserves the exact successful value.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result to check.</param>
    /// <param name="check">The no-value business check to run for a successful result.</param>
    /// <param name="cancellationToken">The token forwarded unchanged to <paramref name="check"/>.</param>
    /// <returns>
    /// A value task with the same success, failure, fault, and cancellation contract as the
    /// tokenless overload.
    /// </returns>
    /// <remarks>
    /// The token is forwarded unchanged and is not inspected independently. See
    /// <see cref="CheckValueAsync{TValue, TError}(Result{TValue, TError}, Func{TValue, ValueTask{UnitResult{TError}}})"/>
    /// for the single-consumption, fault, cancellation, and already-failed behavior.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static ValueTask<Result<TValue, TError>> CheckValueAsync<TValue, TError>(
        this Result<TValue, TError> result,
        Func<TValue, CancellationToken, ValueTask<UnitResult<TError>>> check,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);

        if (!result.TryGetValue(out var value))
        {
            return ValueTask.FromResult(result);
        }

        var task = Invoke(check, value!, cancellationToken);

        return CompleteValueTask(result, task);
    }

    /// <summary>
    /// Runs an ordered set of independent asynchronous checks against a successful result and
    /// accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result supplying the input value or an existing failure.</param>
    /// <param name="checks">The checks to run sequentially in order against the successful value.</param>
    /// <returns>A task that produces the valid value or every ordered check error.</returns>
    /// <remarks>
    /// <para>
    /// The checks sequence is rejected when it is null and is snapshotted and validated
    /// synchronously after the result is found successful. Null check elements and enumeration
    /// exceptions are argument errors thrown before any callback or returned task exists. An
    /// already-failed result returns an already-completed invalid validation without enumerating
    /// the checks or inspecting a token.
    /// </para>
    /// <para>
    /// Checks run sequentially in rule order. A check is invoked only after every earlier check's
    /// task has completed. A failed check contributes its error and does not stop later checks; a
    /// successful check contributes none. The returned task faults or cancels immediately when a
    /// reached check faults or cancels, and later checks are not invoked; no partial validation is
    /// returned. A faulted task containing an <see cref="OperationCanceledException"/> remains
    /// faulted. Callback exceptions are represented by the returned task, while rule-source
    /// materialization exceptions are thrown synchronously. A reached check that returns an
    /// uninitialized <see cref="UnitResult{TError}"/> faults the returned task with
    /// <see cref="InvalidOperationException"/> and prevents later checks; that programming error is
    /// delivered asynchronously, so a caller must observe the returned task to see it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static Task<Validation<TValue, TError>> CheckAllAsync<TValue, TError>(
        this Result<TValue, TError> result,
        IEnumerable<Func<TValue, Task<UnitResult<TError>>>> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (result.TryGetValue(out var value))
        {
            var snapshot = Snapshot(checks);
            return RunAsyncChecks(
                    value!,
                    snapshot,
                    CancellationToken.None,
                    InvokeTask)
                .AsTask();
        }

        result.TryGetError(out var error);
        return Task.FromResult(Validation<TValue, TError>.Invalid(error!));
    }

    /// <summary>
    /// Runs an ordered set of independent cancellation-aware asynchronous checks against a
    /// successful result and accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result supplying the input value or an existing failure.</param>
    /// <param name="checks">The checks to run sequentially in order against the successful value.</param>
    /// <param name="cancellationToken">The token forwarded unchanged to every reached check.</param>
    /// <returns>A task that produces the valid value or every ordered check error.</returns>
    /// <remarks>
    /// The token is forwarded unchanged to each reached check and is not inspected independently.
    /// Already-failed, empty-rule, callback, fault, cancellation, and rule-order behavior matches
    /// <see cref="CheckAllAsync{TValue, TError}(Result{TValue, TError}, IEnumerable{Func{TValue, Task{UnitResult{TError}}}})"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static Task<Validation<TValue, TError>> CheckAllAsync<TValue, TError>(
        this Result<TValue, TError> result,
        IEnumerable<Func<TValue, CancellationToken, Task<UnitResult<TError>>>> checks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (result.TryGetValue(out var value))
        {
            var snapshot = Snapshot(checks);
            return RunAsyncChecks(
                    value!,
                    snapshot,
                    cancellationToken,
                    InvokeTaskWithToken)
                .AsTask();
        }

        result.TryGetError(out var error);
        return Task.FromResult(Validation<TValue, TError>.Invalid(error!));
    }

    /// <summary>
    /// Runs an ordered set of independent asynchronous checks against a valid validation and
    /// accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The valid value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="validation">The validation supplying the input value or existing errors.</param>
    /// <param name="checks">The checks to run sequentially in order against the valid value.</param>
    /// <returns>A task that produces the original invalid validation or the valid value and ordered check errors.</returns>
    /// <remarks>
    /// The checks sequence is rejected when it is null and is snapshotted and validated
    /// synchronously after the validation is found valid. An invalid validation returns an
    /// already-completed invalid validation without enumerating the checks. Callback, fault,
    /// cancellation, and rule-order behavior matches the result-receiver overload.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="validation"/> is the default value; thrown synchronously.</exception>
    public static Task<Validation<TValue, TError>> CheckAllAsync<TValue, TError>(
        this Validation<TValue, TError> validation,
        IEnumerable<Func<TValue, Task<UnitResult<TError>>>> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (!validation.TryGetValue(out var value))
        {
            return Task.FromResult(validation);
        }

        var snapshot = Snapshot(checks);
        return RunAsyncChecks(
                value!,
                snapshot,
                CancellationToken.None,
                InvokeTask)
            .AsTask();
    }

    /// <summary>
    /// Runs an ordered set of independent cancellation-aware asynchronous checks against a valid
    /// validation and accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The valid value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="validation">The validation supplying the input value or existing errors.</param>
    /// <param name="checks">The checks to run sequentially in order against the valid value.</param>
    /// <param name="cancellationToken">The token forwarded unchanged to every reached check.</param>
    /// <returns>A task that produces the original invalid validation or the valid value and ordered check errors.</returns>
    /// <remarks>
    /// The token is forwarded unchanged to each reached check and is not inspected independently.
    /// See the non-token overload for already-invalid, empty-rule, callback, fault, and rule-order
    /// behavior.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="validation"/> is the default value; thrown synchronously.</exception>
    public static Task<Validation<TValue, TError>> CheckAllAsync<TValue, TError>(
        this Validation<TValue, TError> validation,
        IEnumerable<Func<TValue, CancellationToken, Task<UnitResult<TError>>>> checks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (!validation.TryGetValue(out var value))
        {
            return Task.FromResult(validation);
        }

        var snapshot = Snapshot(checks);
        return RunAsyncChecks(
                value!,
                snapshot,
                cancellationToken,
                InvokeTaskWithToken)
            .AsTask();
    }

    /// <summary>
    /// Runs an ordered set of independent value-task-returning checks against a successful result
    /// and accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result supplying the input value or an existing failure.</param>
    /// <param name="checks">The checks to run sequentially in order against the successful value.</param>
    /// <returns>A value task that produces the valid value or every ordered check error.</returns>
    /// <remarks>
    /// The checks sequence is rejected when it is null and is snapshotted and validated
    /// synchronously after the result is found successful. An already-failed result returns an
    /// already-completed invalid validation without enumerating the checks. Each reached check's
    /// value task is consumed once; a synchronously completed value task is processed without
    /// creating a task. Sequential rule order, error order, callback faults, cancellation, and
    /// empty rules match the task-receiver overload.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static ValueTask<Validation<TValue, TError>> CheckAllValueAsync<TValue, TError>(
        this Result<TValue, TError> result,
        IEnumerable<Func<TValue, ValueTask<UnitResult<TError>>>> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (result.TryGetValue(out var value))
        {
            var snapshot = Snapshot(checks);
            return RunAsyncChecks(
                value!,
                snapshot,
                CancellationToken.None,
                InvokeValue);
        }

        result.TryGetError(out var error);
        return ValueTask.FromResult(Validation<TValue, TError>.Invalid(error!));
    }

    /// <summary>
    /// Runs an ordered set of independent cancellation-aware value-task-returning checks against
    /// a successful result and accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result supplying the input value or an existing failure.</param>
    /// <param name="checks">The checks to run sequentially in order against the successful value.</param>
    /// <param name="cancellationToken">The token forwarded unchanged to every reached check.</param>
    /// <returns>A value task that produces the valid value or every ordered check error.</returns>
    /// <remarks>
    /// The token is forwarded unchanged to each reached check and is not inspected independently.
    /// Single-consumption, fault, cancellation, already-failed, and rule-order behavior matches
    /// the non-token value-task overload.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> is the default value; thrown synchronously.</exception>
    public static ValueTask<Validation<TValue, TError>> CheckAllValueAsync<TValue, TError>(
        this Result<TValue, TError> result,
        IEnumerable<Func<TValue, CancellationToken, ValueTask<UnitResult<TError>>>> checks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (result.TryGetValue(out var value))
        {
            var snapshot = Snapshot(checks);
            return RunAsyncChecks(
                value!,
                snapshot,
                cancellationToken,
                InvokeValueWithToken);
        }

        result.TryGetError(out var error);
        return ValueTask.FromResult(Validation<TValue, TError>.Invalid(error!));
    }

    /// <summary>
    /// Runs an ordered set of independent value-task-returning checks against a valid validation
    /// and accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The valid value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="validation">The validation supplying the input value or existing errors.</param>
    /// <param name="checks">The checks to run sequentially in order against the valid value.</param>
    /// <returns>A value task that produces the original invalid validation or the valid value and ordered check errors.</returns>
    /// <remarks>
    /// The checks sequence is rejected when it is null and is snapshotted and validated
    /// synchronously after the validation is found valid. An invalid validation returns an
    /// already-completed invalid validation without enumerating the checks. Each reached check's
    /// value task is consumed once. Sequential rule order, error order, callback faults,
    /// cancellation, and empty rules match the task-receiver overload.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="validation"/> is the default value; thrown synchronously.</exception>
    public static ValueTask<Validation<TValue, TError>> CheckAllValueAsync<TValue, TError>(
        this Validation<TValue, TError> validation,
        IEnumerable<Func<TValue, ValueTask<UnitResult<TError>>>> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (!validation.TryGetValue(out var value))
        {
            return ValueTask.FromResult(validation);
        }

        var snapshot = Snapshot(checks);
        return RunAsyncChecks(
            value!,
            snapshot,
            CancellationToken.None,
            InvokeValue);
    }

    /// <summary>
    /// Runs an ordered set of independent cancellation-aware value-task-returning checks against a
    /// valid validation and accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The valid value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="validation">The validation supplying the input value or existing errors.</param>
    /// <param name="checks">The checks to run sequentially in order against the valid value.</param>
    /// <param name="cancellationToken">The token forwarded unchanged to every reached check.</param>
    /// <returns>A value task that produces the original invalid validation or the valid value and ordered check errors.</returns>
    /// <remarks>
    /// The token is forwarded unchanged to each reached check and is not inspected independently.
    /// See the non-token value-task overload for already-invalid, single-consumption, callback,
    /// fault, and rule-order behavior.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null; thrown synchronously.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element; thrown synchronously.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="validation"/> is the default value; thrown synchronously.</exception>
    public static ValueTask<Validation<TValue, TError>> CheckAllValueAsync<TValue, TError>(
        this Validation<TValue, TError> validation,
        IEnumerable<Func<TValue, CancellationToken, ValueTask<UnitResult<TError>>>> checks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (!validation.TryGetValue(out var value))
        {
            return ValueTask.FromResult(validation);
        }

        var snapshot = Snapshot(checks);
        return RunAsyncChecks(
            value!,
            snapshot,
            cancellationToken,
            InvokeValueWithToken);
    }
}
