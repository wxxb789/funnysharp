#pragma warning disable FS0017

using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace FunnySharp.Tests;

internal static class TraversalContextTestSupport
{
    internal static IReadOnlyDictionary<string, int> ToSupportedDictionary(
        Dictionary<string, int> source,
        int sourceKind) =>
        sourceKind switch
        {
            0 => source,
            1 => source.ToFrozenDictionary(source.Comparer),
            2 => source.ToImmutableDictionary(source.Comparer),
            _ => throw new ArgumentOutOfRangeException(nameof(sourceKind)),
        };

    internal static IReadOnlyDictionary<string, int>[] TraverseSuccessfulDictionaries(
        IReadOnlyDictionary<string, int> source,
        bool located) =>
        located
            ?
            [
                GetOptionDictionary(source.Traverse(
                    Location.Root, static (location, key, value) => Option.Some(value * 10))),
                GetResultDictionary(source.Traverse(
                    Location.Root, static (location, key, value) => Result<int, string>.Success(value * 10))),
                GetValidationDictionary(source.Traverse(
                    Location.Root, static (location, key, value) => Validation<int, string>.Valid(value * 10))),
            ]
            :
            [
                GetOptionDictionary(source.Traverse(static (key, value) => Option.Some(value * 10))),
                GetResultDictionary(source.Traverse(static (key, value) => Result<int, string>.Success(value * 10))),
                GetValidationDictionary(source.Traverse(static (key, value) => Validation<int, string>.Valid(value * 10))),
            ];

    internal static IReadOnlyDictionary<string, int>[] TraverseSuccessfulDictionaries(
        IReadOnlyDictionary<string, int> source,
        bool located,
        IEqualityComparer<string> comparer) =>
        located
            ?
            [
                GetOptionDictionary(source.Traverse(
                    Location.Root, static (location, key, value) => Option.Some(value * 10), comparer)),
                GetResultDictionary(source.Traverse(
                    Location.Root, static (location, key, value) => Result<int, string>.Success(value * 10), comparer)),
                GetValidationDictionary(source.Traverse(
                    Location.Root, static (location, key, value) => Validation<int, string>.Valid(value * 10), comparer)),
            ]
            :
            [
                GetOptionDictionary(source.Traverse(static (key, value) => Option.Some(value * 10), comparer)),
                GetResultDictionary(source.Traverse(static (key, value) => Result<int, string>.Success(value * 10), comparer)),
                GetValidationDictionary(source.Traverse(static (key, value) => Validation<int, string>.Valid(value * 10), comparer)),
            ];

    internal static IReadOnlyList<T> GetOptionList<T>(Option<IReadOnlyList<T>> option)
    {
        Assert.True(option.TryGetValue(out var values));
        return values!;
    }

    internal static IReadOnlyList<T> GetResultList<T, TError>(Result<IReadOnlyList<T>, TError> result)
    {
        Assert.True(result.TryGetValue(out var values));
        return values!;
    }

    internal static IReadOnlyList<T> GetValidationList<T, TError>(Validation<IReadOnlyList<T>, TError> validation)
    {
        Assert.True(validation.TryGetValue(out var values));
        return values!;
    }

    internal static IReadOnlyDictionary<TKey, TValue> GetOptionDictionary<TKey, TValue>(
        Option<IReadOnlyDictionary<TKey, TValue>> option)
    {
        Assert.True(option.TryGetValue(out var values));
        return values!;
    }

    internal static IReadOnlyDictionary<TKey, TValue> GetResultDictionary<TKey, TValue, TError>(
        Result<IReadOnlyDictionary<TKey, TValue>, TError> result)
    {
        Assert.True(result.TryGetValue(out var values));
        return values!;
    }

    internal static IReadOnlyDictionary<TKey, TValue> GetValidationDictionary<TKey, TValue, TError>(
        Validation<IReadOnlyDictionary<TKey, TValue>, TError> validation)
    {
        Assert.True(validation.TryGetValue(out var values));
        return values!;
    }

    internal static void AssertProbeCompleted<T>(ProbeEnumerable<T> probe, int itemCount)
    {
        Assert.Equal(1, probe.EnumeratorCount);
        Assert.Equal(itemCount, probe.ItemsYielded);
        Assert.Equal(1, probe.DisposeCount);
    }

    internal static void AssertLargeValues(IReadOnlyList<int> values, int count)
    {
        Assert.Equal(count, values.Count);
        Assert.Equal(0, values[0]);
        Assert.Equal(count - 1, values[^1]);
    }

    internal static Validation<AddressRecord, ImportError> ValidateAddress(Location addressLocation, AddressRow address) =>
        address.PostalCode.Length == 4 && address.PostalCode.All(static character => char.IsDigit(character))
            ? Validation<AddressRecord, ImportError>.Valid(new AddressRecord(address.PostalCode))
            : Validation<AddressRecord, ImportError>.Invalid(
                new ImportError($"Invalid postal code: {address.PostalCode}.", Location.Root)
                    .At(addressLocation.Property("postalCode")));

    internal sealed record ImportError(string Message, Location Location)
    {
        public ImportError At(Location location) => new(Message, location);
    }

    internal sealed record AddressRow(string PostalCode);

    internal sealed record CustomerRow(string Name, IReadOnlyList<AddressRow> Addresses);

    internal sealed record AddressRecord(string PostalCode);

    internal sealed record CustomerRecord(string Name, IReadOnlyList<AddressRecord> Addresses);

    internal sealed class ThrowingEnumerable<T>(Exception exception) : IEnumerable<T>
    {
        public IEnumerator<T> GetEnumerator() => throw exception;

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed class TrackingKeyComparer : IEqualityComparer<string>
    {
        public List<string> HashedKeys { get; } = [];

        public bool Equals(string? left, string? right) =>
            ReferenceEqualityComparer.Instance.Equals(left, right);

        public int GetHashCode(string key)
        {
            HashedKeys.Add(key);
            return ReferenceEqualityComparer.Instance.GetHashCode(key);
        }
    }

    internal sealed class ProbedDictionary<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> source)
        : IReadOnlyDictionary<TKey, TValue>
        where TKey : notnull
    {
        public int EnumeratorCount { get; private set; }

        public int ItemsYielded { get; private set; }

        public int DisposeCount { get; private set; }

        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
        {
            EnumeratorCount++;
            return Enumerate().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<KeyValuePair<TKey, TValue>> Enumerate()
        {
            try
            {
                foreach (var pair in source)
                {
                    ItemsYielded++;
                    yield return pair;
                }
            }
            finally
            {
                DisposeCount++;
            }
        }

        public int Count => source.Count;

        public bool ContainsKey(TKey key) => source.ContainsKey(key);

        public bool TryGetValue(TKey key, out TValue value) => source.TryGetValue(key, out value!);

        public TValue this[TKey key] => source[key];

        public IEnumerable<TKey> Keys => source.Keys;

        public IEnumerable<TValue> Values => source.Values;
    }

    internal sealed class ThrowingDictionary<TKey, TValue>(Exception exception) : IReadOnlyDictionary<TKey, TValue>
    {
        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => throw exception;

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public int Count => throw exception;

        public bool ContainsKey(TKey key) => throw exception;

        public bool TryGetValue(TKey key, out TValue value) => throw exception;

        public TValue this[TKey key] => throw exception;

        public IEnumerable<TKey> Keys => throw exception;

        public IEnumerable<TValue> Values => throw exception;
    }

    internal sealed class OrderedTestDictionary<TKey, TValue>(IReadOnlyList<KeyValuePair<TKey, TValue>> pairs)
        : IReadOnlyDictionary<TKey, TValue>
    {
        public int EnumeratorCount { get; private set; }

        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
        {
            EnumeratorCount++;
            return pairs.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public int Count => pairs.Count;

        public bool ContainsKey(TKey key) =>
            pairs.Any(pair => EqualityComparer<TKey>.Default.Equals(pair.Key, key));

        public bool TryGetValue(TKey key, out TValue value)
        {
            foreach (var pair in pairs)
            {
                if (EqualityComparer<TKey>.Default.Equals(pair.Key, key))
                {
                    value = pair.Value;
                    return true;
                }
            }

            value = default!;
            return false;
        }

        public TValue this[TKey key] =>
            pairs.First(pair => EqualityComparer<TKey>.Default.Equals(pair.Key, key)).Value;

        public IEnumerable<TKey> Keys => pairs.Select(static pair => pair.Key);

        public IEnumerable<TValue> Values => pairs.Select(static pair => pair.Value);
    }
}
