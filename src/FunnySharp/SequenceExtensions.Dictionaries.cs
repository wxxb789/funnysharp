using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace FunnySharp;

public static partial class SequenceExtensions
{
    /// <summary>
    /// Applies an option-producing selector to each dictionary value and collects the results into a
    /// new dictionary when every result is present.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected option value type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The option-producing selector, invoked once per entry with its key and value.</param>
    /// <returns>
    /// An option containing a new dictionary mapping each source key to its selected value, or
    /// <c>None</c> when a selector result is absent.
    /// </returns>
    /// <remarks>
    /// The dictionary shape is preserved instead of collapsing to a list: success materializes a new
    /// dictionary filled in the source dictionary's enumeration order, with its capacity hinted from
    /// the source dictionary's <c>Count</c>. <c>Dictionary</c> in practice preserves insertion order,
    /// but the BCL does not contract it.
    /// The result uses the publicly exposed equality comparer of a <c>Dictionary</c>,
    /// <c>FrozenDictionary</c>, or <c>ImmutableDictionary</c>, including for an empty result.
    /// Other sources, including <c>ReadOnlyDictionary</c> wrappers, retain the default-equality
    /// compatibility fallback; use the explicit comparer overload to preserve their key policy.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/> or <paramref name="selector"/> is <see langword="null"/>.
    /// </exception>
    public static Option<IReadOnlyDictionary<TKey, TResult>> Traverse<TKey, TValue, TResult>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, Option<TResult>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse(selector, GetKeyComparer(source));
    }

    /// <summary>
    /// Applies an option-producing selector to each dictionary value and collects present results
    /// using an explicit key-equality comparer.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected option value type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The option-producing selector, invoked once per reached entry with its key and value.</param>
    /// <param name="comparer">The non-null key-equality comparer to use for the result dictionary.</param>
    /// <returns>A new dictionary in <c>Some</c>, or <c>None</c> at the first absent result.</returns>
    /// <remarks>
    /// The source is enumerated once in its enumeration order. The result uses
    /// <paramref name="comparer"/> even when empty; it must distinguish the source's distinct keys.
    /// Successful values are buffered only after the first present result.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="selector"/>, or <paramref name="comparer"/>
    /// is <see langword="null"/>.
    /// </exception>
    public static Option<IReadOnlyDictionary<TKey, TResult>> Traverse<TKey, TValue, TResult>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, Option<TResult>> selector,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(comparer);

        Dictionary<TKey, TResult>? values = null;
        foreach (var pair in source)
        {
            if (!selector(pair.Key, pair.Value).TryGetValue(out var value))
            {
                return Option<IReadOnlyDictionary<TKey, TResult>>.None;
            }

            (values ??= new Dictionary<TKey, TResult>(source.Count, comparer)).Add(pair.Key, value!);
        }

        return Option<IReadOnlyDictionary<TKey, TResult>>.Some(
            ToReadOnlyDictionary(values, comparer));
    }

    /// <summary>
    /// Applies a result-producing selector to each dictionary value and collects the results into a new
    /// dictionary when every result is successful.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected result value type.</typeparam>
    /// <typeparam name="TError">The result error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The result-producing selector, invoked once per entry with its key and value.</param>
    /// <returns>
    /// A successful result containing a new dictionary mapping each source key to its selected value,
    /// or the first selector failure.
    /// </returns>
    /// <remarks>
    /// The dictionary shape is preserved instead of collapsing to a list: success materializes a new
    /// dictionary filled in the source dictionary's enumeration order, with its capacity hinted from
    /// the source dictionary's <c>Count</c>. <c>Dictionary</c> in practice preserves insertion order,
    /// but the BCL does not contract it.
    /// The result uses the publicly exposed equality comparer of a <c>Dictionary</c>,
    /// <c>FrozenDictionary</c>, or <c>ImmutableDictionary</c>, including for an empty result.
    /// Other sources, including <c>ReadOnlyDictionary</c> wrappers, retain the default-equality
    /// compatibility fallback; use the explicit comparer overload to preserve their key policy.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/> or <paramref name="selector"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A reached selector result is uninitialized; reported while enumerating the source.
    /// Unreached items are not inspected, and a disposal exception can replace this failure.
    /// </exception>
    public static Result<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, Result<TResult, TError>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse(selector, GetKeyComparer(source));
    }

    /// <summary>
    /// Applies a result-producing selector to each dictionary value and collects successful results
    /// using an explicit key-equality comparer.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected result value type.</typeparam>
    /// <typeparam name="TError">The result error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The result-producing selector, invoked once per reached entry with its key and value.</param>
    /// <param name="comparer">The non-null key-equality comparer to use for the result dictionary.</param>
    /// <returns>A successful new dictionary, or the first selector failure.</returns>
    /// <remarks>
    /// The source is enumerated once in its enumeration order. The result uses
    /// <paramref name="comparer"/> even when empty; it must distinguish the source's distinct keys.
    /// Successful values are buffered only after the first successful result.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="selector"/>, or <paramref name="comparer"/>
    /// is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A reached selector result is uninitialized; reported while enumerating the source.
    /// Unreached items are not inspected, and a disposal exception can replace this failure.
    /// </exception>
    public static Result<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, Result<TResult, TError>> selector,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(comparer);

        Dictionary<TKey, TResult>? values = null;
        foreach (var pair in source)
        {
            var result = selector(pair.Key, pair.Value);
            if (!result.TryGetValue(out var value))
            {
                result.TryGetError(out var error);
                return Result<IReadOnlyDictionary<TKey, TResult>, TError>.Failure(error!);
            }

            (values ??= new Dictionary<TKey, TResult>(source.Count, comparer)).Add(pair.Key, value!);
        }

        return Result<IReadOnlyDictionary<TKey, TResult>, TError>.Success(
            ToReadOnlyDictionary(values, comparer));
    }

    /// <summary>
    /// Applies a unit-result-producing selector to each dictionary value, stopping at the first
    /// failure.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The unit-result-producing selector, invoked once per entry with its key and value.</param>
    /// <returns>
    /// Success when every selector result is successful; otherwise, the first failed selector's error.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/> or <paramref name="selector"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A reached selector result is uninitialized; reported while enumerating the source.
    /// Unreached items are not inspected, and a disposal exception can replace this failure.
    /// </exception>
    public static UnitResult<TError> Traverse<TKey, TValue, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, UnitResult<TError>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        foreach (var pair in source)
        {
            var result = selector(pair.Key, pair.Value);
            if (!result.IsSuccess)
            {
                result.TryGetError(out var error);
                return UnitResult<TError>.Failure(error!);
            }
        }

        return UnitResult<TError>.Success();
    }

    /// <summary>
    /// Applies a validation-producing selector to each dictionary value and collects the results into a
    /// new dictionary or accumulates all validation errors.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected validation value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The validation-producing selector, invoked once per entry with its key and value.</param>
    /// <returns>
    /// A valid validation containing a new dictionary mapping each source key to its selected value,
    /// or an invalid validation containing all selector errors in source and per-validation order.
    /// </returns>
    /// <remarks>
    /// The dictionary shape is preserved instead of collapsing to a list: success materializes a new
    /// dictionary filled in the source dictionary's enumeration order, with its capacity hinted from
    /// the source dictionary's <c>Count</c>. <c>Dictionary</c> in practice preserves insertion order,
    /// but the BCL does not contract it. Validation reads every entry and accumulates all errors in
    /// the source dictionary's enumeration order.
    /// The result uses the publicly exposed equality comparer of a <c>Dictionary</c>,
    /// <c>FrozenDictionary</c>, or <c>ImmutableDictionary</c>, including for an empty result.
    /// Other sources, including <c>ReadOnlyDictionary</c> wrappers, retain the default-equality
    /// compatibility fallback; use the explicit comparer overload to preserve their key policy.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/> or <paramref name="selector"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A reached selector result is uninitialized; reported while enumerating the source.
    /// Unreached items are not inspected, and a disposal exception can replace this failure.
    /// </exception>
    public static Validation<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, Validation<TResult, TError>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse(selector, GetKeyComparer(source));
    }

    /// <summary>
    /// Applies a validation-producing selector to each dictionary value, collecting valid results
    /// using an explicit key-equality comparer or accumulating all errors.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected validation value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="selector">The validation-producing selector, invoked once per entry with its key and value.</param>
    /// <param name="comparer">The non-null key-equality comparer to use for the result dictionary.</param>
    /// <returns>A valid new dictionary, or all errors in source and per-validation order.</returns>
    /// <remarks>
    /// The source is enumerated once in its enumeration order. The result uses
    /// <paramref name="comparer"/> even when empty; it must distinguish the source's distinct keys.
    /// The success buffer is allocated lazily and released at the first invalid result;
    /// subsequent valid results are not buffered.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="selector"/>, or <paramref name="comparer"/>
    /// is <see langword="null"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A reached selector result is uninitialized; reported while enumerating the source.
    /// Unreached items are not inspected, and a disposal exception can replace this failure.
    /// </exception>
    public static Validation<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Func<TKey, TValue, Validation<TResult, TError>> selector,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(comparer);

        Dictionary<TKey, TResult>? values = null;
        List<TError>? errors = null;

        foreach (var pair in source)
        {
            var validation = selector(pair.Key, pair.Value);
            if (validation.TryGetValue(out var value))
            {
                if (errors is null)
                {
                    (values ??= new Dictionary<TKey, TResult>(source.Count, comparer)).Add(pair.Key, value!);
                }

                continue;
            }

            values = null;
            validation.TryGetErrors(out var validationErrors);
            AppendErrors(ref errors, validationErrors!);
        }

        return errors is null
            ? Validation<IReadOnlyDictionary<TKey, TResult>, TError>.Valid(
                ToReadOnlyDictionary(values, comparer))
            : Validation<IReadOnlyDictionary<TKey, TResult>, TError>.InvalidFromOwnedErrors(errors);
    }

    /// <summary>
    /// Applies a location-aware option-producing selector to each dictionary value and collects the
    /// results into a new dictionary when every result is present.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected option value type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">
    /// The location-aware option-producing selector, invoked once per entry with the entry's composed
    /// location, key, and value.
    /// </param>
    /// <returns>
    /// An option containing a new dictionary mapping each source key to its selected value, or
    /// <c>None</c> when a selector result is absent.
    /// </returns>
    /// <remarks>
    /// This method is marked <c>[Experimental("FS0017")]</c>: it carries no compatibility promise and
    /// may change or be removed until the location-context design is promoted. A new location
    /// is composed per entry: a string key composes <c>root.Key(key)</c>, which quotes the key, and any
    /// other key composes <c>root.Key(key)</c> through its string representation. Success materializes
    /// a new dictionary filled in the source dictionary's enumeration order, with its capacity hinted
    /// from the source dictionary's <c>Count</c>; <c>Dictionary</c> in practice preserves insertion
    /// order, but the BCL does not contract it.
    /// Equality comparers are inferred only for <c>Dictionary</c>, <c>FrozenDictionary</c>, and
    /// <c>ImmutableDictionary</c>. Other sources use default equality for compatibility;
    /// use the explicit comparer overload for opaque sources or <c>ReadOnlyDictionary</c> wrappers.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, or <paramref name="selector"/> is
    /// <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static Option<IReadOnlyDictionary<TKey, TResult>> Traverse<TKey, TValue, TResult>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, Option<TResult>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse<TKey, TValue, TResult>(
            (key, value) => selector(KeyedLocation(root, key), key, value));
    }

    /// <summary>
    /// Applies a location-aware option-producing selector to each dictionary value and collects
    /// present results using an explicit key-equality comparer.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected option value type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">The selector receiving each reached entry's composed location, key, and value.</param>
    /// <param name="comparer">The non-null key-equality comparer to use for the result dictionary.</param>
    /// <returns>A new dictionary in <c>Some</c>, or <c>None</c> at the first absent result.</returns>
    /// <remarks>
    /// This method is experimental under <c>FS0017</c>. Each reached entry receives
    /// <c>root.Key(key)</c>; string keys are quoted and may be empty. The source is enumerated once
    /// in its enumeration order. The result uses <paramref name="comparer"/> even when empty;
    /// it must distinguish the source's distinct keys.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, <paramref name="selector"/>, or
    /// <paramref name="comparer"/> is <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static Option<IReadOnlyDictionary<TKey, TResult>> Traverse<TKey, TValue, TResult>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, Option<TResult>> selector,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(comparer);

        return source.Traverse<TKey, TValue, TResult>(
            (key, value) => selector(KeyedLocation(root, key), key, value),
            comparer);
    }

    /// <summary>
    /// Applies a location-aware result-producing selector to each dictionary value and collects the
    /// results into a new dictionary when every result is successful.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected result value type.</typeparam>
    /// <typeparam name="TError">The result error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">
    /// The location-aware result-producing selector, invoked once per entry with the entry's composed
    /// location, key, and value.
    /// </param>
    /// <returns>
    /// A successful result containing a new dictionary mapping each source key to its selected value,
    /// or the first selector failure.
    /// </returns>
    /// <remarks>
    /// This method is marked <c>[Experimental("FS0017")]</c>: it carries no compatibility promise and
    /// may change or be removed until the location-context design is promoted. A new location
    /// is composed per entry: a string key composes <c>root.Key(key)</c>, which quotes the key, and any
    /// other key composes <c>root.Key(key)</c> through its string representation. Success materializes
    /// a new dictionary filled in the source dictionary's enumeration order, with its capacity hinted
    /// from the source dictionary's <c>Count</c>; <c>Dictionary</c> in practice preserves insertion
    /// order, but the BCL does not contract it.
    /// Equality comparers are inferred only for <c>Dictionary</c>, <c>FrozenDictionary</c>, and
    /// <c>ImmutableDictionary</c>. Other sources use default equality for compatibility;
    /// use the explicit comparer overload for opaque sources or <c>ReadOnlyDictionary</c> wrappers.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, or <paramref name="selector"/> is
    /// <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static Result<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, Result<TResult, TError>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse<TKey, TValue, TResult, TError>(
            (key, value) => selector(KeyedLocation(root, key), key, value));
    }

    /// <summary>
    /// Applies a location-aware result-producing selector to each dictionary value and collects
    /// successful results using an explicit key-equality comparer.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected result value type.</typeparam>
    /// <typeparam name="TError">The result error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">The selector receiving each reached entry's composed location, key, and value.</param>
    /// <param name="comparer">The non-null key-equality comparer to use for the result dictionary.</param>
    /// <returns>A successful new dictionary, or the first selector failure.</returns>
    /// <remarks>
    /// This method is experimental under <c>FS0017</c>. Each reached entry receives
    /// <c>root.Key(key)</c>; string keys are quoted and may be empty. The source is enumerated once
    /// in its enumeration order. The result uses <paramref name="comparer"/> even when empty;
    /// it must distinguish the source's distinct keys.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, <paramref name="selector"/>, or
    /// <paramref name="comparer"/> is <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static Result<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, Result<TResult, TError>> selector,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(comparer);

        return source.Traverse<TKey, TValue, TResult, TError>(
            (key, value) => selector(KeyedLocation(root, key), key, value),
            comparer);
    }

    /// <summary>
    /// Applies a location-aware unit-result-producing selector to each dictionary value, stopping at
    /// the first failure.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TError">The failure value type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">
    /// The location-aware unit-result-producing selector, invoked once per entry with the entry's
    /// composed location, key, and value.
    /// </param>
    /// <returns>
    /// Success when every selector result is successful; otherwise, the first failed selector's error.
    /// </returns>
    /// <remarks>
    /// This method is marked <c>[Experimental("FS0017")]</c>: it carries no compatibility promise and
    /// may change or be removed until the location-context design is promoted. A new location
    /// is composed per entry: a string key composes <c>root.Key(key)</c>, which quotes the key, and any
    /// other key composes <c>root.Key(key)</c> through its string representation. Success materializes
    /// a new dictionary filled in the source dictionary's enumeration order, with its capacity hinted
    /// from the source dictionary's <c>Count</c>; <c>Dictionary</c> in practice preserves insertion
    /// order, but the BCL does not contract it.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, or <paramref name="selector"/> is
    /// <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static UnitResult<TError> Traverse<TKey, TValue, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, UnitResult<TError>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse<TKey, TValue, TError>(
            (key, value) => selector(KeyedLocation(root, key), key, value));
    }

    /// <summary>
    /// Applies a location-aware validation-producing selector to each dictionary value and collects the
    /// results into a new dictionary or accumulates all validation errors.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected validation value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">
    /// The location-aware validation-producing selector, invoked once per entry with the entry's
    /// composed location, key, and value.
    /// </param>
    /// <returns>
    /// A valid validation containing a new dictionary mapping each source key to its selected value,
    /// or an invalid validation containing all selector errors in source and per-validation order.
    /// </returns>
    /// <remarks>
    /// This method is marked <c>[Experimental("FS0017")]</c>: it carries no compatibility promise and
    /// may change or be removed until the location-context design is promoted. A new location
    /// is composed per entry: a string key composes <c>root.Key(key)</c>, which quotes the key, and any
    /// other key composes <c>root.Key(key)</c> through its string representation. Success materializes
    /// a new dictionary filled in the source dictionary's enumeration order, with its capacity hinted
    /// from the source dictionary's <c>Count</c>; <c>Dictionary</c> in practice preserves insertion
    /// order, but the BCL does not contract it.
    /// Equality comparers are inferred only for <c>Dictionary</c>, <c>FrozenDictionary</c>, and
    /// <c>ImmutableDictionary</c>. Other sources use default equality for compatibility;
    /// use the explicit comparer overload for opaque sources or <c>ReadOnlyDictionary</c> wrappers.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, or <paramref name="selector"/> is
    /// <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static Validation<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, Validation<TResult, TError>> selector)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);

        return source.Traverse<TKey, TValue, TResult, TError>(
            (key, value) => selector(KeyedLocation(root, key), key, value));
    }

    /// <summary>
    /// Applies a location-aware validation-producing selector to each dictionary value, collecting
    /// valid results using an explicit key-equality comparer or accumulating all errors.
    /// </summary>
    /// <typeparam name="TKey">The dictionary key type.</typeparam>
    /// <typeparam name="TValue">The dictionary value type.</typeparam>
    /// <typeparam name="TResult">The selected validation value type.</typeparam>
    /// <typeparam name="TError">The validation error type.</typeparam>
    /// <param name="source">The dictionary whose values to traverse.</param>
    /// <param name="root">The location root that each entry's location is composed from.</param>
    /// <param name="selector">The selector receiving each entry's composed location, key, and value.</param>
    /// <param name="comparer">The non-null key-equality comparer to use for the result dictionary.</param>
    /// <returns>A valid new dictionary, or all errors in source and per-validation order.</returns>
    /// <remarks>
    /// This method is experimental under <c>FS0017</c>. Each entry receives <c>root.Key(key)</c>;
    /// string keys are quoted and may be empty. The source is enumerated once in its enumeration
    /// order. The result uses <paramref name="comparer"/> even when empty; it must distinguish the
    /// source's distinct keys. The success buffer is allocated lazily and released at the first
    /// invalid result; subsequent valid results are not buffered.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/>, <paramref name="root"/>, <paramref name="selector"/>, or
    /// <paramref name="comparer"/> is <see langword="null"/>.
    /// </exception>
    [Experimental("FS0017")]
    public static Validation<IReadOnlyDictionary<TKey, TResult>, TError> Traverse<TKey, TValue, TResult, TError>(
        this IReadOnlyDictionary<TKey, TValue> source,
        Location root,
        Func<Location, TKey, TValue, Validation<TResult, TError>> selector,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(comparer);

        return source.Traverse<TKey, TValue, TResult, TError>(
            (key, value) => selector(KeyedLocation(root, key), key, value),
            comparer);
    }

    private static IEqualityComparer<TKey> GetKeyComparer<TKey, TValue>(
        IReadOnlyDictionary<TKey, TValue> source)
        where TKey : notnull =>
        source switch
        {
            Dictionary<TKey, TValue> dictionary => dictionary.Comparer,
            FrozenDictionary<TKey, TValue> dictionary => dictionary.Comparer,
            ImmutableDictionary<TKey, TValue> dictionary => dictionary.KeyComparer,
            _ => EqualityComparer<TKey>.Default,
        };

    private static IReadOnlyDictionary<TKey, TValue> ToReadOnlyDictionary<TKey, TValue>(
        Dictionary<TKey, TValue>? values,
        IEqualityComparer<TKey> comparer)
        where TKey : notnull =>
        values ?? new Dictionary<TKey, TValue>(comparer);

    [Experimental("FS0017")]
    private static Location KeyedLocation<TKey>(Location root, TKey key)
        where TKey : notnull =>
        key is string text ? root.Key(text) : root.Key((object)key);
}
