#pragma warning disable FS0017

using System.Text;

namespace FunnySharp;

using DiagnosticLocation = Location;

/// <summary>
/// Describes supported data constraints once and derives validation, decoding, explanation,
/// schema metadata, generated values, and shrinking from that description.
/// </summary>
/// <typeparam name="T">The value type.</typeparam>
/// <remarks>
/// A contract is immutable and reusable. It holds only its structural description and optional
/// caller-supplied derivations; no invocation state is cached. Validation is a check of an
/// existing value: a valid callback result does not replace the tested value. Decoding reuses
/// <see cref="Decoder{T}"/> and its <see cref="DecodeError"/> diagnostics. Generation and
/// shrinking are deterministic for a seed and options, and every generated or shrunk candidate is
/// checked against the contract before it is returned. Missing derivations are reported as
/// <see cref="ContractLimitation"/> values, never by silently retrying or weakening a constraint.
/// </remarks>
public sealed class Contract<T>
{
    private readonly ContractNode<T> node;
    private readonly Func<Random, T>? generator;
    private readonly Func<T, IEnumerable<T>>? shrinker;
    private readonly Decoder<T>? decoder;
    private readonly ContractDescription? schema;
    private readonly Lazy<ContractCapabilities> capabilities;
    private readonly Lazy<ContractDescription> description;
    private readonly Lazy<string> explanation;

    internal Contract(ContractNode<T> node)
        : this(node, null, null, null, null)
    {
    }

    private Contract(
        ContractNode<T> node,
        Func<Random, T>? generator,
        Func<T, IEnumerable<T>>? shrinker,
        Decoder<T>? decoder,
        ContractDescription? schema)
    {
        this.node = node;
        this.generator = generator;
        this.shrinker = shrinker;
        this.decoder = decoder;
        this.schema = schema;
        capabilities = new Lazy<ContractCapabilities>(
            BuildCapabilities,
            LazyThreadSafetyMode.ExecutionAndPublication);
        description = new Lazy<ContractDescription>(
            () => schema ?? node.Describe(),
            LazyThreadSafetyMode.ExecutionAndPublication);
        explanation = new Lazy<string>(
            BuildExplanation,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the structured description used for explanation and schema metadata.</summary>
    public ContractDescription Description => description.Value;

    /// <summary>Gets the interpretations this contract can derive and the ones it cannot.</summary>
    public ContractCapabilities Capabilities => capabilities.Value;

    private ContractCapabilities BuildCapabilities()
    {
        var limitations = new List<ContractLimitation>();
        foreach (var derivation in Enum.GetValues<ContractDerivation>())
        {
            CollectLimitations(limitations, string.Empty, derivation, []);
        }

        return new ContractCapabilities(limitations);
    }

    /// <summary>Returns a deterministic, human-readable explanation of the description and capabilities.</summary>
    /// <returns>The explanation text.</returns>
    public string Explain() => explanation.Value;

    private string BuildExplanation()
    {
        var capabilities = Capabilities;
        var builder = new StringBuilder();
        Description.AppendTree(builder, 0);
        builder.AppendLine("capabilities:");
        builder.AppendLine("  validation: available");
        builder.Append("  decoding: ").AppendLine(capabilities.CanDecode ? "available" : "unavailable");
        builder.Append("  generation: ").AppendLine(capabilities.CanGenerate ? "available" : "unavailable");
        builder.Append("  shrinking: ").AppendLine(capabilities.CanShrink ? "available" : "unavailable");
        builder.Append("  schema: ").AppendLine(capabilities.HasCompleteSchema ? "complete" : "incomplete");

        if (capabilities.Limitations.Count > 0)
        {
            builder.AppendLine("limitations:");
            foreach (var limitation in capabilities.Limitations)
            {
                builder.Append("  ").AppendLine(limitation.ToString());
            }
        }

        return builder.ToString();
    }

    /// <summary>Checks an existing value against every rule in the contract.</summary>
    /// <param name="value">The value to check. A runtime null is a null error.</param>
    /// <returns>
    /// A valid validation containing the checked value, or every accumulated
    /// <see cref="DecodeError"/> in deterministic contract order.
    /// </returns>
    /// <remarks>
    /// Validation checks rather than rebuilds. A refinement callback's valid value is ignored;
    /// only its messages are used. Object fields are checked in declaration order and collection
    /// elements in source order, with the same paths that decoding reports.
    /// </remarks>
    public Validation<T, DecodeError> Validate(T value)
    {
        if (value is null)
        {
            return ContractSupport.Invalid<T>(
                DecodeError.At(DiagnosticLocation.Root, DecodeErrorKind.Null));
        }

        return node.Validate(value);
    }

    /// <summary>Creates a decoder that produces values satisfying the contract.</summary>
    /// <returns>
    /// A successful result containing the decoder, or a <see cref="ContractLimitation"/> when the
    /// contract has no decodable structure and the caller supplied no decoder.
    /// </returns>
    /// <remarks>
    /// A caller-supplied decoder through <see cref="WithDecoder"/> is treated as the structural
    /// decoder; its decoded value is then checked against the whole contract, so decoding and
    /// validation cannot disagree silently. A value produced by an overridden decoder that fails
    /// the contract returns the validation errors.
    /// </remarks>
    public Result<Decoder<T>, ContractLimitation> CreateDecoder() =>
        decoder is not null
            ? Result<Decoder<T>, ContractLimitation>.Success(
                ContractSupport.ValidatedDecoder(decoder, Validate))
            : node.CreateDecoder();

    /// <summary>Generates one value that satisfies the contract.</summary>
    /// <param name="options">The non-null seed and generation budget.</param>
    /// <returns>
    /// A successful result containing the value, or a <see cref="ContractLimitation"/> when a
    /// derivation, budget, or declared constraint cannot be satisfied.
    /// </returns>
    /// <remarks>
    /// Generation is deterministic for the options' seed. It never retries an arbitrary predicate
    /// or cross-field rule: an unavailable derivation fails explicitly, and a caller-supplied
    /// generator that produces a value the contract rejects fails with the validation messages.
    /// Every produced value is checked against the full contract before it is returned.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public Result<T, ContractLimitation> Generate(ContractGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var capabilities = Capabilities;
        if (!capabilities.CanGenerate)
        {
            return Result<T, ContractLimitation>.Failure(FirstLimitation(capabilities, ContractDerivation.Generation));
        }

        return GenerateOne(new GenerationContext(options));
    }

    /// <summary>Generates several values that satisfy the contract.</summary>
    /// <param name="count">The non-negative number of values to generate.</param>
    /// <param name="options">The non-null seed and generation budget.</param>
    /// <returns>
    /// A successful result containing the values in generation order, or the first
    /// <see cref="ContractLimitation"/> encountered.
    /// </returns>
    /// <remarks>
    /// One deterministic random sequence serves the whole call, so a seed produces the same sample
    /// list. The node budget is shared across the samples. Every produced value is checked against
    /// the full contract.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    public Result<IReadOnlyList<T>, ContractLimitation> GenerateSamples(
        int count,
        ContractGenerationOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentNullException.ThrowIfNull(options);

        if (count == 0)
        {
            return Result<IReadOnlyList<T>, ContractLimitation>.Success([]);
        }

        var capabilities = Capabilities;
        if (!capabilities.CanGenerate)
        {
            return Result<IReadOnlyList<T>, ContractLimitation>.Failure(
                FirstLimitation(capabilities, ContractDerivation.Generation));
        }

        var context = new GenerationContext(options);
        var values = new List<T>(Math.Min(count, options.MaxNodes));
        for (var index = 0; index < count; index++)
        {
            var generated = GenerateOne(context);
            if (generated.TryGetError(out var limitation))
            {
                return Result<IReadOnlyList<T>, ContractLimitation>.Failure(limitation);
            }

            generated.TryGetValue(out var value);
            values.Add(value!);
        }

        return Result<IReadOnlyList<T>, ContractLimitation>.Success(values);
    }

    /// <summary>Produces one-step shrink candidates that still satisfy the contract.</summary>
    /// <param name="value">The non-null value to shrink.</param>
    /// <returns>
    /// A successful result containing candidates that pass the full contract and differ from
    /// <paramref name="value"/>, or a <see cref="ContractLimitation"/> when shrinking is
    /// unavailable.
    /// </returns>
    /// <remarks>
    /// Shrinking never invents an inverse. Derived shrinkers move numbers toward a lower anchor,
    /// shorten collections and strings, remove present values, and rebuild objects one field at a
    /// time. Every candidate is checked against the whole contract, including cross-field rules,
    /// so a refinement cannot leak an invalid shrunk input. A caller-supplied shrinker has its
    /// candidates checked the same way. At most 256 candidates are materialized. The input must
    /// satisfy the contract; an invalid input returns a shrinking limitation instead of being
    /// shrunk.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public Result<IReadOnlyList<T>, ContractLimitation> Shrink(T value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        var capabilities = Capabilities;
        if (!capabilities.CanShrink)
        {
            return Result<IReadOnlyList<T>, ContractLimitation>.Failure(
                FirstLimitation(capabilities, ContractDerivation.Shrinking));
        }

        var inputValidation = Validate(value);
        if (!inputValidation.IsValid)
        {
            inputValidation.TryGetErrors(out var inputErrors);
            return Result<IReadOnlyList<T>, ContractLimitation>.Failure(
                new ContractLimitation(
                    ContractDerivation.Shrinking,
                    string.Empty,
                    "the value does not satisfy the contract: "
                    + ContractSupport.FormatErrors(inputErrors!)));
        }

        var context = new ShrinkContext();
        Result<IReadOnlyList<T>, ContractLimitation> raw;
        if (shrinker is not null)
        {
            raw = ContractSupport.TakeShrinkCandidates(shrinker(value));
        }
        else
        {
            raw = node.Shrink(value, context, string.Empty);
        }

        if (raw.TryGetError(out var limitation))
        {
            return Result<IReadOnlyList<T>, ContractLimitation>.Failure(limitation);
        }

        raw.TryGetValue(out var candidates);
        var seen = new HashSet<T>(EqualityComparer<T>.Default)
        {
            value,
        };
        var results = new List<T>();
        foreach (var candidate in candidates!)
        {
            if (candidate is null || !Validate(candidate).IsValid)
            {
                continue;
            }

            if (seen.Add(candidate))
            {
                results.Add(candidate);
                if (results.Count == ContractSupport.MaxShrinkCandidates)
                {
                    break;
                }
            }
        }

        return Result<IReadOnlyList<T>, ContractLimitation>.Success(results);
    }

    /// <summary>Adds one independent predicate rule to the contract.</summary>
    /// <param name="predicate">The non-null predicate applied to values that pass the existing rules.</param>
    /// <param name="detail">The non-empty message reported when the predicate rejects a value.</param>
    /// <returns>A contract whose validation and decoding apply the predicate after the existing rules.</returns>
    /// <remarks>
    /// The predicate is opaque: generation is unavailable and schema metadata becomes incomplete
    /// until the caller supplies <see cref="WithGenerator"/> or <see cref="WithSchema"/>. Shrinking
    /// remains available because derived candidates are checked against the predicate. Generation
    /// never rejects-and-retries this rule. Predicate exceptions, including cancellation, propagate
    /// unchanged.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="predicate"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="detail"/> is empty.</exception>
    public Contract<T> Ensure(Func<T, bool> predicate, string detail)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentException.ThrowIfNullOrEmpty(detail);

        return new Contract<T>(
            new RefinedNode<T>(
                this,
                value => predicate(value)
                    ? Validation<T, string>.Valid(value)
                    : Validation<T, string>.Invalid(detail),
                detail));
    }

    /// <summary>Adds an accumulating domain validation to the contract.</summary>
    /// <param name="validate">The non-null validation applied to values that pass the existing rules.</param>
    /// <param name="description">
    /// The optional non-empty explanation recorded in the structure; the default states that a
    /// caller-supplied domain validation is present.
    /// </param>
    /// <returns>A contract whose validation and decoding collect every returned message.</returns>
    /// <remarks>
    /// The callback is opaque: generation is unavailable and schema metadata becomes incomplete
    /// until supplied explicitly. The value carried by a successful validation is ignored because
    /// contract validation checks an existing value. Shrinking checks candidates against the
    /// callback. Callback exceptions, including cancellation, propagate unchanged.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="validate"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="description"/> is empty.</exception>
    public Contract<T> ValidateWith(
        Func<T, Validation<T, string>> validate,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(validate);

        var detail = description ?? "caller-supplied domain validation";
        ArgumentException.ThrowIfNullOrEmpty(detail);
        return new Contract<T>(new RefinedNode<T>(this, validate, detail));
    }

    /// <summary>Supplies an explicit generator for this contract.</summary>
    /// <param name="generator">The non-null function that produces values from a seeded random source.</param>
    /// <returns>A contract that uses the supplied generator and checks every result against all rules.</returns>
    /// <remarks>
    /// The generator is the honest extension path for an opaque predicate, transformation, or
    /// cross-field rule. A generated value that fails the contract is an explicit
    /// <see cref="ContractLimitation"/>; it is never silently retried.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="generator"/> is <see langword="null"/>.</exception>
    public Contract<T> WithGenerator(Func<Random, T> generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        return new Contract<T>(node, generator, shrinker, decoder, schema);
    }

    /// <summary>Supplies an explicit shrinker for this contract.</summary>
    /// <param name="shrinker">The non-null function that proposes smaller candidates.</param>
    /// <returns>A contract whose candidates are filtered to values that satisfy every rule.</returns>
    /// <remarks>
    /// Candidates equal to the input, invalid under the contract, or duplicate are omitted. The
    /// shrinker is the honest extension path when no inverse or derived shrinker exists.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="shrinker"/> is <see langword="null"/>.</exception>
    public Contract<T> WithShrinker(Func<T, IEnumerable<T>> shrinker)
    {
        ArgumentNullException.ThrowIfNull(shrinker);
        return new Contract<T>(node, generator, shrinker, decoder, schema);
    }

    /// <summary>Supplies an explicit structural decoder for this contract.</summary>
    /// <param name="decoder">The non-null decoder that reads the contract's input shape.</param>
    /// <returns>
    /// A contract that decodes with the supplied decoder and then checks the decoded value against
    /// every rule.
    /// </returns>
    /// <remarks>
    /// The decoder is the honest extension path for a value shape the contract cannot derive. It
    /// does not bypass validation: a decoded value that fails the contract reports the contract's
    /// errors instead of succeeding.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="decoder"/> is <see langword="null"/>.</exception>
    public Contract<T> WithDecoder(Decoder<T> decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        return new Contract<T>(node, generator, shrinker, decoder, schema);
    }

    /// <summary>Supplies explicit schema metadata for this contract.</summary>
    /// <param name="schema">The non-null description used for explanation and schema inspection.</param>
    /// <returns>A contract that reports complete schema metadata at this level.</returns>
    /// <remarks>
    /// This is the honest extension path for an opaque rule whose shape the caller knows. It does
    /// not change validation, decoding, generation, or shrinking.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> is <see langword="null"/>.</exception>
    public Contract<T> WithSchema(ContractDescription schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new Contract<T>(node, generator, shrinker, decoder, schema);
    }

    /// <summary>Projects this contract to a base value type with a caller-supplied narrowing.</summary>
    /// <typeparam name="TBase">The projected value type.</typeparam>
    /// <param name="widen">The non-null projection from the derived value to the base value.</param>
    /// <param name="narrow">The non-null partial inverse used for validation and shrinking.</param>
    /// <param name="mismatchDetail">The non-empty message when a base value is not the derived type.</param>
    /// <returns>A contract for the base type whose structural facts come from this contract.</returns>
    /// <remarks>
    /// This is useful for a base type and its derived cases without a general discriminated-union
    /// API. Because the caller supplies the partial inverse, every derivation except the base
    /// type's own unknown rules remains available. A projected value is checked through
    /// <paramref name="narrow"/> and the source contract, so an inconsistent projection fails
    /// explicitly instead of producing an unchecked value.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="mismatchDetail"/> is empty.</exception>
    public Contract<TBase> Widen<TBase>(
        Func<T, TBase> widen,
        Func<TBase, Option<T>> narrow,
        string mismatchDetail)
    {
        ArgumentNullException.ThrowIfNull(widen);
        ArgumentNullException.ThrowIfNull(narrow);
        ArgumentException.ThrowIfNullOrEmpty(mismatchDetail);

        return new Contract<TBase>(
            new WidenNode<T, TBase>(this, widen, narrow, mismatchDetail));
    }

    internal void CollectLimitations(
        List<ContractLimitation> sink,
        string path,
        ContractDerivation derivation,
        HashSet<object> visited)
    {
        if (HasOverride(derivation))
        {
            return;
        }

        if (!visited.Add(this))
        {
            return;
        }

        node.CollectLimitations(sink, path, derivation, visited);
        visited.Remove(this);
    }

    private bool HasOverride(ContractDerivation derivation) =>
        derivation switch
        {
            ContractDerivation.Decoding => decoder is not null,
            ContractDerivation.Generation => generator is not null,
            ContractDerivation.Shrinking => shrinker is not null,
            ContractDerivation.Schema => schema is not null,
            _ => false,
        };

    private Result<T, ContractLimitation> GenerateOne(GenerationContext context)
    {
        var generated = GenerateCore(context, 0, string.Empty);
        if (generated.TryGetError(out var limitation))
        {
            return Result<T, ContractLimitation>.Failure(limitation);
        }

        generated.TryGetValue(out var value);
        if (value is null)
        {
            return ContractSupport.GenerationFailure<T>(
                string.Empty,
                "the generated value was null; use Option to represent absence.");
        }

        var validated = Validate(value);
        if (validated.IsValid)
        {
            return Result<T, ContractLimitation>.Success(value);
        }

        validated.TryGetErrors(out var errors);
        return ContractSupport.GenerationFailure<T>(
            string.Empty,
            "the generated value does not satisfy the contract: "
            + ContractSupport.FormatErrors(errors!));
    }

    internal Result<T, ContractLimitation> GenerateCore(
        GenerationContext context,
        int depth,
        string path)
    {
        if (generator is not null)
        {
            if (!context.TryTakeNode())
            {
                return ContractSupport.GenerationBudgetFailure<T>(context, path);
            }

            var value = generator(context.Random);
            return value is null
                ? ContractSupport.GenerationFailure<T>(
                    path,
                    "the caller-supplied generator produced null; use Option to represent absence.")
                : Result<T, ContractLimitation>.Success(value);
        }

        return node.Generate(context, depth, path);
    }

    internal Result<IReadOnlyList<T>, ContractLimitation> ShrinkCore(
        T value,
        ShrinkContext context,
        string path) =>
        shrinker is not null
            ? ContractSupport.TakeShrinkCandidates(shrinker(value))
            : node.Shrink(value, context, path);

    private static ContractLimitation FirstLimitation(
        ContractCapabilities capabilities,
        ContractDerivation derivation) =>
        capabilities.Limitations.First(
            item => item.Derivation == derivation);
}
