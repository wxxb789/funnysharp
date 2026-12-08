namespace FunnySharp;

/// <summary>
/// Provides bounded concurrent processing of asynchronous sequences with per-key ordering.
/// </summary>
public static class KeyedParallelAsyncEnumerableExtensions
{
    /// <summary>
    /// Processes source items with at most <paramref name="maxConcurrency"/> started operations and at most
    /// one operation at a time per key, yielding each typed outcome when its operation completes.
    /// </summary>
    /// <typeparam name="TSource">The source item type.</typeparam>
    /// <typeparam name="TKey">The key that identifies the serialization partition.</typeparam>
    /// <typeparam name="TResult">The successful result value type.</typeparam>
    /// <typeparam name="TError">The typed error type.</typeparam>
    /// <param name="source">The asynchronous sequence to process.</param>
    /// <param name="keySelector">Selects the key that orders operations; the selector is invoked once per read item.</param>
    /// <param name="maxConcurrency">The maximum number of started but not yet delivered operations.</param>
    /// <param name="maxBufferedItems">
    /// The maximum number of source items read but not yet started. Must be at least one because a key is known
    /// only after its source item has been read.
    /// </param>
    /// <param name="selector">The ValueTask-based operation to run for each source item.</param>
    /// <param name="comparer">
    /// The key equality policy. <see langword="null"/> uses <see cref="EqualityComparer{T}.Default"/>.
    /// </param>
    /// <returns>
    /// A deferred asynchronous sequence of key, source item, and typed outcome tuples in operation-completion order.
    /// Outcomes for one key are yielded in source order. A later operation for a key starts only after the previous
    /// operation for that key has completed. The first observed source or callback fault stops admission, cancels and
    /// drains started work, disposes the source enumerator, and propagates. A non-cooperating callback is awaited
    /// during cleanup and cannot be forcibly terminated.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="keySelector"/>, or <paramref name="selector"/> is
    /// <see langword="null"/>. During enumeration, the same exception reports a key selector that returned
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxConcurrency"/> or <paramref name="maxBufferedItems"/> is less than one.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A callback returns an uninitialized <see cref="Result{TValue, TError}"/> value. The fault is terminal and
    /// follows the callback-fault cleanup contract.
    /// </exception>
    public static IAsyncEnumerable<(TKey Key, TSource Source, Result<TResult, TError> Outcome)>
        SelectParallelByKeyCompletionOrderValueAsync<TSource, TKey, TResult, TError>(
            this IAsyncEnumerable<TSource> source,
            Func<TSource, TKey> keySelector,
            int maxConcurrency,
            int maxBufferedItems,
            Func<TSource, ValueTask<Result<TResult, TError>>> selector,
            IEqualityComparer<TKey>? comparer = null)
            where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferedItems, 1);
        ArgumentNullException.ThrowIfNull(selector);

        return new KeyedParallelAsyncEnumerable<TSource, TKey, TResult, TError>(
            source,
            keySelector,
            maxConcurrency,
            maxBufferedItems,
            (item, _) => selector(item),
            comparer ?? EqualityComparer<TKey>.Default);
    }

    /// <summary>
    /// Processes source items with at most <paramref name="maxConcurrency"/> started operations and at most
    /// one operation at a time per key, yielding each typed outcome when its operation completes.
    /// </summary>
    /// <typeparam name="TSource">The source item type.</typeparam>
    /// <typeparam name="TKey">The key that identifies the serialization partition.</typeparam>
    /// <typeparam name="TResult">The successful result value type.</typeparam>
    /// <typeparam name="TError">The typed error type.</typeparam>
    /// <param name="source">The asynchronous sequence to process.</param>
    /// <param name="keySelector">Selects the key that orders operations; the selector is invoked once per read item.</param>
    /// <param name="maxConcurrency">The maximum number of started but not yet delivered operations.</param>
    /// <param name="maxBufferedItems">
    /// The maximum number of source items read but not yet started. Must be at least one because a key is known
    /// only after its source item has been read.
    /// </param>
    /// <param name="selector">The cancellation-aware ValueTask-based operation to run for each source item.</param>
    /// <param name="comparer">
    /// The key equality policy. <see langword="null"/> uses <see cref="EqualityComparer{T}.Default"/>.
    /// </param>
    /// <returns>
    /// A deferred asynchronous sequence of key, source item, and typed outcome tuples in operation-completion order.
    /// Outcomes for one key are yielded in source order. A later operation for a key starts only after the previous
    /// operation for that key has completed. The selector and source enumerator receive one linked operation token.
    /// The first observed source or callback fault stops admission, cancels and drains started work, disposes the
    /// source enumerator, and propagates. A non-cooperating callback is awaited during cleanup and cannot be forcibly
    /// terminated.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="keySelector"/>, or <paramref name="selector"/> is
    /// <see langword="null"/>. During enumeration, the same exception reports a key selector that returned
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxConcurrency"/> or <paramref name="maxBufferedItems"/> is less than one.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A callback returns an uninitialized <see cref="Result{TValue, TError}"/> value. The fault is terminal and
    /// follows the callback-fault cleanup contract.
    /// </exception>
    public static IAsyncEnumerable<(TKey Key, TSource Source, Result<TResult, TError> Outcome)>
        SelectParallelByKeyCompletionOrderValueAsync<TSource, TKey, TResult, TError>(
            this IAsyncEnumerable<TSource> source,
            Func<TSource, TKey> keySelector,
            int maxConcurrency,
            int maxBufferedItems,
            Func<TSource, CancellationToken, ValueTask<Result<TResult, TError>>> selector,
            IEqualityComparer<TKey>? comparer = null)
            where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferedItems, 1);
        ArgumentNullException.ThrowIfNull(selector);

        return new KeyedParallelAsyncEnumerable<TSource, TKey, TResult, TError>(
            source,
            keySelector,
            maxConcurrency,
            maxBufferedItems,
            selector,
            comparer ?? EqualityComparer<TKey>.Default);
    }
}
