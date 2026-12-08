namespace FunnySharp;

/// <summary>
/// Provides value-preserving fallible checks and ordered independent check accumulation.
/// </summary>
/// <remarks>
/// <para>
/// A check is a caller-supplied <c>Func&lt;TValue, UnitResult&lt;TError&gt;&gt;</c> (or its
/// <see cref="Task"/> or <see cref="ValueTask"/> form) that validates a value without producing a
/// new one. <c>Check</c> runs one check in a fail-fast workflow and retains the exact successful
/// input value. <c>CheckAll</c> runs an ordered set of independent checks against the same input
/// and returns a <see cref="Validation{TValue, TError}"/> containing the input value or every
/// failed check's error in rule order.
/// </para>
/// </remarks>
public static partial class CheckExtensions
{
    /// <summary>
    /// Runs a fallible check against a successful result and preserves the exact successful value.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result to check.</param>
    /// <param name="check">The no-value business check to run for a successful result.</param>
    /// <returns>
    /// <paramref name="result"/> itself when it is successful and the check succeeds; otherwise, a
    /// failure containing the existing result error or the check's error.
    /// </returns>
    /// <remarks>
    /// The delegate is validated at entry even when <paramref name="result"/> has already failed.
    /// The check is invoked at most once and only for a successful result. A successful check
    /// returns the original result without invoking a value factory or reconstructing the value;
    /// a failed check replaces the successful value with its typed error. Check exceptions
    /// propagate unchanged, and an uninitialized unit result returned by the check throws
    /// <see cref="InvalidOperationException"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="check"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="result"/> is the default value, or the check returned an uninitialized unit
    /// result for a successful input.
    /// </exception>
    public static Result<TValue, TError> Check<TValue, TError>(
        this Result<TValue, TError> result,
        Func<TValue, UnitResult<TError>> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        if (!result.TryGetValue(out var value))
        {
            return result;
        }

        return CheckedOrFailure(result, check(value!));
    }

    /// <summary>
    /// Runs an ordered set of independent fallible checks against a successful result and
    /// accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The successful value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="result">The result supplying the input value or an existing failure.</param>
    /// <param name="checks">The checks to run in order against the successful value.</param>
    /// <returns>
    /// A valid validation containing the exact successful value when every check succeeds; an
    /// invalid validation containing the existing result error when <paramref name="result"/>
    /// already failed; otherwise, an invalid validation containing every check error in rule
    /// order.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The checks sequence is rejected when it is null and is snapshotted exactly once after the
    /// result is found successful. A null check element is rejected with
    /// <see cref="ArgumentException"/> before any callback is invoked; enumeration exceptions also
    /// propagate before any callback. An already-failed result does not enumerate or validate the
    /// checks and produces an invalid validation containing only the existing error.
    /// </para>
    /// <para>
    /// Every snapshot check is invoked exactly once in rule order with the same original value,
    /// even after an earlier check fails. A failed check contributes its error; a successful check
    /// contributes none. Duplicate check delegates are invoked once per position and duplicate
    /// errors are preserved. An empty sequence is valid and invokes nothing. Callback exceptions
    /// propagate unchanged and prevent later checks from running; an uninitialized unit result
    /// returned by a check throws <see cref="InvalidOperationException"/>.
    /// </para>
    /// <para>
    /// The input value is passed by value and is not copied. A reference-type input is the same
    /// object for every check, and mutation performed by one check is observable by later checks;
    /// callers that require isolated rules must supply immutable input or copy it themselves.
    /// This operation never treats a check's success as creating a new value for a later check.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="result"/> is the default value, or a reached check returned an uninitialized
    /// unit result.
    /// </exception>
    public static Validation<TValue, TError> CheckAll<TValue, TError>(
        this Result<TValue, TError> result,
        IEnumerable<Func<TValue, UnitResult<TError>>> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (result.TryGetValue(out var value))
        {
            return RunChecks(value!, Snapshot(checks));
        }

        result.TryGetError(out var error);
        return Validation<TValue, TError>.Invalid(error!);
    }

    /// <summary>
    /// Runs an ordered set of independent fallible checks against a valid validation and
    /// accumulates every check failure.
    /// </summary>
    /// <typeparam name="TValue">The valid value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="validation">The validation supplying the input value or existing errors.</param>
    /// <param name="checks">The checks to run in order against the valid value.</param>
    /// <returns>
    /// The original validation when it is invalid; a valid validation containing the exact valid
    /// value when every check succeeds; otherwise, an invalid validation containing every check
    /// error in rule order.
    /// </returns>
    /// <remarks>
    /// The checks sequence is rejected when it is null and is snapshotted exactly once after the
    /// validation is found valid. An invalid validation does not enumerate or validate the checks
    /// and returns its existing error snapshot unchanged. A valid validation with an empty check
    /// sequence returns the original validation unchanged.
    /// <para>
    /// Every snapshot check is invoked exactly once in rule order with the same original value,
    /// even after an earlier check fails. A failed check contributes its error; a successful check
    /// contributes none. Duplicate check delegates are invoked once per position and duplicate
    /// errors are preserved. Callback exceptions propagate unchanged and prevent later checks from
    /// running; an uninitialized unit result returned by a check throws
    /// <see cref="InvalidOperationException"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="checks"/> is null.</exception>
    /// <exception cref="ArgumentException">The checks snapshot contains a null check element.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="validation"/> is the default value, or a reached check returned an
    /// uninitialized unit result.
    /// </exception>
    public static Validation<TValue, TError> CheckAll<TValue, TError>(
        this Validation<TValue, TError> validation,
        IEnumerable<Func<TValue, UnitResult<TError>>> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);

        if (!validation.TryGetValue(out var value))
        {
            return validation;
        }

        var snapshot = Snapshot(checks);
        return snapshot.Length == 0 ? validation : RunChecks(value!, snapshot);
    }

    private static Result<TValue, TError> CheckedOrFailure<TValue, TError>(
        Result<TValue, TError> result,
        UnitResult<TError> check) =>
        check.TryGetError(out var error)
            ? Result<TValue, TError>.Failure(error!)
            : result;

    private static Validation<TValue, TError> RunChecks<TValue, TError>(
        TValue value,
        Func<TValue, UnitResult<TError>>[] checks)
    {
        List<TError>? errors = null;

        foreach (var check in checks)
        {
            AddError(check(value), ref errors);
        }

        return BuildValidation(value, errors);
    }

    private static Validation<TValue, TError> BuildValidation<TValue, TError>(
        TValue value,
        List<TError>? errors) =>
        errors is null
            ? Validation<TValue, TError>.Valid(value)
            : Validation<TValue, TError>.InvalidFromOwnedErrors(errors);

    private static TCheck[] Snapshot<TCheck>(IEnumerable<TCheck> checks)
        where TCheck : class
    {
        var snapshot = checks.ToArray();
        for (var index = 0; index < snapshot.Length; index++)
        {
            if (snapshot[index] is null)
            {
                throw new ArgumentException(
                    $"The check at index {index} is null.",
                    nameof(checks));
            }
        }

        return snapshot;
    }

    private static void AddError<TError>(
        UnitResult<TError> check,
        ref List<TError>? errors)
    {
        if (check.TryGetError(out var error))
        {
            (errors ??= new List<TError>()).Add(error!);
        }
    }
}
